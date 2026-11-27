// STUBS for the red run (W2.2). Replaced by the real files in the next commit.
using Portico.Api.Features.Public;

namespace Portico.Api.Features.Public.Attachments;

public static class FileSniffer
{
    public static string? Sniff(Stream seekable) => null;
}

public static class FileNames
{
    public static string Sanitize(string? raw) => raw ?? "";
}

public sealed record IncomingFile(string FileName, long Length, Func<Stream> Open);

public sealed record AcceptedFile(FormField Field, string DisplayName, string ContentType, long Length, Func<Stream> Open);

public sealed record AttachmentCheck(IReadOnlyList<AcceptedFile> Accepted, IReadOnlyList<FieldError> Errors);

public sealed record AttachmentRules(int MaxFiles, long MaxBytes, IReadOnlyList<string> Accept)
{
    public const long HardMaxBytes = 10 * 1024 * 1024;
    public static readonly IReadOnlyList<string> ServerAllowed = [];
    public static AttachmentRules For(FormField field) => new(0, 0, []);
    public string Describe() => "";
}

public static class AttachmentChecker
{
    public static AttachmentCheck Check(FormField field, IReadOnlyList<IncomingFile> files) => new([], []);
}

public sealed record StagedFile(string Id, long Length, string Sha256);

public interface IAttachmentStore
{
    string Root { get; }
    Task<StagedFile> StageAsync(Stream content, CancellationToken ct);
    Task CommitAsync(StagedFile staged, Guid tenantId, string storageKey, CancellationToken ct);
    Task DiscardAsync(StagedFile staged);
    Task DeleteAsync(Guid tenantId, string storageKey);
    string PathFor(Guid tenantId, string storageKey);
}

public sealed class LocalDiskAttachmentStore(string root, string contentRoot) : IAttachmentStore
{
    public string Root => root;
    public Task<StagedFile> StageAsync(Stream content, CancellationToken ct) => throw new NotImplementedException();
    public Task CommitAsync(StagedFile staged, Guid tenantId, string storageKey, CancellationToken ct) => throw new NotImplementedException();
    public Task DiscardAsync(StagedFile staged) => throw new NotImplementedException();
    public Task DeleteAsync(Guid tenantId, string storageKey) => throw new NotImplementedException();
    public string PathFor(Guid tenantId, string storageKey) => throw new NotImplementedException();
}
