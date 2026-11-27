// Gets accepted files onto disk and into upload_intent, ready for public_submit to attach.
//
// The only anonymous write paths are the two definer functions of migration 004, so this goes through
// them and no wider: issue_upload_intent(tenant, type, size, ip_hash) issues a random key, and
// public_submit(..., storage_keys, ...) later consumes it. Today those functions record the type and size
// that are PASSED to issue_upload_intent (so we pass the sniffed type and the actual size), store the
// storage key in place of the file name, and store an empty checksum. Keeping the original name and the
// SHA-256 needs a function change; see the W2.2 report for the contract.
//
// Sequence per file: stage on disk (hashing), ask the database for a key, move the file to its final
// place under the tenant. If anything fails, everything this request put on disk is removed and the
// request's transaction (which holds the intents) rolls back.
using System.Security.Cryptography;
using System.Text;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Public.Attachments;

public sealed record StoredAttachments(IReadOnlyList<string> Keys)
{
    public static readonly StoredAttachments None = new([]);
    public string[]? KeysOrNull => Keys.Count == 0 ? null : [.. Keys];
}

public sealed class AttachmentService(RequestDb db, SessionContext session, IAttachmentStore store, ILogger<AttachmentService> log)
{
    public async Task<StoredAttachments> StoreAsync(IReadOnlyList<AcceptedFile> files, string? clientIp, CancellationToken ct)
    {
        if (files.Count == 0) return StoredAttachments.None;

        var ipHash = clientIp is null ? null : Hash(session.TenantId + "|" + clientIp);
        var keys = new List<string>();
        StagedFile? inFlight = null;
        try
        {
            foreach (var file in files)
            {
                await using var content = file.Open();
                inFlight = await store.StageAsync(content, ct);
                if (inFlight.Length != file.Length) throw new InvalidDataException("The file changed while it was being received.");

                var key = await db.QuerySingleOrDefaultAsync<string>(
                    "select storage_key from issue_upload_intent(@tenant, @type, @size, @ip)",
                    new { tenant = session.TenantId, type = file.ContentType, size = inFlight.Length, ip = ipHash }, ct)
                    ?? throw new InvalidOperationException("issue_upload_intent returned no key.");

                await store.CommitAsync(inFlight, session.TenantId, key, ct);
                inFlight = null;
                keys.Add(key);
            }
        }
        catch
        {
            if (inFlight is not null) await store.DiscardAsync(inFlight);
            await DeleteAsync(new StoredAttachments(keys));
            throw;
        }
        return new StoredAttachments(keys);
    }

    /// <summary>Removes files this request stored, after a later step failed. Never throws.</summary>
    public async Task DeleteAsync(StoredAttachments stored)
    {
        foreach (var key in stored.Keys)
        {
            try { await store.DeleteAsync(session.TenantId, key); }
            catch (Exception e) { log.LogWarning(e, "Could not remove stored attachment {Key}; the orphan sweep will", key); }
        }
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
