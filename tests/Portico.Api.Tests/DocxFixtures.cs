namespace Portico.Api.Tests;

/// <summary>What a real .docx declares in its [Content_Types].xml: word/document.xml is the main part of a plain (not macro-enabled, not template) document.</summary>
public static class DocxFixtures
{
    public const string MainContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

    public const string ContentTypesXml =
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        "<Override PartName=\"/word/document.xml\" ContentType=\"" + MainContentType + "\"/></Types>";
}
