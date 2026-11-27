#!/usr/bin/env python3
"""Regenerates the W1.1e mutant patches in this directory from the CURRENT source (run from the repository root, with a clean tree):

    python3 artifacts/w1/w1.1e/mutants/make-patches.py

Each mutant is one small text change to one file. The patch (a `git diff`), its sha256 and the NAME OF THE TEST THAT MUST FAIL are written to
mutants.tsv; ../run-mutants.sh applies each patch to HEAD, runs the cap tests and requires the named test to fail. The patches are the committed
record; this script exists so they can be regenerated when the code they patch changes (round 2 rewrote ConcurrencyCap.cs, so all of them were)."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w1/w1.1e/mutants'
CAP = 'src/Portico.Api/Infrastructure/Http/ConcurrencyCap.cs'
PROGRAM = 'src/Portico.Api/Program.cs'
PRE = 'tests/Portico.Api.Tests/Infrastructure/Ipv6Precondition.cs'


def sub(old, new, count=1):
    def f(s):
        assert old in s, 'missing: ' + old[:90]
        return s.replace(old, new, count)
    return f


def nth(old, new, n):
    def f(s):
        parts = s.split(old)
        assert len(parts) > n, 'missing occurrence: ' + old[:90]
        return old.join(parts[:n]) + new + old.join(parts[n:])
    return f


RELEASE = """            lock (_gate)
            {
                var left = _inFlight[key] - 1;
                if (left <= 0) _inFlight.Remove(key); else _inFlight[key] = left;
                if (global is { } taken) _globalInFlight[taken.Prefix] = Math.Max(0, _globalInFlight.GetValueOrDefault(taken.Prefix) - 1);
            }
