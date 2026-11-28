// W2.2 round 2, blocker 1: the entry count in the end-of-central-directory record is the ATTACKER'S claim. The pre-check must walk the
// central directory headers itself, in a bounded loop, and require that what it walked is what was declared, so a record that says "1 entry"
// over a hundred thousand headers cannot get a ZipArchive opened on it. And it takes the end record NEAREST the end of the file, the one the
// framework's reader also takes, and never skips a candidate to find a friendlier one.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Portico.Api.Features.Public.Attachments;

namespace Portico.Api.Tests;

public sealed class ZipCentralDirectoryWalkTests
{
    /// <summary>One central directory file header with an n-byte name and nothing else (46 + n bytes).</summary>
    private static byte[] Header(string name = "")
    {
        var h = new byte[46 + name.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x02014B50);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(28), (ushort)name.Length);
        Encoding.ASCII.GetBytes(name).CopyTo(h, 46);
        return h;
    }

    private static byte[] Eocd(int declaredTotal, long directorySize, long directoryOffset, byte[]? comment = null)
    {
        comment ??= [];
        var e = new byte[22 + comment.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(e, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(8), (ushort)declaredTotal);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(10), (ushort)declaredTotal);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(12), (uint)directorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(16), (uint)directoryOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(20), (ushort)comment.Length);
        comment.CopyTo(e, 22);
        return e;
    }

    /// <summary>Headers, then an end record whose size and offset are right and whose COUNT is whatever the caller claims.</summary>
    private static byte[] Zip(int headers, int declaredTotal, string name = "")
    {
        var directory = Enumerable.Range(0, headers).SelectMany(_ => Header(name)).ToArray();
        return [.. directory, .. Eocd(declaredTotal, directory.Length, 0)];
    }

    private static bool Read(byte[] bytes, out int count) => ZipCentralDirectory.TryReadEntryCount(new MemoryStream(bytes), out count);

    /// <summary>A real zip written by the framework: every entry has its local header, which is what an honest zip is (W2.9.1 follows each entry to it).</summary>
    private static byte[] RealZip(params string[] names)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names) { using var w = zip.CreateEntry(name, CompressionLevel.NoCompression).Open(); w.Write("x"u8); }
        return ms.ToArray();
    }

    [Fact]
    public void An_honest_directory_is_accepted_and_the_count_is_the_one_that_was_walked()
    {
        Assert.True(Read(RealZip("a.txt", "b.txt", "c.txt"), out var count));
        Assert.Equal(3, count);
    }

    [Fact]
    public void A_directory_whose_entries_have_no_local_headers_is_not_vouched_for_even_when_its_count_is_right()
    {
        Assert.False(Read(Zip(3, 3, "a.txt"), out _));       // W2.9.1: a directory with nothing behind it is not a zip any reader can open, and not one this walk accepts
    }

    [Fact]
    public void An_end_record_claiming_one_entry_over_a_hundred_thousand_headers_is_refused_without_a_walk_to_the_end()
    {
        var bytes = Zip(100_000, 1);

        Assert.False(Read(bytes, out _));      // the directory alone is 4.6 MB: past what 2000 entries can occupy
    }

    [Fact]
    public void An_end_record_claiming_one_entry_over_a_small_but_longer_directory_is_refused_because_walked_differs_from_declared()
    {
        var bytes = Zip(2500, 1);              // 115 KB: under any size cap, so only the walk can catch it

        Assert.False(Read(bytes, out _));
    }

    [Fact]
    public void A_declared_count_larger_than_the_directory_really_holds_is_refused_too()
    {
        Assert.False(Read(Zip(2, 9), out _));
    }

    [Fact]
    public void More_than_2000_real_headers_is_reported_as_too_many_not_walked_to_the_end()
    {
        Assert.True(Read(Zip(2500, 2500), out var count));
        Assert.True(count > 2000, $"count {count}");
        Assert.True(count <= 2001, "the walk stops one past the limit");
    }

    [Fact]
    public void A_header_with_a_wrong_signature_in_the_middle_makes_it_unsound()
    {
        var directory = Header().Concat(Header()).Concat(new byte[46]).ToArray();           // the third has no signature
        var bytes = directory.Concat(Eocd(3, directory.Length, 0)).ToArray();

        Assert.False(Read(bytes, out _));
    }

    [Fact]
    public void A_name_length_that_runs_past_the_directory_is_unsound_never_an_exception()
    {
        var h = Header();
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(28), 60000);
        var bytes = h.Concat(Eocd(1, h.Length, 0)).ToArray();

        Assert.False(Read(bytes, out _));
    }

    [Fact]
    public void A_decoy_end_record_inside_the_comment_is_the_nearest_to_the_end_and_when_unsound_it_fails_the_file_it_is_never_skipped()
    {
        // The REAL end record is honest (3 entries). Its comment ends with the bytes of a decoy end record that is not sound (it
        // claims a comment of 4000 bytes that is not there). An implementation that skips unsound candidates would walk back to the
        // real record and accept; the rule is to take the one nearest the end and fail if it does not hold.
        var directory = Enumerable.Range(0, 3).SelectMany(_ => Header("a")).ToArray();
        var decoy = Eocd(1, 46, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(decoy.AsSpan(20), 4000);
        var bytes = directory.Concat(Eocd(3, directory.Length, 0, decoy)).ToArray();

        Assert.False(Read(bytes, out _));
    }

    [Fact]
    public void A_decoy_end_record_that_claims_less_is_refused_because_the_directory_must_end_exactly_where_it_begins()
    {
        // A record at the very end of the file IS the nearest, and it is checked against ITS size and offset. This one points at the first header only, so the
        // directory it names ends at byte 47, not where the record begins: there is a hole of unexamined bytes, so it is refused (offset + size == record).
        var directory = Enumerable.Range(0, 3).SelectMany(_ => Header("a")).ToArray();
        var decoy = Eocd(1, 47, 0);                                       // one header ("a" = 47 bytes) at offset 0
        var bytes = directory.Concat(Eocd(3, directory.Length, 0, decoy)).ToArray();

        Assert.False(Read(bytes, out _));
    }

    [Fact]
    public void A_zip64_marker_is_refused_this_application_never_accepts_it()
    {
        Assert.False(Read(Zip(1, 65535), out _));
    }
}
