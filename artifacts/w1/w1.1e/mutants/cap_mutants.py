import subprocess, shutil, re, os, sys
repo = os.getcwd()
target = 'src/Portico.Api/Infrastructure/Http/ConcurrencyCap.cs'
final = open('/private/tmp/w5-tools/ConcurrencyCap.final.cs').read()
out = 'artifacts/w1/w1.1e/mutants'
os.makedirs(out, exist_ok=True)

def mutate_never_release(s):
    old = """            lock (_gate)
            {
                var left = _inFlight[key] - 1;
                if (left <= 0) _inFlight.Remove(key); else _inFlight[key] = left;
            }"""
    assert old in s
    return s.replace(old, "            // MUTANT: the slot is never given back")

def mutate_full_ipv6(s):
    old = "public static string Key(IPAddress? address) => AuthRateLimiter.NormalizeIp(address?.ToString());"
    assert old in s
    return s.replace(old, 'public static string Key(IPAddress? address) => address is null ? "unknown" : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();   // MUTANT: the full IPv6 address, not its /64')

def mutate_trust_everything(s):
    # a third useful mutant: believe X-Forwarded-For from anyone (empty known-proxy list means "trust all" in the framework once cleared and a wildcard is allowed)
    old = 'if (entries.Count == 0) return app;'
    assert old in s
    return s.replace(old, 'if (entries.Count == 0) return app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1, RequireHeaderSymmetry = false, KnownProxies = { }, KnownIPNetworks = { new System.Net.IPNetwork(IPAddress.Any, 0), new System.Net.IPNetwork(IPAddress.IPv6Any, 0) } });   // MUTANT: believe everyone')

mutants = [('never-release-slot', mutate_never_release), ('key-on-full-ipv6', mutate_full_ipv6), ('trust-x-forwarded-for-from-anyone', mutate_trust_everything)]
summary = []
try:
    for name, fn in mutants:
        open(target, 'w').write(fn(final))
        b = subprocess.run(['dotnet', 'build', 'tests/Portico.Api.Tests', '-v', 'q'], capture_output=True, text=True)
        if ' 0 Error(s)' not in b.stdout:
            print(name, 'BUILD FAILED'); print(b.stdout[-800:]); summary.append((name, 'build failed', [])); continue
        t = subprocess.run(['dotnet', 'test', 'tests/Portico.Api.Tests', '--no-build', '--filter', 'FullyQualifiedName~ConcurrencyCap', '--blame-hang-timeout', '120s'], capture_output=True, text=True)
        log = t.stdout + t.stderr
        failed = re.findall(r'^  Failed (\S+?)(?: \[|\()', log, re.M)
        res = re.search(r'^(Passed|Failed)!.*$', log, re.M)
        open(f'{out}/{name}.log', 'w').write(f'MUTANT {name}\n' + (res.group(0) if res else 'no summary line') + '\n' + '\n'.join(sorted(set(failed))) + '\n')
        summary.append((name, res.group(0) if res else 'no summary', sorted(set(failed))))
        print(name, '=>', res.group(0) if res else 'no summary', '| killed by', len(set(failed)))
finally:
    open(target, 'w').write(final)
