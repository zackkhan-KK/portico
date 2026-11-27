// W2.2 round 4, security. Each test here was written red against the code as it stood at round 3, and each names the finding it closes.
using System.Buffers.Binary;
using System.IO.Compression;
using Portico.Api.Features.Public.Attachments;

namespace Portico.Api.Tests;

public sealed class Round4SecurityTests
{
    // ---- security 1: the zip64 bypass of the central-directory walk ----------------------------------------------------------------

    private static byte[] Header(byte[]? comment = null)
    {
        comment ??= [];
        var h = new byte[46 + comment.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x02014B50);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)comment.Length);
        comment.CopyTo(h, 46);
        return h;
    }

    /// <summary>
    /// The reviewer's construction. A big central directory (<paramref name="bigEntries"/> headers, about 7 MB at 150 000) sits at the start, followed by a
    /// zip64 end record that describes it. The file then ends with a small, honest-looking, ONE-entry directory whose last header's COMMENT is a
    /// zip64 LOCATOR pointing at that zip64 record, and an ordinary end record whose disk fields are 0xFFFF (which makes ZipArchive read the zip64
    /// record) and whose count, size and offset are all right for the small directory. A walk that trusts the ordinary record sees one entry.
    /// </summary>
    internal static byte[] Zip64Attack(int bigEntries = 150_000, ushort diskFields = 0xFFFF, bool locator = true)
    {
        using var ms = new MemoryStream();
        var local = new byte[30];                                       // a docx starts with a local file header, so the content sniffer reads it as a zip
        BinaryPrimitives.WriteUInt32LittleEndian(local, 0x04034B50);
        ms.Write(local);
        var bigAt = ms.Length;
        for (var i = 0; i < bigEntries; i++) ms.Write(Header());
        var bigSize = ms.Length - bigAt;
        var z64At = ms.Length;

        var z64 = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(z64, 0x06064B50);
        BinaryPrimitives.WriteUInt64LittleEndian(z64.AsSpan(4), 44);
        BinaryPrimitives.WriteUInt16LittleEndian(z64.AsSpan(12), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(z64.AsSpan(14), 45);
        BinaryPrimitives.WriteUInt64LittleEndian(z64.AsSpan(24), (ulong)bigEntries);
        BinaryPrimitives.WriteUInt64LittleEndian(z64.AsSpan(32), (ulong)bigEntries);
        BinaryPrimitives.WriteUInt64LittleEndian(z64.AsSpan(40), (ulong)bigSize);
        BinaryPrimitives.WriteUInt64LittleEndian(z64.AsSpan(48), (ulong)bigAt);
        ms.Write(z64);

        var loc = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(loc, locator ? 0x07064B50u : 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(loc.AsSpan(8), (ulong)z64At);
        BinaryPrimitives.WriteUInt32LittleEndian(loc.AsSpan(16), 1);

        var smallAt = ms.Length;
        var small = Header(loc);                                       // the locator is the LAST 20 bytes of the small directory
        ms.Write(small);

        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(4), diskFields);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(6), diskFields);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)small.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), (uint)smallAt);
        ms.Write(eocd);
        return ms.ToArray();
    }

    [Fact]
    public void The_attack_file_is_real_the_framework_opens_it_as_150000_entries()
    {
        // The premise. Without this the refusal below could be for the wrong reason.
        var bytes = Zip64Attack();

        Assert.InRange(bytes.Length, 6_000_000, 8_000_000);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.Equal(150_000, archive.Entries.Count);
    }

    [Fact]
    public void The_reviewers_zip64_file_is_refused_before_a_ZipArchive_is_built()
    {
        var bytes = Zip64Attack();

        Assert.False(ZipCentralDirectory.TryReadEntryCount(new MemoryStream(bytes), out _));
    }

    [Theory]
    [InlineData(0xFFFF, true)]       // disk fields all ones: the framework would read a zip64 record
    [InlineData(0, true)]            // the locator alone, disk fields zero: still refused (rule: no zip64 locator before the end record)
    [InlineData(1, false)]           // a nonzero disk number: this is not a single-file archive
    public void A_disk_number_other_than_zero_or_a_zip64_locator_makes_the_file_not_one_this_application_vouches_for(int disk, bool locator)
    {
        var bytes = Zip64Attack(bigEntries: 5, diskFields: (ushort)disk, locator: locator);

        Assert.False(ZipCentralDirectory.TryReadEntryCount(new MemoryStream(bytes), out _));
    }

    [Fact]
    public void An_ordinary_single_disk_zip_with_no_locator_is_still_accepted()
    {
        using var ms = new MemoryStream();
        ms.Write(Header());
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), 46);
        ms.Write(eocd);

        Assert.True(ZipCentralDirectory.TryReadEntryCount(new MemoryStream(ms.ToArray()), out var count));
        Assert.Equal(1, count);
    }

    [Fact]
    public void An_end_record_whose_entries_on_this_disk_differs_from_the_total_is_refused()
    {
        using var ms = new MemoryStream();
        ms.Write(Header());
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), 7);       // on this disk
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), 1);      // in total
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), 46);
        ms.Write(eocd);

        Assert.False(ZipCentralDirectory.TryReadEntryCount(new MemoryStream(ms.ToArray()), out _));
    }

    [Fact]
    public void The_content_sniffer_refuses_the_zip64_docx_before_opening_it()
    {
        // As a visitor's upload would arrive: the bytes of a zip, offered as a Word document. The sniffer must not build a ZipArchive on it.
        var stream = new MemoryStream(Zip64Attack());
        var before = GC.GetAllocatedBytesForCurrentThread();

        var type = FileSniffer.Sniff(stream);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(type);
        // Building the ZipArchive on this file allocates about 76 MB (150 000 entries); a refusal from the tail alone allocates a few KB.
        Assert.True(allocated < 10_000_000, $"the sniffer allocated {allocated:N0} bytes: it built the archive");
    }

    // ---- security 10: the severity is read from the INVARIANT field, never the localized one ----------------------------------------------------------------

    [Theory]
    [InlineData("ERREUR", "ERROR", "23505", true)]        // a French server's ERROR: the localized text differs, the invariant one does not
    [InlineData("FEHLER", "ERROR", "40001", true)]
    [InlineData("ERROR", "FATAL", "XX000", false)]        // a localized word that LOOKS like ERROR on a FATAL answer is not a definite rollback
    [InlineData("FATAL", "FATAL", "57P01", false)]
    [InlineData("ERROR", "ERROR", "08006", false)]        // a connection failure, whatever the severity
    public void IsDefiniteRollback_reads_the_invariant_severity(string localized, string invariant, string sqlState, bool expected)
    {
        var e = new Npgsql.PostgresException("boom", localized, invariant, sqlState);

        Assert.Equal(expected, AttachmentService.IsDefiniteRollback(e));
    }
}
