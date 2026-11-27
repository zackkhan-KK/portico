// What the REQUEST path may do about scanning: read a document, and ask the worker to look at it. Nothing more.
//
// The request path cannot record a verdict. set_document_scan_status is executable by portico_scanner only (990), and it checks the
// session's LOGIN role itself, so a request that has been talked into any identity still cannot mark a file clean. Scanning is the
// background worker's job (ScanWorker, on ConnectionStrings:Scanner): it lists the pending documents, streams each to clamd, compares the SHA-256
// of what it sent with the checksum stored at upload, and records the verdict. A staff member who asks for a document that is still pending
// gets a plain "not checked yet" (403) and the worker is woken; nothing is ever served until a scan has said clean.
//
// Every verdict, and every failed attempt, is audited by set_document_scan_status (011), as 'system'.
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Scanning;

public sealed record DocumentRow(Guid Id, string StorageKey, string ScanStatus, string Filename, string ContentType, string Checksum = "");

public sealed class DocumentScanService(RequestDb db, SessionContext session, IAttachmentStore store, IScanWake wake)
{
    public Task<DocumentRow?> FindAsync(Guid id, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<DocumentRow>(
            "select id, storage_key, scan_status, filename, content_type, checksum from submission_document where id = @id", new { id }, ct);

    public string PathFor(DocumentRow doc) => store.PathFor(session.TenantId, doc.StorageKey);

    /// <summary>Asks the scanner process to look (a NOTIFY on the scan channel): a document somebody needs is still pending. It does not wait for the answer.</summary>
    public void RequestScan() => wake.Wake();
}

/// <summary>Passes reads through and takes the SHA-256 of exactly the bytes that were read.</summary>
internal sealed class HashingReadStream(Stream inner) : Stream
{
    private readonly System.Security.Cryptography.IncrementalHash _hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
    private string? _hex;

    public string Hex() => _hex ??= Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        if (n > 0) _hash.AppendData(buffer, offset, n);
        return n;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct);
        if (n > 0) _hash.AppendData(buffer.Span[..n]);
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
}
