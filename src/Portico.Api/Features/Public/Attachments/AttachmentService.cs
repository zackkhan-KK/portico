// Gets accepted files onto disk and into upload_intent, ready for public_submit to attach.
//
// The only anonymous write paths are the two definer functions of migration 004, so this goes through
// them and no wider: issue_upload_intent(tenant, type, size, ip_hash) issues a random key, and
// public_submit(..., storage_keys, ...) later consumes it. Today those functions record the type and size
// that are PASSED to issue_upload_intent (so we pass the sniffed type and the actual size), store the
// storage key in place of the file name, and store an empty checksum. Keeping the original name and the
// SHA-256 needs a function change; see the W2.2 report for the contract.
//
// Sequence: stage EVERY file on disk first (hashing), and only then, for each file in turn, ask the database for a key and move the file to its
// final place under the tenant. The first issue_upload_intent takes the tenant's quota lock, which is held to the end of the request's transaction;
// staging first means the lock is never held while a later file is still being read. If anything fails, everything this request put on disk is removed
// and the request's transaction (which holds the intents) rolls back.
using System.Security.Cryptography;
using System.Text;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

using Npgsql;

namespace Portico.Api.Features.Public.Attachments;

/// <summary>The database refused one more upload from this source or tenant (the 011 quota). The visitor is asked to try again later.</summary>
public sealed class UploadQuotaException() : Exception("Too many uploads are waiting. Try again later.");

public sealed record StoredAttachments(IReadOnlyList<string> Keys, IReadOnlyList<string> Checksums, bool HasSavepoint = false)
{
    public static readonly StoredAttachments None = new([], []);
    public string[]? KeysOrNull => Keys.Count == 0 ? null : [.. Keys];
}

public sealed class AttachmentService(RequestDb db, SessionContext session, IAttachmentStore store, IpHashSecret ipSecret, ILogger<AttachmentService> log)
{
    public async Task<StoredAttachments> StoreAsync(IReadOnlyList<AcceptedFile> files, string? clientIp, CancellationToken ct)
    {
        if (files.Count == 0) return StoredAttachments.None;

        var ipHash = clientIp is null ? null : IpHasher.Hash(ipSecret.Value, session.TenantId, clientIp);
        var keys = new List<string>();
        var checksums = new List<string>();
        // One savepoint around everything this request does for its attachments (the intents it issues), so a refusal
        // later (conflict, stale version, replay, any failure) can roll the intents away with the files.
        await db.ExecuteAsync("savepoint attachments", null, ct);
        var staged = new List<StagedFile>();
        var next = 0;                                                   // the first staged file not yet given a key and a place
        try
        {
            // 1. Every file onto disk, before the first intent exists (so before the tenant lock is taken).
            foreach (var file in files)
            {
                await using var content = file.Open();
                var one = await store.StageAsync(content, ct);
                staged.Add(one);
                if (one.Length != file.Length) throw new InvalidDataException("The file changed while it was being received.");
            }

            // 2. Now the intents and the final places, quickly: the lock is held from the first of these to the commit.
            for (; next < files.Count; next++)
            {
                var file = files[next];
                var one = staged[next];
                var key = await db.QuerySingleOrDefaultAsync<string>(
                    "select storage_key from issue_upload_intent(@tenant, @type, @size, @ip, @filename, @sha)",
                    new { tenant = session.TenantId, type = file.ContentType, size = one.Length, ip = ipHash, filename = file.DisplayName, sha = one.Sha256 }, ct)
                    ?? throw new InvalidOperationException("issue_upload_intent returned no key.");

                await store.CommitAsync(one, session.TenantId, key, ct);
                keys.Add(key);
                checksums.Add(one.Sha256);
            }
        }
        catch (Exception e)
        {
            // Whatever was staged and not yet moved is discarded; what was moved is removed with its intent.
            for (var i = next; i < staged.Count; i++) await store.DiscardAsync(staged[i]);
            await DeleteAsync(new StoredAttachments(keys, checksums, HasSavepoint: true));
            // The database's own backstop (011: 54000 upload_quota_exceeded), or a wait for the tenant lock that ran out (55P03), is the visitor's "try again
            // later", not a server fault. (Not an SQLSTATE of class 53: Npgsql reads that class as transient and ends the transaction, which would take the
            // savepoint rollback with it.)
            if (IsUploadQuota(e) || IsLockTimeout(e)) throw new UploadQuotaException();
            throw;
        }
        var stored = new StoredAttachments(keys, checksums, HasSavepoint: true);
        _tracked = stored;
        return stored;
    }

    private StoredAttachments? _tracked;

