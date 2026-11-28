// W2.10 (PILOT-READINESS gap 27; W9's spec docs/design/surface-upload-precheck.md): the server's half of the file-size pre-check.
//   P2  the form carries the post cap (data-max-total, from the guard's own constant) and the headroom the pre-check leaves (data-total-headroom, the same constant the non-multipart cap uses)
//   P4  the file status line is the ONE live region (role="status"); the wrapper around the status and the list is not
//   P5  the 413 page: no false per-file numbers, the browser's Back button first, then the way to a blank form
//   and the server's per-file sentence is the client's, word for word, with the one size rule: a size over its limit is rounded UP, so it never reads equal to the limit.
using System.Text.RegularExpressions;
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Pages.Register;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class UploadPrecheckServerTests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";

    // ---- the one size rule ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(10_485_761L, 10_485_760L, "10.1 MB")]          // one byte over 10 MB is not "10 MB"
    [InlineData(10_527_704L, 10_485_760L, "10.1 MB")]          // 10.04 MB (the spec's example): rounded up
    [InlineData(11_534_336L, 10_485_760L, "11 MB")]            // exactly 11 MB: no ".0"
    [InlineData(11_534_337L, 10_485_760L, "11.1 MB")]
    [InlineData(13_002_343L, 10_485_760L, "12.5 MB")]          // just over 12.4 MB
    [InlineData(58_720_257L, 58_720_256L, "56.1 MB")]          // one byte over the 56 MB cap
    [InlineData(512_001L, 512_000L, "501 KB")]                 // under 1 MB: KB, rounded up (500 KB is the limit)
    [InlineData(1_048_577L, 1_048_576L, "1.1 MB")]
    [InlineData(1_025L, 1_024L, "2 KB")]                       // a kilobyte and a byte against 1 KB: "2 KB", never "1 KB"
    public void A_size_over_its_limit_is_rounded_up_so_it_never_reads_equal_to_the_limit(long bytes, long limit, string expected)
    {
        var said = AttachmentRules.FormatSizeAgainst(bytes, limit);

        Assert.Equal(expected, said);
        Assert.NotEqual(AttachmentRules.FormatSize(limit), said);
    }

    [Theory]
    [InlineData(9_000_000L, 10_485_760L, "8.6 MB")]            // within the limit: the nearest tenth (9 000 000 B is 8.583 MB)
    [InlineData(4_404_019L, 10_485_760L, "4.2 MB")]            // the spec's "3 files chosen, 4.2 MB in all"
    [InlineData(2_048L, 10_485_760L, "2 KB")]
    [InlineData(10_485_760L, 10_485_760L, "10 MB")]            // exactly the limit is within it
    public void A_size_within_its_limit_reads_as_the_nearest_tenth_of_a_megabyte_or_the_nearest_kilobyte(long bytes, long limit, string expected) =>
        Assert.Equal(expected, AttachmentRules.FormatSizeAgainst(bytes, limit));

    // ---- the per-file sentence -----------------------------------------------------------------------------------------------------------

    private static FormField FileField(long maxBytes) =>
        FormSchema.Parse($$"""{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":5,"max_bytes":{{maxBytes}}}]}]}""").Find("proof")!;

    [Fact]
    public void The_servers_sentence_for_a_file_that_is_too_large_is_the_one_the_pre_check_shows_name_size_limit_and_what_to_do()
    {
        var bytes = AttachmentUnitTests.PdfBytes();
        var padded = new byte[10_527_704];                          // 10.04 MB
        bytes.CopyTo(padded, 0);

        var check = AttachmentChecker.Check(FileField(10_485_760), [new IncomingFile("contract.pdf", padded.Length, () => new MemoryStream(padded))]);

        Assert.Equal("contract.pdf is 10.1 MB. Each file can be up to 10 MB. Choose a smaller file.", Assert.Single(check.Errors).Message);
    }

    [Fact]
    public void A_schema_that_allows_less_names_its_own_limit_in_the_sentence()
    {
        var padded = new byte[700_000];
        AttachmentUnitTests.PdfBytes().CopyTo(padded, 0);

        var check = AttachmentChecker.Check(FileField(524_288), [new IncomingFile("scan.pdf", padded.Length, () => new MemoryStream(padded))]);

        Assert.Equal("scan.pdf is 684 KB. Each file can be up to 512 KB. Choose a smaller file.", Assert.Single(check.Errors).Message);
    }

    // ---- the form carries what the script needs, from the server's own constants ----------------------------------------------------------

    [Fact]
    public async Task The_form_element_carries_the_post_cap_and_the_headroom_both_from_the_constants_the_guard_uses()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var page = await RenderedForm.GetAsync(fx.ClientFor(PublicForms.Slug), Commercial);

        Assert.Matches(new Regex($"<form[^>]*data-max-total=\"{FormModel.PostLimitBytes}\""), page.Html);
        Assert.Matches(new Regex($"<form[^>]*data-total-headroom=\"{RequestTooLargeGuardAttribute.NonMultipartLimit}\""), page.Html);
        Assert.Equal(58_720_256, FormModel.PostLimitBytes);                  // 56 MB
        Assert.Equal(262_144, RequestTooLargeGuardAttribute.NonMultipartLimit);   // 256 KB
    }

    [Fact]
    public async Task The_file_status_line_is_the_only_live_region_the_wrapper_and_the_list_are_not()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var page = await RenderedForm.GetAsync(fx.ClientFor(PublicForms.Slug), Commercial);

        Assert.Matches(new Regex("<p[^>]*class=\"file-status\"[^>]*id=\"field-documents-status\"[^>]*role=\"status\"|<p[^>]*id=\"field-documents-status\"[^>]*role=\"status\"[^>]*class=\"file-status\"|<p[^>]*role=\"status\"[^>]*id=\"field-documents-status\""), page.Html);
        Assert.DoesNotMatch(new Regex("class=\"file-state\"[^>]*aria-live"), page.Html);
        Assert.DoesNotContain("aria-live", page.Html);
        Assert.Equal(1, Regex.Matches(page.Html, "role=\"status\"").Count);
    }

    // ---- the 413 page (P5) ----------------------------------------------------------------------------------------------------------------

    private static string Page(string? back = "/register/commercial_registration") => RequestTooLargeGuardAttribute.Page("/assets/portico.css", "56 MB", back);

    [Fact]
    public void The_413_page_says_what_happened_without_a_number_that_can_be_false_for_this_form()
    {
        var html = Page();

        Assert.Contains("<h1>What you sent is too large</h1>", html);
        Assert.Contains("Nothing was saved. The most we can accept in one go is 56 MB, and what you sent was bigger.", html);
        Assert.Contains("The size limit for each file is shown under its file box on the form. Remove or shrink the largest files, then send the form again.", html);
        Assert.DoesNotContain("10 MB", html);                                // a form may allow less
        Assert.DoesNotContain("5 files", html);
        Assert.Contains("<title>Error: Too large to send</title>", html);
        Assert.Single(Regex.Matches(html, "<h1>"));
    }

    [Fact]
    public void The_413_page_puts_the_browsers_Back_button_first_and_the_blank_form_second_with_the_forms_own_address()
    {
        var html = Page();

        var back = html.IndexOf("To keep your answers, use your browser's Back button. Most browsers keep what you typed, but you will need to choose your files again.", StringComparison.Ordinal);
        var blank = html.IndexOf("Or start a new blank form", StringComparison.Ordinal);
        Assert.True(back > 0, "the Back instruction is on the page");
        Assert.True(blank > back, "and the link to a blank form comes after it");
        Assert.Matches("<a href=\"/register/commercial_registration\">Or start a new blank form</a>", html);
        Assert.DoesNotContain("Back to the form", html);
    }

    [Fact]
    public void Where_there_is_no_form_to_go_back_to_the_page_keeps_the_Back_instruction_and_offers_no_link()
    {
        var html = Page(back: null);

        Assert.Contains("use your browser's Back button", html);
        Assert.DoesNotContain("Or start a new blank form", html);
        Assert.DoesNotContain("<a ", html);
    }
}
