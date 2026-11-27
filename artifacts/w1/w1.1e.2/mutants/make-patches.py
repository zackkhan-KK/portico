#!/usr/bin/env python3
"""Regenerates the W1.1e.2 mutant patches in this directory from the CURRENT source (run from the repository root, with a clean tree):

    python3 artifacts/w1/w1.1e.2/mutants/make-patches.py

Each mutant is one small text change to one file (a wall of this slice made inert: X-Forwarded-Proto, the upload rate, the new capped prefixes, the listener order).
The patch (a `git diff`), its sha256 and the NAME OF THE TEST THAT MUST FAIL are written to mutants.tsv; ../run-mutants.sh applies each patch to HEAD, runs the
focused tests and requires the named test to fail. The patches are the committed record; this script exists so they can be regenerated when the code they patch changes."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w1/w1.1e.2/mutants'
CAP = 'src/Portico.Api/Infrastructure/Http/ConcurrencyCap.cs'
RATE = 'src/Portico.Api/Infrastructure/Http/UploadRateLimit.cs'
PROGRAM = 'src/Portico.Api/Program.cs'
FRAMEWORK = 'src/Portico.Api/Infrastructure/Http/FrameworkForwardedHeaders.cs'


def sub(old, new, count=1):
    def f(s):
        assert old in s, 'missing: ' + old[:90]
        return s.replace(old, new, count)
    return f


def rate_before_cap(s):
    rate = 'app.UseMiddleware<UploadRateLimitMiddleware>();'
    cap = 'app.UseMiddleware<ConcurrencyCapMiddleware>();'
    assert rate in s and cap in s
    s = s.replace(cap, rate + ' ' + cap, 1)     # the rate limit now runs first ...
    i = s.index(rate, s.index(cap))             # ... and the original registration, after the cap, is removed
    return s[:i] + '/* MUTANT: moved before the cap */' + s[i + len(rate):]


METHODS = 'HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method)'
SCHEME_CHECK = 'if (!string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) && !string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))'
STASH = '        app.Use((ctx, next) => { ctx.Items[SchemeBeforeForwarding] = ctx.Request.Scheme; return next(ctx); });\n'

# name, file, the change, a substring of the test whose failure kills it
M = [
    # ---- gap 24: X-Forwarded-Proto ----
    ('proto-flag-removed', CAP, sub('ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto', 'ForwardedHeaders.XForwardedFor'),
     'A_trusted_proxy_saying_https_with_an_https_Origin_gets_the_write_through'),
    ('proto-believed-from-anyone', CAP, sub('        app.UseForwardedHeaders(options);\n',
     '        app.UseForwardedHeaders(options);\n        app.Use((ctx, next) => { var p = ctx.Request.Headers["X-Forwarded-Proto"].ToString(); if (p.Length > 0) ctx.Request.Scheme = p.Split(\',\')[^1].Trim(); return next(ctx); });   // MUTANT: from anyone\n'),
     'A_peer_that_is_not_a_trusted_proxy_saying_https_stays_http_and_the_https_write_is_refused'),
    ('proto-leftmost-hop', CAP, sub(STASH, STASH + '        app.Use((ctx, next) => { var v = ctx.Request.Headers["X-Forwarded-Proto"].ToString(); if (v.Contains(\',\')) ctx.Request.Headers["X-Forwarded-Proto"] = string.Join(", ", v.Split(\',\').Select(x => x.Trim()).Reverse()); return next(ctx); });   // MUTANT: the left-most hop wins\n'),
     'A_list_takes_the_right_most_hop_like_X_Forwarded_For_does'),
    ('proto-defaults-to-https', CAP, sub('        app.UseForwardedHeaders(options);\n',
     '        app.UseForwardedHeaders(options);\n        app.Use((ctx, next) => { if (!ctx.Request.Headers.ContainsKey("X-Forwarded-Proto")) ctx.Request.Scheme = "https"; return next(ctx); });   // MUTANT\n'),
     'With_no_header_a_trusted_proxy_changes_nothing'),
    ('proto-any-scheme-believed', CAP, sub('else ctx.Request.Scheme = ctx.Items[SchemeBeforeForwarding] as string ?? "http";', '// MUTANT: any scheme-shaped token from a trusted proxy is kept'),
     'A_value_that_is_not_http_or_https_is_not_believed_even_from_a_trusted_proxy'),
    ('forward-limit-ignored', CAP, sub('ForwardLimit = forwardLimit,', 'ForwardLimit = 1,'),
     'With_two_trusted_hops_the_proto_and_the_client_address_come_from_the_same_hop'),
    ('program-forwarded-headers-deleted', PROGRAM, sub('app.UsePorticoForwardedHeaders(builder.Configuration);', '/* MUTANT: the forwarded-headers line is deleted */'),
     'The_real_Program_believes_the_proto_from_a_configured_proxy'),
    # ---- gap 18 / decision 3: the upload rate ----
    ('rate-never-refuses', RATE, sub('if (client.Admitted.Count >= _limit)', 'if (client.Admitted.Count >= _limit + 100000)'),
     'The_default_is_six_a_minute_per_client_and_the_seventh_is_refused'),
    ('rate-off-by-one', RATE, sub('if (client.Admitted.Count >= _limit)', 'if (client.Admitted.Count > _limit)'),
     'The_default_is_six_a_minute_per_client_and_the_seventh_is_refused'),
    ('rate-default-one', RATE, sub('public const int DefaultPerMinute = 6;', 'public const int DefaultPerMinute = 1;'),
     'The_default_is_six_a_minute_per_client_and_the_seventh_is_refused'),
    ('rate-refused-counted', RATE, sub('retryAfter = Math.Max(1, (int)Math.Ceiling(Window.TotalSeconds - SecondsSince(client.Admitted.Peek(), now)));',
     '{ retryAfter = Math.Max(1, (int)Math.Ceiling(Window.TotalSeconds - SecondsSince(client.Admitted.Peek(), now))); client.Admitted.Enqueue(now); }   // MUTANT: a refused attempt is counted'),
     'A_refused_attempt_does_not_extend_the_wait'),
    ('rate-window-never-slides', RATE, sub('while (client.Admitted.Count > 0 && SecondsSince(client.Admitted.Peek(), now) >= Window.TotalSeconds) client.Admitted.Dequeue();',
     '// MUTANT: nothing ever leaves the window'),
     'The_window_slides_a_slot_frees_when_the_oldest_upload_is_a_minute_old'),
    ('rate-key-on-full-ipv6', RATE, sub('var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);', 'var key = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";'),
     'An_IPv6_client_is_its_slash_64_and_an_IPv4_mapped_address_is_the_IPv4_client'),
    ('rate-no-peer-free-pass', RATE, sub('var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);',
     'if (ctx.Connection.RemoteIpAddress is null) { await _next(ctx); return; }   // MUTANT\n        var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);'),
     'A_request_with_no_peer_address_is_one_client_not_a_free_pass'),
    ('rate-reads-counted', RATE, sub('if (' + METHODS + '\n            || !ConcurrencyCapMiddleware.Under', 'if (!ConcurrencyCapMiddleware.Under'),
     'Only_writes_to_the_upload_path_are_counted'),
    ('rate-post-only', RATE, sub(METHODS, '!HttpMethods.IsPost(method)'),
     'Every_write_method_counts_not_only_POST'),
    ('rate-path-not-canonical', RATE, sub('ConcurrencyCapMiddleware.Canonical(ctx.Request.Path.Value ?? "")', 'ctx.Request.Path.Value ?? ""'),
     'The_path_is_judged_the_way_the_cap_judges_it'),
    ('rate-retry-after-dropped', RATE, sub('ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);', '// MUTANT: no Retry-After'),
     'The_refusal_is_a_429_in_plain_words_with_Retry_After_and_the_endpoint_is_not_reached'),
    ('rate-connection-close-dropped', RATE, sub('if (HttpProtocol.IsHttp10(ctx.Request.Protocol) || HttpProtocol.IsHttp11(ctx.Request.Protocol)) ctx.Response.Headers.Connection = "close";', '// MUTANT: no Connection: close'),
     'A_refused_request_does_not_read_its_body_and_on_HTTP_1_closes_the_connection'),
    ('rate-never-forgets-idle', RATE, sub('if (_clients.Count > PruneAbove && now >= _nextSweep)', 'if (false)   // MUTANT: idle clients are never swept'),
     'A_client_that_has_been_quiet_for_a_minute_is_forgotten'),
    ('rate-setting-unvalidated', RATE, sub('else if (!(int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out _limit) && _limit is >= 1 and <= MaxPerMinute))',
     'else if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out _limit))'),
     'A_setting_that_is_not_a_whole_number_from_1_to_1000_refuses_to_start'),
    ('rate-registration-deleted', PROGRAM, sub('app.UseMiddleware<UploadRateLimitMiddleware>();', '/* MUTANT: the registration is deleted */'),
     'The_real_pipeline_refuses_the_third_upload_in_a_minute_in_plain_words_and_writes_no_row'),
    ('rate-before-the-cap', PROGRAM, rate_before_cap,
     'A_request_the_cap_refused_did_not_spend_the_rate_budget'),
    # ---- round 2: the table is bounded (security 1, QA 4) ----
    ('rate-sweep-every-request', RATE, sub('if (_clients.Count > PruneAbove && now >= _nextSweep)', 'if (_clients.Count > PruneAbove)   // MUTANT: the table is walked on every request'),
     'A_flood_of_live_distinct_clients_keeps_the_table_within_the_ceiling_and_sweeps_at_most_once_in_the_interval'),
    ('rate-sweep-drops-active-clients', RATE, sub('if (client.Admitted.Count == 0 || SecondsSince(client.Newest, now) >= Window.TotalSeconds) (idle ??= []).Add(key);',
     '(idle ??= []).Add(key);   // MUTANT: the sweep drops every client, active ones included'),
     'A_client_that_exhausted_its_limit_is_still_refused_after_a_flood_forces_a_sweep'),
    ('rate-no-ceiling', RATE, sub('if (_clients.Count >= MaxClients)', 'if (false)   // MUTANT: no ceiling'),
     'A_flood_of_live_distinct_clients_keeps_the_table_within_the_ceiling_and_sweeps_at_most_once_in_the_interval'),
    ('rate-overflow-not-shared', RATE, sub('key = $"overflow:{(uint)StringComparer.Ordinal.GetHashCode(key) % OverflowShards}";', 'key = $"overflow:{key}";   // MUTANT: every overflow client its own entry'),
     'A_flood_of_live_distinct_clients_keeps_the_table_within_the_ceiling_and_sweeps_at_most_once_in_the_interval'),
    ('rate-lock-removed', RATE, sub('        lock (_gate)\n        {\n            if (_clients.Count > PruneAbove', '        // MUTANT: no lock\n        {\n            if (_clients.Count > PruneAbove'),
     'Hammered_by_dedicated_threads_the_limiter_admits_exactly_the_limit_in_every_round'),
    ('rate-boundary-exclusive', RATE, sub('SecondsSince(client.Admitted.Peek(), now) >= Window.TotalSeconds) client.Admitted.Dequeue();', 'SecondsSince(client.Admitted.Peek(), now) > Window.TotalSeconds) client.Admitted.Dequeue();'),
     'A_slot_frees_at_exactly_sixty_seconds_and_not_a_millisecond_before'),
    ('advisory-silent-about-uploads', CAP, sub('ONE upload budget of {UploadsPerMinute} per minute', 'ONE budget of {UploadsPerMinute}'),
     'The_Production_warning_names_the_upload_budget_everyone_behind_the_proxy_would_share'),
    # ---- round 2: the rate key is the forwarded client (security 2) ----
    ('rate-before-forwarded-headers', PROGRAM, lambda s: sub('app.UsePorticoForwardedHeaders(builder.Configuration);', 'app.UseMiddleware<UploadRateLimitMiddleware>();   // MUTANT: before the forwarded headers\napp.UsePorticoForwardedHeaders(builder.Configuration);')(
        sub('app.UseMiddleware<UploadRateLimitMiddleware>();', '/* MUTANT: moved before the forwarded headers */')(s)),   # the original registration (after the cap) goes first, then the new one is inserted
     'Behind_a_trusted_proxy_two_forwarded_clients_have_separate_upload_budgets'),
    # ---- round 2: the framework switch (security 3) ----
    ('framework-check-call-deleted', PROGRAM, sub('FrameworkForwardedHeaders.Check(builder.Configuration, builder.Environment);', '/* MUTANT: the check is deleted */'),
     'The_real_Program_makes_the_check_before_it_builds_the_host'),
    ('framework-check-always-allows', FRAMEWORK, sub('if (env.IsDevelopment() || env.IsEnvironment("Testing")) return;', 'return;   // MUTANT'),
     'Outside_Development_and_Testing_the_switch_refuses_to_start'),
    ('framework-check-case-sensitive', FRAMEWORK, sub('"true", StringComparison.OrdinalIgnoreCase', '"true", StringComparison.Ordinal'),
     'Every_spelling_the_framework_reads_is_refused'),
    ('framework-check-allowed-in-production', FRAMEWORK, sub('if (env.IsDevelopment() || env.IsEnvironment("Testing")) return;', 'if (env.IsDevelopment() || env.IsEnvironment("Testing") || env.IsProduction()) return;'),
     'Outside_Development_and_Testing_the_switch_refuses_to_start'),
    # ---- round 2: the scheme and the header counts (security 4, 5) ----
    ('proto-not-lowercased', CAP, sub('if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)) ctx.Request.Scheme = "https";\n            else if (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)) ctx.Request.Scheme = "http";',
     'if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) || string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)) { }   // MUTANT: kept as written'),
     'An_accepted_scheme_is_lower_case_so_nothing_that_compares_it_exactly_is_surprised'),
    ('header-symmetry-required', CAP, sub('RequireHeaderSymmetry = false', 'RequireHeaderSymmetry = true'),
     'With_two_trusted_hops_and_one_proto_value_the_scheme_comes_from_the_hop_nearest_us_and_the_client_from_the_second'),
    # ---- W1.1e.3: the cleared defaults, the real environment variables, the Unix socket with HTTP/1 and 2 ----
    ('known-proxies-not-cleared', CAP, sub('options.KnownProxies.Clear();', '// MUTANT: the framework default (the IPv6 loopback) stays trusted'),
     'An_IPv6_loopback_peer_that_Http_TrustedProxies_does_not_name_is_not_trusted'),
    ('known-ip-networks-not-cleared', CAP, sub('options.KnownIPNetworks.Clear();', '// MUTANT: the framework default (127.0.0.0/8) stays trusted'),
     'A_peer_that_is_not_a_trusted_proxy_saying_https_stays_http_and_the_https_write_is_refused'),
    ('framework-check-reads-the-wrong-key', FRAMEWORK, sub('config["ForwardedHeaders_Enabled"]', 'config["ForwardedHeaders_EnabledX"]'),
     'ASPNETCORE_FORWARDEDHEADERS_ENABLED_true_in_a_Production_process_refuses_to_start'),
    ('tcp-only-factory-binds-everything', CAP, sub('public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint;', 'public bool CanBind(EndPoint endpoint) => false;   // MUTANT: it never takes an endpoint, so the socket transport binds the Unix socket'),
     'A_Unix_socket_asked_for_with_HTTP_1_and_2_is_refused_by_OUR_factory_and_says_not_TCP'),
    # ---- F3: the new capped prefixes ----
    ('account-not-capped', CAP, sub('["/api", "/register", "/account", "/staff"]', '["/api", "/register", "/staff"]'),
     'The_account_and_staff_pages_are_capped_with_the_API_budget'),
    ('staff-not-capped', CAP, sub('["/api", "/register", "/account", "/staff"]', '["/api", "/register", "/account"]'),
     'The_account_and_staff_pages_are_capped_with_the_API_budget'),
    # ---- the listener items ----
    ('program-registers-a-listener-factory-after-ours', PROGRAM, sub('services.AddTcpOnlyListeners();', 'services.AddTcpOnlyListeners();\nservices.AddSingleton<Microsoft.AspNetCore.Connections.IConnectionListenerFactory, Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportFactory>();   // MUTANT: a transport factory registered after ours'),
     'The_tcp_only_listener_factory_is_the_LAST_IConnectionListenerFactory_on_the_real_host'),
    ('program-adds-UseSockets', PROGRAM, sub('services.AddTcpOnlyListeners();', 'services.AddTcpOnlyListeners();\nbuilder.WebHost.UseSockets();   // MUTANT'),
     'No_source_file_calls_ConfigureEndpointDefaults_UseSockets_UseNamedPipes_or_UseQuic'),
    ('program-adds-UseNamedPipes', PROGRAM, sub('services.AddTcpOnlyListeners();', 'services.AddTcpOnlyListeners();\nbuilder.WebHost.UseNamedPipes();   // MUTANT'),
     'No_source_file_calls_ConfigureEndpointDefaults_UseSockets_UseNamedPipes_or_UseQuic'),
    ('program-adds-UseQuic', PROGRAM, sub('services.AddTcpOnlyListeners();', 'services.AddTcpOnlyListeners();\nbuilder.WebHost.UseQuic();   // MUTANT'),
     'No_source_file_calls_ConfigureEndpointDefaults_UseSockets_UseNamedPipes_or_UseQuic'),
    ('endpoint-defaults-call-with-a-space', PROGRAM, sub('    o.Limits.RequestHeadersTimeout', '    o.ConfigureEndpointDefaults (_ => { });   // MUTANT: the old per-line pin (Contains("ConfigureEndpointDefaults(")) did not see a space\n    o.Limits.RequestHeadersTimeout'),
     'No_source_file_calls_ConfigureEndpointDefaults_UseSockets_UseNamedPipes_or_UseQuic'),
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
        os.remove(os.path.join(HERE, f))   # a patch that nothing refers to any more
with open(os.path.join(HERE, 'mutants.tsv'), 'w') as f:
    f.write('# name<TAB>patch<TAB>a substring of the test that must fail<TAB>sha256 of the patch. Run by ../run-mutants.sh over the HEAD the patches were made against.\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print(len(rows), 'patches')
