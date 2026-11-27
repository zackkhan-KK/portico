// W2.2 round 4, security 5 and 6: what a .docx may say in its relationship parts and its content types.
//   * attributes are read in the EMPTY namespace only, and a second spelling of the same one (x:Target next to Target) refuses the part;
//   * a hyperlink to a web page is allowed ONLY in the document, header, footer and footnote relationship parts (where a reader clicks it); anywhere else
//     (styles, settings, the package's own rels) any external relationship is refused;
//   * a part that makes Word load or run something is refused by the relationship's TYPE (oleObject, package, control, vbaProject, attachedTemplate, frame),
//     whatever the part is called and wherever it points;
//   * the package must declare word/document.xml as the document's MAIN part (application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml),
//     which a macro-enabled or template package does not.
using System.IO.Compression;
using System.Text;
using Portico.Api.Features.Public.Attachments;

namespace Portico.Api.Tests;

public sealed class Round4DocxTests
{
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string MainType = DocxFixtures.MainContentType;
    private const string RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string TypeBase = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static string ContentTypes(string? mainType = MainType) =>
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        (mainType is null ? "" : $"<Override PartName=\"/word/document.xml\" ContentType=\"{mainType}\"/>") + "</Types>";

    private static byte[] Build(string? contentTypes, params (string Name, string Xml)[] parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text) { using var s = zip.CreateEntry(name).Open(); s.Write(Utf8(text)); }
            Add("[Content_Types].xml", contentTypes ?? ContentTypes());
            Add("word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>");
            foreach (var (name, xml) in parts) Add(name, xml);
        }
        return ms.ToArray();
    }

    private static string Rels(string relationship) => $"<?xml version=\"1.0\"?><Relationships xmlns=\"{RelNs}\">{relationship}</Relationships>";
    private static string Rel(string type, string target, bool external = false, string extra = "") =>
        $"<Relationship Id=\"rId1\" Type=\"{type}\" Target=\"{target}\"{(external ? " TargetMode=\"External\"" : "")} {extra}/>";

    private static string? Sniff(byte[] bytes) => FileSniffer.Sniff(new MemoryStream(bytes));

    // ---- attributes: the empty namespace only, no second spelling ----------------------------------------------------------------

    [Fact]
    public void A_namespaced_attribute_cannot_stand_in_for_or_shadow_the_real_one()
    {
        // TargetMode in another namespace is not the relationship's TargetMode. The part is not one we vouch for.
        var xml = $"<?xml version=\"1.0\"?><Relationships xmlns=\"{RelNs}\" xmlns:x=\"urn:other\">" +
                  $"<Relationship Id=\"r\" Type=\"{TypeBase}hyperlink\" Target=\"https://example.test/\" x:TargetMode=\"External\"/></Relationships>";

        Assert.Null(Sniff(Build(null, ("word/_rels/document.xml.rels", xml))));
    }

    [Fact]
    public void Two_spellings_of_one_attribute_in_different_namespaces_refuse_the_part()
    {
        var xml = $"<?xml version=\"1.0\"?><Relationships xmlns=\"{RelNs}\" xmlns:x=\"urn:other\">" +
                  $"<Relationship Id=\"r\" Type=\"{TypeBase}image\" Target=\"media/a.png\" x:Target=\"https://evil.example/a\"/></Relationships>";

        Assert.Null(Sniff(Build(null, ("word/_rels/document.xml.rels", xml))));
    }

    // ---- the hyperlink exception is for the four parts a reader clicks in ----------------------------------------------------------------

    [Theory]
    [InlineData("word/_rels/document.xml.rels")]
    [InlineData("word/_rels/header1.xml.rels")]
    [InlineData("word/_rels/footer2.xml.rels")]
    [InlineData("word/_rels/footnotes.xml.rels")]
    public void A_web_hyperlink_is_accepted_in_the_document_header_footer_and_footnote_relationships(string part)
    {
        Assert.Equal(Docx, Sniff(Build(null, (part, Rels(Rel(TypeBase + "hyperlink", "https://example.test/page", external: true))))));
    }

    [Theory]
    [InlineData("word/_rels/styles.xml.rels")]
    [InlineData("word/_rels/settings.xml.rels")]
    [InlineData("word/_rels/numbering.xml.rels")]
    [InlineData("_rels/.rels")]
    [InlineData("word/_rels/glossary.xml.rels")]
    public void A_web_hyperlink_anywhere_else_is_refused_because_nothing_there_is_clicked(string part)
    {
        Assert.Null(Sniff(Build(null, (part, Rels(Rel(TypeBase + "hyperlink", "https://example.test/page", external: true))))));
    }

    // ---- by relationship TYPE, not by part name ----------------------------------------------------------------

    [Theory]
    [InlineData("oleObject")]
    [InlineData("package")]
    [InlineData("control")]
    [InlineData("vbaProject")]
    [InlineData("attachedTemplate")]
    [InlineData("frame")]
    public void A_relationship_of_a_dangerous_type_is_refused_wherever_it_points_and_whatever_the_part_is_called(string type)
    {
        // An innocent-looking target, an internal one: only the TYPE says what Word would do with it.
        var bytes = Build(null, ("word/_rels/document.xml.rels", Rels(Rel(TypeBase + type, "media/part1.bin"))));

        Assert.Null(Sniff(bytes));
    }

    [Fact]
    public void The_type_is_read_from_the_end_so_a_look_alike_prefix_does_not_hide_it()
    {
        var bytes = Build(null, ("word/_rels/document.xml.rels", Rels(Rel("http://schemas.microsoft.com/office/2006/relationships/vbaProject", "vbaData.bin"))));

        Assert.Null(Sniff(bytes));
    }

    [Fact]
    public void An_ordinary_image_and_style_relationship_is_accepted()
    {
        var rels = Rels(Rel(TypeBase + "image", "media/a.png") + Rel(TypeBase + "styles", "styles.xml").Replace("rId1", "rId2"));

        Assert.Equal(Docx, Sniff(Build(null, ("word/_rels/document.xml.rels", rels))));
    }

    // ---- the content type of the main part ----------------------------------------------------------------

    [Theory]
    [InlineData("application/vnd.ms-word.document.macroEnabled.main+xml")]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.template.main+xml")]
    [InlineData("text/plain")]
    public void A_package_whose_main_part_is_not_a_plain_document_is_refused(string contentType)
    {
        Assert.Null(Sniff(Build(ContentTypes(contentType))));
    }

    [Fact]
    public void A_package_that_does_not_declare_its_main_part_is_refused()
    {
        Assert.Null(Sniff(Build(ContentTypes(mainType: null))));
    }

    [Fact]
    public void A_package_that_declares_the_main_part_is_accepted()
    {
        Assert.Equal(Docx, Sniff(Build(null)));
    }
}
