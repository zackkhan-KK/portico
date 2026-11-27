// W2.5, "F1 says only true" (W8's UX audit): what a visitor reads on the seeded forms and on the page that follows a submission must be something the system does.
//   * The seeded help text and form descriptions promise nothing unbuilt: no confirmation is sent, no one is invited to manage a registration, no registration letter is issued.
//   * The page after a submission says plainly what happens next and whom to contact, from the TENANT's own settings (branding.support_email / support_phone, the same source as the
//     footer), never from the code: another town's page names that town and its contact, and a tenant with no contact details gets no invented one.
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed partial class FormsSayOnlyTrueTests(PorticoFixture fx)
{
    // What the seeded text used to promise and nothing builds: an email confirmation, an invitation to manage a registration, a letter.
    [GeneratedRegex(@"confirmation|invite you|manage your registration|registration letter|letter issued", RegexOptions.IgnoreCase)]
    private static partial Regex Unbuilt();

    private static IEnumerable<(string Where, string Text)> Promises(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in element.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String && p.Name is "help" or "description" or "label" or "title" && p.Value.GetString() is { } text)
                        yield return ($"{path}/{p.Name}", text);
                    foreach (var inner in Promises(p.Value, $"{path}/{p.Name}")) yield return inner;
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray()) foreach (var inner in Promises(item, $"{path}[{i++}]")) yield return inner;
                break;
        }
    }

    [Fact]
    public void The_seeded_forms_promise_nothing_that_is_not_built()
    {
        var sql = File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "db", "seed", "001_lakeforest.sql"));
        var blocks = Regex.Matches(sql, @"\$json\$(.*?)\$json\$", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, blocks.Count);                                           // the commercial registration form and the home occupancy form

        var offenders = new List<string>();
        foreach (var block in blocks)
        {
            using var doc = JsonDocument.Parse(block);
            foreach (var (where, text) in Promises(doc.RootElement, "")) if (Unbuilt().IsMatch(text)) offenders.Add($"{where}: {text}");
            foreach (var status in doc.RootElement.GetProperty("statuses").EnumerateArray())
                if (Unbuilt().IsMatch(status.GetProperty("label").GetString()!)) offenders.Add($"status {status.GetProperty("key").GetString()}: {status.GetProperty("label").GetString()}");
        }

        Assert.True(offenders.Count == 0, "Seeded text promises something that is not built:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void The_page_that_follows_a_submission_names_no_town_in_code()
    {
        var page = File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "src", "Portico.Api", "Pages", "Register", "Form.cshtml"));

        Assert.DoesNotContain("Lake Forest", page);
        Assert.DoesNotContain("@lakeforestca", page);
    }

    private const string Schema = """{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"}]}]}""";

    private async Task<(string Slug, string Name)> NewTownAsync(string name, string brandingJson)
    {
        var slug = $"w25-{Guid.NewGuid():N}"[..16];
        await using var db = await fx.OpenPrivilegedAsync();
        var tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name, branding) values (@slug, @name, @branding::jsonb) returning id", new { slug, name, branding = brandingJson });
        await db.ExecuteAsync("insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'reg', 1, 'Register', true, @schema::jsonb)", new { tenant, schema = Schema });
        return (slug, name);
    }

    private async Task<string> ReceivedPageAsync(string slug)
    {
        var client = fx.ClientFor(slug);
        client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "198.51.100.77");
        var page = await RenderedForm.GetAsync(client, "/register/reg");
        var response = await page.PostAsync(client, "/register/reg", new Dictionary<string, string> { ["legal_name"] = $"Truth Cafe {Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Submission received", html);
        return html;
    }

    private static string Paragraph(string html, string cssClass)
    {
        var m = Regex.Match(html, $"<p class=\"{cssClass}\">(.*?)</p>", RegexOptions.Singleline);
        Assert.True(m.Success, $"no <p class=\"{cssClass}\"> on the page that follows a submission:\n{html}");
        return WebUtility.HtmlDecode(m.Groups[1].Value);
    }

    [Fact]
    public async Task The_received_page_says_what_happens_next_and_whom_to_contact_from_the_tenants_own_settings()
    {
        var (slug, name) = await NewTownAsync("Borough of Elsewhere", """{"support_email":"help@elsewhere.example","support_phone":"(555) 010-2030"}""");

        var html = await ReceivedPageAsync(slug);

        var next = Paragraph(html, "next-steps");
        Assert.Contains(name, next);                                                      // the tenant's name, from the database
        Assert.Contains("review", next, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lake Forest", html);                                       // nothing of another town
        var contact = Paragraph(html, "contact");
        Assert.Contains("help@elsewhere.example", contact);
        Assert.Contains("(555) 010-2030", contact);
        Assert.Contains("href=\"mailto:help@elsewhere.example\"", html);
        Assert.Contains("href=\"tel:5550102030\"", html);
        Assert.Matches("<strong class=\"reference\">[0-9]{4}-[0-9]{6}</strong>", html);   // and the reference is still there, prominent, in its own element

        // main's flows (F1, F2) and the attachment spec find the reference with getByText(/reference/i), which is a STRICT locator: the word may appear in exactly one place on the page
        var text = Regex.Replace(Regex.Replace(html, "<title>.*?</title>", "", RegexOptions.Singleline), "<[^>]+>", " ");
        Assert.Equal(1, Regex.Matches(text, "reference", RegexOptions.IgnoreCase).Count);
    }

    [Fact]
    public async Task A_tenant_with_only_an_email_gets_only_the_email_and_one_with_no_contact_details_gets_no_invented_one()
    {
        var (emailOnly, _) = await NewTownAsync("Village of Mail", """{"support_email":"office@mail.example"}""");
        var (nothing, nothingName) = await NewTownAsync("Township of Silence", "{}");

        var withEmail = await ReceivedPageAsync(emailOnly);
        var without = await ReceivedPageAsync(nothing);

        var contact = Paragraph(withEmail, "contact");
        Assert.Contains("office@mail.example", contact);
        Assert.DoesNotContain("call", contact, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tel:", withEmail);

        Assert.Contains(nothingName, Paragraph(without, "next-steps"));                  // what happens next is still said ...
        Assert.DoesNotContain("<p class=\"contact\">", without);                         // ... and no contact line is made up
        Assert.DoesNotContain("mailto:", without);
        Assert.DoesNotContain("tel:", without);
    }

    [Fact]
    public async Task The_received_page_does_not_promise_a_confirmation_that_is_not_sent()
    {
        var (slug, _) = await NewTownAsync("City of Plain Speech", """{"support_email":"hello@plain.example"}""");

        var html = await ReceivedPageAsync(slug);
        var text = WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "));

        Assert.DoesNotMatch(@"we (will|'ll) (email|send)|you will receive|check your (email|inbox)|confirmation (email|has been sent)", text.ToLowerInvariant());
        Assert.Contains("keep", text, StringComparison.OrdinalIgnoreCase);               // keep the reference: it is the record
    }
}
