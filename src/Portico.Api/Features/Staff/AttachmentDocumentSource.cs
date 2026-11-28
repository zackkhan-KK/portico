// The production IStaffDocumentSource: how a staff download reads a stored file, over IAttachmentStore. Main's route answers 503 downloads_unavailable until a source is registered; this is
// it. Three rules, in the order they bite:
//   * The key is UNTRUSTED. It is database-issued and opaque, but this does not rely on the caller having checked: the path is built by the store (IAttachmentStore.PathFor) from the tenant
//     ASKED ABOUT and the key, and PathFor refuses anything but the "uuid/uuid" the database issues (so an empty, rooted, backslashed, control-character, "." or ".." or empty-segment or
//     over-long key is refused before the database or the disk is asked anything). So the file is only ever looked for inside that tenant's own directory, and another tenant's key finds
//     nothing there.
//   * Only a file the database names for this tenant, and says is 'clean', is opened.
//   * 'clean' was a verdict about the bytes that were SCANNED. Those bytes are read here (at most AttachmentRules.HardMaxBytes), hashed as they are read, and compared with the SHA-256
//     stored at upload; what is returned is the very buffer that was hashed, so there is no moment between the check and the send in which the file on disk can change. A file that no
//     longer matches (or has no stored checksum, which no hash equals, or is over the cap) is a refusal: its bytes are never returned. (This check moved here from the route, W2.6.)
// OpenReadAsync is the seam's own method (null when nothing may be served); OpenVerifiedAsync says WHY, for a route that wants to tell "gone" from "changed" and audit it.
using System.Security.Cryptography;
using Dapper;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

public enum DocumentReadStatus { Opened, Missing, Changed }

/// <summary>What a verified read found. <see cref="Stream"/> is set only when <see cref="Status"/> is Opened (the caller disposes it).</summary>
public sealed record DocumentRead(DocumentReadStatus Status, Stream? Stream)
{
    public static readonly DocumentRead Missing = new(DocumentReadStatus.Missing, null);
    public static readonly DocumentRead Changed = new(DocumentReadStatus.Changed, null);
}

/// <summary>What the database says about one stored file.</summary>
public sealed record StoredDocument(Guid TenantId, string StorageKey, string ScanStatus, string Checksum);

/// <summary>The one question the source asks the database. A seam so the source can be tested without a request.</summary>
public interface IStoredDocuments
{
    Task<StoredDocument?> FindAsync(Guid tenantId, string storageKey, CancellationToken ct);
}

/// <summary>Asks in the request's own tenant transaction (row-level security), and refuses another tenant's id before asking at all.</summary>
public sealed class RequestStoredDocuments(RequestDb db, SessionContext session) : IStoredDocuments
{
    public async Task<StoredDocument?> FindAsync(Guid tenantId, string storageKey, CancellationToken ct)
    {
        if (tenantId != session.TenantId) return null;
        return await db.QuerySingleOrDefaultAsync<StoredDocument>(
            "select tenant_id, storage_key, scan_status, checksum from submission_document where storage_key = @storageKey", new { storageKey }, ct);
    }
}

public sealed class AttachmentDocumentSource(IAttachmentStore store, IStoredDocuments documents, ILogger<AttachmentDocumentSource> log) : IStaffDocumentSource
{
    private const int ChunkBytes = 81920;

    public async Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct) => (await OpenVerifiedAsync(tenantId, storageKey, ct)).Stream;

    public async Task<DocumentRead> OpenVerifiedAsync(Guid tenantId, string storageKey, CancellationToken ct)
    {
        string path;
        try { path = store.PathFor(tenantId, storageKey); }
        catch (ArgumentException) { return DocumentRead.Missing; }                          // not a key this system issues

        var record = await documents.FindAsync(tenantId, storageKey, ct);
        if (record is null || record.ScanStatus != "clean") return DocumentRead.Missing;

        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var content = new MemoryStream();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = new byte[ChunkBytes];
            int read;
            while ((read = await file.ReadAsync(chunk, ct)) > 0)
            {
                if (content.Length + read > AttachmentRules.HardMaxBytes) return Refuse(record, "it is longer than any file this system stores");
                hash.AppendData(chunk, 0, read);
                content.Write(chunk, 0, read);
            }

            // What was scanned is what was uploaded; what is served must be that, not whatever is on disk now.
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actual, record.Checksum, StringComparison.OrdinalIgnoreCase)) return Refuse(record, "it does not match the checksum stored at upload (or none was stored, so it cannot be shown to be the file that was uploaded)");

            content.Position = 0;
            return new DocumentRead(DocumentReadStatus.Opened, content);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return DocumentRead.Missing; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogError(e, "Could not read the stored file of tenant {Tenant}, key {Key}; nothing is served", tenantId, storageKey);
            return DocumentRead.Missing;
        }
    }

    private DocumentRead Refuse(StoredDocument record, string why)
    {
        log.LogError("The stored file of tenant {Tenant}, key {Key} is NOT served: {Why}", record.TenantId, record.StorageKey, why);
        return DocumentRead.Changed;
    }
}
