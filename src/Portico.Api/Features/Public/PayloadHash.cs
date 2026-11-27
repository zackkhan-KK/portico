// The SHA-256 the database stores as submission.payload_hash and compares on every reuse of an idempotency key.
//
// It covers everything that makes two submissions "the same": the key itself (so a hash is useless to anyone who does not
// hold the key, and two keys never share one), the form, its version, the VALIDATED answers in a fixed order, and the
// checksums of any attached files in a fixed order. It is computed from what the server accepted, never from the raw
// request, so a page post and a JSON post of the same answers under the same key hash alike.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Portico.Api.Features.Public;

public static class PayloadHash
{
    public static string Compute(string idempotencyKey, string formKey, int version,
        IReadOnlyDictionary<string, object> data, IReadOnlyCollection<string> fileChecksums)
    {
        var ordered = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (k, v) in data) ordered[k] = v;
        var canonical = JsonSerializer.Serialize(ordered);
        var files = string.Join(",", fileChecksums.Order(StringComparer.Ordinal));

        var bytes = Encoding.UTF8.GetBytes($"{idempotencyKey}\n{formKey}\n{version}\n{canonical}\n{files}");
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
