namespace Portico.Api.Features.Staff;

/// <summary>
/// How staff download reads stored file. storage workstream supplies implementation (for example over
/// IAttachmentStore).
///
/// CONTRACT for implementation: <c>storageKey</c> is OPAQUE and DATABASE-ISSUED, and it always scoped by
/// <c>tenantId</c>. It is never path caller chose. endpoint refuses any key empty, rooted, holds
/// backslash or control character, or has "." or ".." or empty segment, before calling this;
/// implementation must still treat input untrusted and resolve it only inside tenant's own area.
/// </summary>
public interface IStaffDocumentSource
{
    /// <summary>The file's content, or null when storage no longer holds it. caller disposes stream.</summary>
    Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct);
}