"""
TRY = """        try
        {
            await _next(ctx);
        }
        finally
        {
""" + RELEASE + """        }
"""


def cap_order(s):
    a = 'app.UseMiddleware<ConcurrencyCapMiddleware>();'
    b = 'app.UseMiddleware<RequestBodyGuardMiddleware>();'
    ia = s.index(a)
    ea = s.index('\n', ia) + 1
    line = s[ia:ea]
    s = s[:ia] + s[ea:]
    ib = s.index(b)
    eb = s.index('\n', ib) + 1
    return s[:eb] + line + s[eb:]


# name, file, the change, a substring of the test whose failure kills it
M = [
    # ---- round 1 (re-anchored on the round 2 source) ----
    ('never-release-slot', CAP, sub(RELEASE, '            // MUTANT: the slot is never given back\n'), 'The_slot_is_released_when_the_request_completes'),
    ('release-only-on-completion-no-finally', CAP, sub(TRY, '        await _next(ctx);\n' + '\n'.join(l[4:] if l.startswith('    ') else l for l in RELEASE.split('\n'))),
     'The_slot_is_released_when_the_request_throws'),
    ('decrement-on-the-refused-path', CAP, sub('        if (clientFull || shed)\n        {\n', '        if (clientFull || shed)\n        {\n            lock (_gate) { var spare = _inFlight.GetValueOrDefault(key) - 1; if (spare <= 0) _inFlight.Remove(key); else _inFlight[key] = spare; }   // MUTANT\n'),
     'Hold_N_refuse_several_release_one_and_exactly_one_more_is_admitted'),
    ('lock-removed', CAP, sub('lock (_gate)', '/* MUTANT: no lock */', 99), 'Hammered_by_dedicated_threads'),
    ('per-connection-counting', CAP, sub('var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);', 'var key = ctx.Connection.Id ?? "none";   // MUTANT: counted per connection, not per client'),
     'N_slow_requests_from_one_IP_hold'),
    ('retry-after-dropped', CAP, sub('            ctx.Response.Headers.RetryAfter = RetryAfterSeconds;\n', '            // MUTANT: no Retry-After\n'), 'The_request_over_the_cap_is_429_with_Retry_After'),
    ('prefix-scope-dropped', CAP, sub('        return null;\n    }\n\n    /// <summary>The global', '        return _budgets[0].Limit;   // MUTANT: every path is capped\n    }\n\n    /// <summary>The global'), 'A_prefix_matches_whole_path_segments_only'),
    ('connection-close-on-http2', CAP, sub('if (HttpProtocol.IsHttp10(ctx.Request.Protocol) || HttpProtocol.IsHttp11(ctx.Request.Protocol)) ctx.Response.Headers.Connection = "close";',
                                          'ctx.Response.Headers.Connection = "close";   // MUTANT: also on HTTP/2'), 'A_refusal_on_an_HTTP2_request_does_not_set'),
    ('default-is-the-whole-pool', CAP, sub('public const int DefaultApiPerClient = PoolDefaults.AppMaxPoolSize / 4;', 'public const int DefaultApiPerClient = PoolDefaults.AppMaxPoolSize;   // MUTANT'),
     'The_defaults_leave_most_of_the_app_pool_to_everyone_else'),
    ('key-on-full-ipv6', CAP, sub('AuthRateLimiter.NormalizeIp(address?.ToString());', 'address is null ? "unknown" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();   // MUTANT: the full IPv6 address, not its /64'),
     'The_client_key_is_the_address_for_IPv4_and_the_slash_64_for_IPv6'),
    ('trust-x-forwarded-for-from-anyone', CAP, sub('if (entries.Count == 0) return app;', 'if (entries.Count == 0) return app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1, RequireHeaderSymmetry = false, KnownIPNetworks = { new System.Net.IPNetwork(IPAddress.Any, 0), new System.Net.IPNetwork(IPAddress.IPv6Any, 0) } });   // MUTANT: believe everyone'),
     'An_untrusted_X_Forwarded_For_is_ignored'),
    ('broad-cidr-accepted', CAP, sub('return length < floor', 'return length < 0   // MUTANT: no floor\n            '), 'A_public_range_broader_than_slash_16_or_slash_48_is_refused'),
    ('ipv4-mapped-space-not-checked', CAP, sub('var mapped = Bytes("::ffff:0:0");', 'var mapped = Bytes("fd00::");   // MUTANT: the IPv4-mapped space is not recognised'), 'The_broadest_allowed_ranges_and_single_addresses_are_accepted'),
    ('cap-behind-the-body-guard', PROGRAM, cap_order, 'The_cap_runs_after_the_exception_handler'),
    # ---- round 2 ----
    ('register-default-follows-perclient', CAP, sub('p.Equals("/register", StringComparison.OrdinalIgnoreCase) ? DefaultRegisterPerClient : perClient', 'p.Equals("/register", StringComparison.OrdinalIgnoreCase) ? perClient * 2 : perClient   /* MUTANT */'),
     'Register_is_a_fixed_4_per_client_whatever_PerClient_is'),
    ('upload-default-removed', CAP, sub('        budgets[UploadPath] = DefaultUploadPerClient;\n', '        // MUTANT: no default for the upload POST\n'), 'The_upload_prefix_defaults_to_2_and_Limits_can_change_it'),
    ('global-ceiling-not-enforced', CAP, sub('>= g.Limit) shed = true;', '>= int.MaxValue) shed = true;   // MUTANT'), 'When_the_global_upload_ceiling_is_full_the_next_upload_is_shed_with_503'),
    ('shed-as-429', CAP, sub('if (shed) await ApiErrors.TemporarilyUnavailable', 'if (false) await ApiErrors.TemporarilyUnavailable'), 'When_the_global_upload_ceiling_is_full_the_next_upload_is_shed_with_503'),
    ('global-ceiling-not-released', CAP, sub('                if (global is { } taken) _globalInFlight[taken.Prefix] = Math.Max(0, _globalInFlight.GetValueOrDefault(taken.Prefix) - 1);\n', '                // MUTANT: the global slot is never given back\n'),
     'The_global_ceiling_is_given_back_when_an_upload_throws'),
    ('above-pool-allowed', CAP, sub('if (n >= pool && !allowAbovePool)', 'if (false)   // MUTANT'), 'A_limit_AT_or_above_the_app_pool_refuses_to_start'),
    ('pool-ignores-the-connection-string', CAP, sub('var connectionString = config["ConnectionStrings:App"];', 'string? connectionString = null;   // MUTANT'), 'The_pool_is_the_one_the_connection_string_says'),
    ('prefixes-replace-the-defaults', CAP, sub('DefaultPrefixes.Concat(configured)', '(configured.Length > 0 ? configured : DefaultPrefixes)   /* MUTANT */'), 'Configured_prefixes_only_ADD_to_the_defaults'),
    ('limit-outside-any-prefix-allowed', CAP, sub('if (!prefixes.Any(p => Under(key, p)))', 'if (false)   // MUTANT'), 'A_limit_may_name_any_path_under_a_capped_prefix'),
    ('double-slashes-not-collapsed', CAP, sub("path.Split('/', StringSplitOptions.RemoveEmptyEntries)", "path.Split('/')   /* MUTANT */"), 'A_path_with_doubled_slashes_is_the_same_path_for_the_cap'),
    ('transition-ranges-allowed', CAP, sub('foreach (var (network, tlength, name) in Transition)', 'foreach (var (network, tlength, name) in Transition.Take(0))   /* MUTANT */'), 'The_transition_mechanism_ranges_are_refused_in_any_form'),
    ('non-ip-endpoint-allowed', CAP, sub('public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint;', 'public bool CanBind(EndPoint endpoint) => false;   // MUTANT: nothing is refused'), 'A_Unix_socket_asked_for_in_CODE_refuses_to_start_at_bind_time'),
    ('production-warning-removed', CAP, sub('if (env.IsProduction() && !config', 'if (false && !config'), 'Production_with_no_trusted_proxies_warns'),
    ('ipv6-opt-out-accepts-any-value', PRE, sub('if (optOut == "1")', 'if (optOut is not null)   // MUTANT'), 'Only_the_value_1_opts_out'),
    ('ipv6-skip-not-ledgered', PRE, sub('            File.AppendAllText(path, ', '            _ = (path, '), 'The_opt_out_skips_the_test_and_writes_a_ledger_line'),
    # ---- round 2 closure ----
    ('program-listener-registration-deleted', PROGRAM, sub('services.AddTcpOnlyListeners();', '/* MUTANT: the registration is deleted */'), 'The_real_Program_registers_the_tcp_only_listener_factory'),
    ('program-advisory-registration-deleted', PROGRAM, sub('services.AddHostedService<TrustedProxiesAdvisory>();', '/* MUTANT: the registration is deleted */'), 'The_real_Program_registers_the_Production_proxy_advisory'),
    ('second-endpoint-defaults-call', PROGRAM, sub('    o.Limits.RequestHeadersTimeout', '    o.ConfigureEndpointDefaults(_ => { });   // MUTANT: replaces every earlier default\n    o.Limits.RequestHeadersTimeout'), 'No_source_file_calls_ConfigureEndpointDefaults'),
    ('listen-handle-allowed', CAP, sub('public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint;', 'public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint && endpoint is not FileHandleEndPoint;   // MUTANT'), 'ListenHandle_and_systemd_activated_sockets_are_refused'),
    ('named-pipe-allowed', CAP, sub('public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint;', 'public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint && endpoint is not NamedPipeEndPoint;   // MUTANT'), 'A_named_pipe_is_refused'),
    ('pool-check-excludes-the-pool', CAP, sub('if (n >= pool && !allowAbovePool)', 'if (n > pool && !allowAbovePool)   // MUTANT: a limit EQUAL to the pool is allowed'), 'A_limit_AT_or_above_the_app_pool_refuses_to_start'),
    ('global-limit-not-pool-checked', CAP, sub('global[key] = Checked(child.Value,', 'global[key] = PositiveInt(child.Value,   /* MUTANT */'), 'A_limit_AT_or_above_the_app_pool_refuses_to_start'),
    ('global-limit-prefix-unchecked', CAP, nth('if (!prefixes.Any(p => Under(key, p)))', 'if (false)   // MUTANT', 2), 'A_global_limit_must_name_a_path_under_a_capped_prefix'),
    ('shed-request-takes-a-client-slot', CAP, sub('            clientFull = count >= limit;\n            if (!clientFull)\n            {\n', '            clientFull = count >= limit;\n            if (!clientFull)\n            {\n                _inFlight[key] = count + 1;   // MUTANT: taken before the shed check and never given back for a shed request\n'), 'A_shed_request_takes_no_client_slot'),
    ('global-checked-before-the-client', CAP, sub('            clientFull = count >= limit;\n', '            clientFull = count >= limit && !(global is { } gg && _globalInFlight.GetValueOrDefault(gg.Prefix) >= gg.Limit);   // MUTANT: the global ceiling answers first\n'), 'The_per_client_check_runs_first'),
    ('reserved-first-octet-allowed', CAP, sub('if (Overlaps(bytes, length, Bytes("::"), 8) &&', 'if (false &&   /* MUTANT */'), 'Everything_in_the_reserved_first_octet_except_loopback_is_refused'),
    ('loopback-not-exempt-from-the-reserved-octet', CAP, sub('&& !(length == 128 && address.Equals(IPAddress.IPv6Loopback)))', '&& true)   // MUTANT: ::1 is refused too'), 'Private_loopback_and_narrow_public_ranges_are_accepted'),
    ('siit-not-named', CAP, sub(', ("::ffff:0:0:0", 96, "SIIT")', ''), 'SIIT_is_named_in_the_refusal'),
    ('zone-id-allowed', CAP, sub("value.Contains('%')", 'false   /* MUTANT */'), 'An_entry_with_a_zone_id_is_refused'),
]

rows = []
for i, (name, path, change, killer) in enumerate(M, 1):
    original = open(path).read()
    open(path, 'w').write(change(original))
    diff = subprocess.run(['git', 'diff', '--', path], capture_output=True, text=True, check=True).stdout
    open(path, 'w').write(original)
    assert diff.strip(), name
    patch = '%02d-%s.patch' % (i, name)
    open(os.path.join(HERE, patch), 'w').write(diff)
    rows.append((name, patch, killer, hashlib.sha256(diff.encode()).hexdigest()))

for f in os.listdir(HERE):
    if f.endswith('.patch') and f not in {r[1] for r in rows}:
        os.remove(os.path.join(HERE, f))   # a patch of an earlier round that nothing refers to any more
with open(os.path.join(HERE, 'mutants.tsv'), 'w') as f:
    f.write('# name<TAB>patch<TAB>a substring of the test that must fail<TAB>sha256 of the patch. Run by ../run-mutants.sh over the HEAD the patches were made against.\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print(len(rows), 'patches')
