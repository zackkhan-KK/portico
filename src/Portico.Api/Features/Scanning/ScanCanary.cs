// The scanner's startup canary (W2.8): a tiny, generated, password-protected PDF whose only purpose is to ask clamd, at start, "do you call an encrypted document FOUND?".
//
// clamd answers a PDF it cannot open "stream: Heuristics.Encrypted.PDF FOUND" only when AlertEncrypted is on (and PDF scanning, ScanPDF, which is on by default). Without the
// option it answers "stream: OK", and the scanner would release a file nobody could read. A deploy that forgets the option, or a clamd upgrade that changes its default, would
// otherwise be silent. So ScannerStartupCheck sends this file before the scanner does anything else and refuses to start unless clamd calls it an encrypted document.
//
// The file is a one-page PDF with an /Encrypt dictionary (the standard security handler, RC4 40-bit) whose /O and /U entries are filler: no password opens it, which is the point
// (clamd tries the empty user password, fails, and so cannot look inside). It is built by hand from fixed text so the bytes never change from run to run. The application's own
// upload sniffer (FileSniffer.IsEncryptedPdf) also calls it encrypted; a test pins that.
using System.Text;

namespace Portico.Api.Features.Scanning;

public static class ScanCanary
{
    /// <summary>W2.9 red stub.</summary>
    public static byte[] EncryptedZip() => [];

    /// <summary>W2.9 red stub: the old, loose test.</summary>
    public static bool AnswersEncryptedPdf(ScanResult r) => r.Verdict == ScanVerdict.Infected && r.Detail.Contains("Encrypted", StringComparison.OrdinalIgnoreCase);

    /// <summary>W2.9 red stub.</summary>
    public static bool AnswersEncryptedZip(ScanResult r) => false;

    /// <summary>The canary: the same bytes on every call.</summary>
    public static byte[] EncryptedPdf()
    {
        var hex32 = (char c) => new string(c, 64);                         // 32 bytes as hex: filler for /O and /U
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] >>",
            $"<< /Filter /Standard /V 1 /R 2 /Length 40 /P -4 /O <{hex32('1')}> /U <{hex32('2')}> >>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);                                       // ASCII only, so a character is a byte
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append(offset.ToString("D10")).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1)
           .Append(" /Root 1 0 R /Encrypt 4 0 R /ID [<00112233445566778899aabbccddeeff><00112233445566778899aabbccddeeff>] >>\nstartxref\n")
           .Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