    /// <summary>
    /// Undoes what this request did for its attachments: rolls the issued intents back to the savepoint and removes the
    /// files from disk, in that order, so the database never names a file that is gone and no file outlives its intent.
    /// Never throws: the caller is already handling a refusal.
    /// </summary>
    /// <summary>
    /// For a REFUSED but healthy request (a replay, a conflict, a stale version): the transaction is fine, so the request's
    /// own unconsumed intents are removed THROUGH delete_own_unconsumed_upload_keys, which re-checks consumed_at is null and
    /// returns the keys it really removed. Files are deleted only for those keys: a key that turned out to be consumed (it
    /// belongs to a document) is never touched, whatever the submit result said.
    /// </summary>
    public async Task DiscardAfterRefusalAsync(StoredAttachments stored)
    {
        try
        {
            if (stored.Keys.Count > 0)
            {
                // The request path's OWN delete: it removes only intents this transaction inserted, whatever it is asked to remove (the sweep's
                // delete belongs to portico_scanner, which the request path is not).
                var removed = (await db.QueryAsync<string>(
                    "select storage_key from delete_own_unconsumed_upload_keys(@tenant, @keys::text[])",
                    new { tenant = session.TenantId, keys = stored.Keys.ToArray() }, CancellationToken.None)).ToList();
                foreach (var key in removed)
                    try { await store.DeleteAsync(session.TenantId, key); }
                    catch (Exception e) { log.LogWarning(e, "Could not remove stored attachment {Key}; the sweep will", key); }
            }
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Could not remove a refused request's intents; falling back to the savepoint");
            await DeleteAsync(stored);
        }
        if (ReferenceEquals(_tracked, stored)) _tracked = null;
    }

    public async Task DeleteAsync(StoredAttachments stored)
    {
        if (stored.HasSavepoint)
        {
            try { await db.ExecuteAsync("rollback to savepoint attachments", null, CancellationToken.None); }
            catch (Exception e) { log.LogWarning(e, "Could not roll back the attachment intents; the sweep will remove them"); }
        }
        foreach (var key in stored.Keys)
        {
            try { await store.DeleteAsync(session.TenantId, key); }
            catch (Exception e) { log.LogWarning(e, "Could not remove stored attachment {Key}; the sweep will", key); }
        }
        if (ReferenceEquals(_tracked, stored)) _tracked = null;
    }

    /// <summary>The 011 quota: SQLSTATE 54000 AND its message, so another program-limit error is never mistaken for it.</summary>
    /// <summary>A wait for the tenant's quota lock that ran out (55P03, from issue_upload_intent's lock_timeout of 3 s): the visitor's "try again later" too.</summary>
    public static bool IsLockTimeout(Exception e) => e is PostgresException { SqlState: "55P03" };

    public static bool IsUploadQuota(Exception e) => e is PostgresException { SqlState: "54000", MessageText: "upload_quota_exceeded" };

    /// <summary>True when the failure is an ANSWER from the database (it said no, so nothing was committed), however it is wrapped.</summary>
    public static bool IsDefiniteRollback(Exception e) => e switch
    {
        // An ANSWER from a server that is still running a normal statement: severity ERROR, and not a connection failure (class 08) or an
        // operator intervention (class 57: a shutdown, a terminated backend). Those arrive as FATAL while the commit may or may not have completed.
        // InvariantSeverity, never Severity: the server's own words ("ERREUR", "FEHLER") follow its lc_messages, and a comparison with "ERROR" would then be false for a
        // definite refusal (files kept for good) and, with a word that happens to read as ERROR on a FATAL answer, true for an unknown outcome (files lost).
        PostgresException pe => pe.InvariantSeverity == "ERROR" && !pe.SqlState.StartsWith("08", StringComparison.Ordinal) && !pe.SqlState.StartsWith("57", StringComparison.Ordinal),
        AggregateException a => a.InnerExceptions.Any(IsDefiniteRollback),
        _ => e.InnerException is not null && IsDefiniteRollback(e.InnerException),
    };

    /// <summary>
    /// Called when the request's COMMIT fails after the files were stored: the intents are gone with the transaction, so
    /// every file this request stored is now unreferenced and is removed. Never throws.
    /// </summary>
    public async Task DeleteTrackedAsync(Exception cause)
    {
        // Only when the database DEFINITELY refused the commit. A connection that broke or a call that timed out may have committed: then the rows
        // exist and the files are theirs. Those are left for the reconcile pass, which asks the database before it removes anything.
        if (!IsDefiniteRollback(cause)) { _tracked = null; return; }
        if (_tracked is null) return;
        foreach (var key in _tracked.Keys)
        {
            try { await store.DeleteAsync(session.TenantId, key); }
            catch (Exception e) { log.LogWarning(e, "Could not remove stored attachment {Key} after a failed commit", key); }
        }
        _tracked = null;
    }

}
