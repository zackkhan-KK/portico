// W2.6: the bytes seam. Main's staff download route answers 503 downloads_unavailable unless an IStaffDocumentSource is registered, and no branch implemented one, so after integration
// every clean file would have been a 503. This is the production source, over IAttachmentStore, with the pre-serve SHA-256 check moved INTO it (a file changed after its scan is
// never served: the answer is a refusal, not its bytes). The rules, one test each:
//   * a clean file's exact bytes come back;
//   * a file altered after its scan (different bytes, same size or not) is refused, and so is one with no stored checksum or one over the size cap;
//   * the key is untrusted: "../", a rooted or backslashed or control-character key, "." and empty segments, too long: refused without touching the database or the disk;
//   * it is resolved only inside the TENANT'S OWN area: another tenant's key is not found, even when the lookup would (wrongly) hand back the other tenant's row;
//   * only a 'clean' file is ever opened; a missing file is a missing file;
//   * the application registers THIS source, and no fake is registered anywhere.
// The unit tests use a real LocalDiskAttachmentStore and a recording lookup; the route's own behaviour with the source in it is in DocumentScanTests (200, 403, audit).
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Staff;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class StaffDocumentSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"portico-w26-{Guid.NewGuid():N}");
    private readonly LocalDiskAttachmentStore _store;
    private readonly Records _records = new();
    private readonly AttachmentDocumentSource _source;

    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    /// <summary>The lookup: counts its calls, and can be made to hand back a row for ANY tenant (as a broken row-level policy would).</summary>
    private sealed class Records : IStoredDocuments
    {
        public readonly List<StoredDocument> Rows = [];
        public bool AnyTenant;
        public int Calls;
        public Task<StoredDocument?> FindAsync(Guid tenantId, string storageKey, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Rows.FirstOrDefault(r => r.StorageKey == storageKey && (AnyTenant || r.TenantId == tenantId)));
        }
    }

    public StaffDocumentSourceTests()
    {
        Directory.CreateDirectory(_root);
        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _store = new LocalDiskAttachmentStore(_root, Path.Combine(Path.GetTempPath(), "portico-w26-content"));
        _source = new AttachmentDocumentSource(_store, _records, NullLogger<AttachmentDocumentSource>.Instance);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string NewKey() => $"{Guid.NewGuid()}/{Guid.NewGuid()}";

    /// <summary>A stored file and the row that names it. <paramref name="checksum"/> defaults to the SHA-256 of the bytes.</summary>
    private string Put(Guid tenant, byte[] bytes, string status = "clean", string? checksum = null)
    {
        var key = NewKey();
        var path = _store.PathFor(tenant, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        _records.Rows.Add(new StoredDocument(tenant, key, status, checksum ?? Sha(bytes)));
        return key;
    }

    private static async Task<byte[]> ReadAsync(Stream? s)
    {
        Assert.NotNull(s);
        await using var stream = s;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    [Fact]
    public async Task A_clean_file_comes_back_byte_for_byte()
    {
        var bytes = "%PDF-1.4 the registration letter"u8.ToArray();
        var key = Put(TenantA, bytes);

        var stream = await _source.OpenReadAsync(TenantA, key, default);

        Assert.Equal(bytes, await ReadAsync(stream));
    }

    [Fact]
    public async Task The_verified_read_says_opened_for_a_clean_file_and_carries_the_same_bytes()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        var key = Put(TenantA, bytes);

        var read = await _source.OpenVerifiedAsync(TenantA, key, default);

        Assert.Equal(DocumentReadStatus.Opened, read.Status);
        Assert.Equal(bytes, await ReadAsync(read.Stream));
    }

    [Theory]
    [InlineData("same size", 5)]
    [InlineData("longer", 9)]
    [InlineData("shorter", 2)]
    public async Task A_file_altered_after_its_scan_is_refused_and_none_of_its_bytes_are_returned(string what, int newLength)
    {
        var original = new byte[] { 10, 20, 30, 40, 50 };
        var key = Put(TenantA, original);
        var altered = Enumerable.Range(0, newLength).Select(i => (byte)(200 + i)).ToArray();
        File.WriteAllBytes(_store.PathFor(TenantA, key), altered);                 // changed on disk after the scan cleared it

        var read = await _source.OpenVerifiedAsync(TenantA, key, default);

        Assert.Equal(DocumentReadStatus.Changed, read.Status);
        Assert.Null(read.Stream);
        Assert.Null(await _source.OpenReadAsync(TenantA, key, default));            // the seam's own answer for it: nothing, never the bytes
        _ = what;
    }

    [Fact]
    public async Task A_clean_file_with_no_stored_checksum_cannot_be_shown_to_be_the_uploaded_one_and_is_refused()
    {
        var key = Put(TenantA, [1, 2, 3], checksum: "");

        var read = await _source.OpenVerifiedAsync(TenantA, key, default);

        Assert.Equal(DocumentReadStatus.Changed, read.Status);
        Assert.Null(read.Stream);
    }

    [Fact]
    public async Task A_file_over_the_size_cap_is_refused_and_not_read_into_memory_past_it()
    {
        var bytes = new byte[AttachmentRules.HardMaxBytes + 1];
        var key = Put(TenantA, bytes);

        var read = await _source.OpenVerifiedAsync(TenantA, key, default);

        Assert.Equal(DocumentReadStatus.Changed, read.Status);
        Assert.Null(read.Stream);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("../../etc/passwd")]
    [InlineData("a/../b")]
    [InlineData("./a/b")]
    [InlineData("a//b")]
    [InlineData("/etc/passwd")]
    [InlineData("a\\b")]
    [InlineData("a/b\0")]
    [InlineData("a/b\n")]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/../../bbbbbbbb-0000-0000-0000-000000000002/x")]
    public async Task A_key_that_tries_to_leave_the_tenants_area_is_refused_without_asking_the_database_or_the_disk(string key)
    {
        Put(TenantA, [1]);                                                          // something exists, so a wrong answer would show

        var read = await _source.OpenVerifiedAsync(TenantA, key, default);

        Assert.Equal(DocumentReadStatus.Missing, read.Status);
        Assert.Null(read.Stream);
        Assert.Null(await _source.OpenReadAsync(TenantA, key, default));
        Assert.Equal(0, _records.Calls);
    }

    [Fact]
    public async Task A_key_longer_than_any_the_system_issues_is_refused()
    {
        var key = string.Join('/', Enumerable.Repeat("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", 20));

        Assert.Null(await _source.OpenReadAsync(TenantA, key, default));
        Assert.Equal(0, _records.Calls);
    }

    [Fact]
    public async Task Another_tenants_key_is_not_found()
    {
        var key = Put(TenantA, [1, 2, 3]);

        Assert.Null(await _source.OpenReadAsync(TenantB, key, default));
        Assert.NotNull(await _source.OpenReadAsync(TenantA, key, default));         // and the owner still gets it
    }

    [Fact]
    public async Task Another_tenants_key_is_not_found_even_when_the_lookup_hands_back_the_other_tenants_row()
    {
        var key = Put(TenantA, [1, 2, 3]);
        _records.AnyTenant = true;                                                  // a row-level policy that failed open: the row of tenant A comes back for tenant B

        var read = await _source.OpenVerifiedAsync(TenantB, key, default);

        Assert.Null(read.Stream);                                                   // the path is built from the tenant ASKED ABOUT, so tenant B's own area holds nothing
        Assert.NotEqual(DocumentReadStatus.Opened, read.Status);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("infected")]
    [InlineData("skipped")]
    public async Task Only_a_clean_file_is_ever_opened(string status)
    {
        var key = Put(TenantA, [1, 2, 3], status: status);

        Assert.Null((await _source.OpenVerifiedAsync(TenantA, key, default)).Stream);
        Assert.Null(await _source.OpenReadAsync(TenantA, key, default));
    }

    [Fact]
    public async Task A_file_the_database_names_but_storage_no_longer_holds_is_missing()
    {
        var key = Put(TenantA, [1, 2, 3]);
        File.Delete(_store.PathFor(TenantA, key));

        var read = await _source.OpenVerifiedAsync(TenantA, key, default);

        Assert.Equal(DocumentReadStatus.Missing, read.Status);
        Assert.Null(await _source.OpenReadAsync(TenantA, key, default));
    }

    [Fact]
    public async Task A_well_formed_key_the_database_never_issued_is_missing_even_when_a_file_is_there()
    {
        var key = NewKey();
        var path = _store.PathFor(TenantA, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [9, 9, 9]);                                       // a file with no row: nobody scanned it

        Assert.Null(await _source.OpenReadAsync(TenantA, key, default));
    }
}

[Collection(PorticoCollection.Name)]
public sealed class StaffDocumentSourceRegistrationTests(PorticoFixture fx)
{
    [Fact]
    public async Task The_application_registers_the_production_source_and_nothing_fake_is_registered()
    {
        await using var scope = fx.Factory.Services.CreateAsyncScope();                 // RequestDb is async-disposable

        var source = scope.ServiceProvider.GetService<IStaffDocumentSource>();

        Assert.IsType<AttachmentDocumentSource>(source);
        Assert.Single(scope.ServiceProvider.GetServices<IStoredDocuments>());
    }
}
