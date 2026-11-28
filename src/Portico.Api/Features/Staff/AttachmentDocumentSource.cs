// W2.6 red stub: compile-only. The tests of StaffDocumentSourceTests fail against it.
namespace Portico.Api.Features.Staff;

public enum DocumentReadStatus { Opened, Missing, Changed }

public sealed record DocumentRead(DocumentReadStatus Status, Stream? Stream)
{
    public static readonly DocumentRead Missing = new(DocumentReadStatus.Missing, null);
}

public sealed record StoredDocument(Guid TenantId, string StorageKey, string ScanStatus, string Checksum);

public interface IStoredDocuments
{
    Task<StoredDocument?> FindAsync(Guid tenantId, string storageKey, CancellationToken ct);
}

public sealed class AttachmentDocumentSource(Portico.Api.Features.Public.Attachments.IAttachmentStore store, IStoredDocuments documents, ILogger<AttachmentDocumentSource> log) : IStaffDocumentSource
{
    public Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct) => Task.FromResult<Stream?>(null);
    public Task<DocumentRead> OpenVerifiedAsync(Guid tenantId, string storageKey, CancellationToken ct) => Task.FromResult(DocumentRead.Missing);
}
