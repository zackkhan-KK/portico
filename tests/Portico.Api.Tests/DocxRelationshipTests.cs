// W2.2 round 2, security 7: a .docx is refused when any of its relationship parts reaches OUTSIDE the file, however the XML is spelled. The
// check parses each .rels part with an XmlReader (DTDs prohibited, size bounded) instead of searching the text, so spacing, quoting, case,
// character references and the text encoding cannot hide a TargetMode="External". Embedded objects and ActiveX are refused by name.
using System.IO.Compression;
using System.Text;
using Portico.Api.Features.Public.Attachments;

namespace Portico.Api.Tests;

public sealed class DocxRelationshipTests
{
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] Build(IEnumerable<(string Name, byte[] Bytes)> extra)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, byte[] bytes) { using var s = zip.CreateEntry(name).Open(); s.Write(bytes); }
            Add("[Content_Types].xml", Utf8(DocxFixtures.ContentTypesXml));
            Add("word/document.xml", Utf8("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>"));
            foreach (var (name, bytes) in extra) Add(name, bytes);
        }
        return ms.ToArray();
    }

    private static string Rels(string relationshipAttributes) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
        $"<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate\" {relationshipAttributes}/></Relationships>";

    private static string? Sniff(byte[] bytes) => FileSniffer.Sniff(new MemoryStream(bytes));

    [Fact]
    public void A_docx_whose_relationships_stay_inside_the_file_is_accepted()
    {
        // (An attachedTemplate-typed relationship is refused whatever it points at since round 4: this one is a plain styles relationship.)
        var rels = "<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                   "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>";
        var bytes = Build([("word/_rels/document.xml.rels", Utf8(rels))]);

        Assert.Equal(Docx, Sniff(bytes));
    }

    [Theory]
    [InlineData("Target=\"https://evil.example/t.dotm\" TargetMode=\"External\"")]
    [InlineData("Target=\"https://evil.example/t.dotm\" TargetMode = \"External\"")]       // spaces around the equals sign
    [InlineData("Target=\"https://evil.example/t.dotm\" TargetMode='External'")]
    [InlineData("Target=\"https://evil.example/t.dotm\" TargetMode=\"external\"")]         // any case
    [InlineData("Target=\"https://evil.example/t.dotm\" TargetMode=\"EXTERNAL\"")]
    [InlineData("Target=\"https://evil.example/t.dotm\" TargetMode=\"Ext&#x65;rnal\"")]    // a character reference the text search never sees
    [InlineData("Target=\"https://evil.example/t.dotm\"\n   TargetMode\n=\n\"External\"")] // line breaks
    public void An_external_target_is_refused_however_the_attribute_is_spelled(string attributes)
    {
        var bytes = Build([("word/_rels/document.xml.rels", Utf8(Rels(attributes)))]);

        Assert.Null(Sniff(bytes));
    }

    [Fact]
    public void An_external_target_in_a_UTF16_relationships_part_is_refused()
    {
        var xml = Rels("Target=\"https://evil.example/t.dotm\" TargetMode=\"External\"").Replace("encoding=\"UTF-8\"", "encoding=\"UTF-16\"");
        var bytes = Build([("word/_rels/document.xml.rels", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(xml)])]);

        Assert.Null(Sniff(bytes));
    }

    [Fact]
    public void A_relationships_part_with_a_DTD_is_refused()
    {
        var xml = "<?xml version=\"1.0\"?><!DOCTYPE r [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]>" +
                  "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r\" Target=\"&b;\"/></Relationships>";

        Assert.Null(Sniff(Build([("word/_rels/document.xml.rels", Utf8(xml))])));
    }

    [Fact]
    public void A_relationships_part_that_is_not_well_formed_is_not_a_docx()
    {
        Assert.Null(Sniff(Build([("word/_rels/document.xml.rels", Utf8("<Relationships><Relationship"))])));
    }

    [Fact]
    public void A_relationships_part_larger_than_the_bound_is_refused_without_being_read_to_the_end()
    {
        var padding = new string(' ', 300 * 1024);
        var bytes = Build([("word/_rels/document.xml.rels", Utf8(Rels("Target=\"styles.xml\"") + padding))]);

        Assert.Null(Sniff(bytes));
    }

    [Theory]
    [InlineData("word/embeddings/oleObject1.bin")]
    [InlineData("word/embeddings/Microsoft_Excel_Worksheet.xlsx")]
    [InlineData("word/activeX/activeX1.xml")]
    [InlineData("word/activeX/activeX1.bin")]
    [InlineData("activeX/activeX1.bin")]
    [InlineData("Word/Embeddings/oleObject1.bin")]                    // names are compared without regard to case
    public void An_embedded_object_or_an_ActiveX_control_is_refused_by_name(string entry)
    {
        var bytes = Build([(entry, Utf8("x"))]);

        Assert.Null(Sniff(bytes));
    }

    [Fact]
    public void A_name_that_merely_contains_the_word_embeddings_elsewhere_is_not_refused()
    {
        var bytes = Build([("word/media/embeddings-diagram.png", Utf8("x"))]);

        Assert.Equal(Docx, Sniff(bytes));
    }
}
