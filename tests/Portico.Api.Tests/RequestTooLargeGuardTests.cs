// Finding 7 (W2.2 report): a POST over the size limit must be answered in plain words with a 413, not a bare 400.
// Kestrel's own limit cannot be exercised by TestServer, so the real-server evidence is
// artifacts/w2/w2.1/round3/413 (post-too-large.mjs against Kestrel); these tests cover the guard itself.
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class RequestTooLargeGuardTests
{
    private const long Limit = 256 * 1024;

    private static AuthorizationFilterContext Context(long? contentLength, string path = "/register/x")
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.Request.Path = path;
        http.Request.Method = "POST";
        http.Request.ContentLength = contentLength;
        return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
    }

    /// <summary>Runs the guard's result as the pipeline would (the page is written and the response completed, then the drain is attempted: with no raw body there is none) and returns what went out.</summary>
    private static (int Status, string? ContentType, string Html) Sent(AuthorizationFilterContext c)
    {
        Assert.NotNull(c.Result);
        using var body = new MemoryStream();
        c.HttpContext.Response.Body = body;
        c.Result!.ExecuteResultAsync(c).GetAwaiter().GetResult();
        body.Position = 0;
        return (c.HttpContext.Response.StatusCode, c.HttpContext.Response.ContentType, new StreamReader(body).ReadToEnd());
    }

    private static string Body(AuthorizationFilterContext c) => Sent(c).Html;

    [Fact]
    public void A_body_over_the_limit_is_a_413_page_in_plain_words()
    {
        var context = Context(Limit + 1);

        new RequestTooLargeGuardAttribute(Limit).OnAuthorization(context);

        var (status, contentType, html) = Sent(context);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status);
        Assert.StartsWith("text/html", contentType);
        Assert.Contains("too large", html);
        Assert.Contains("Nothing was saved", html);
        Assert.Contains("256 KB", html);                    // says the limit, in words a person reads
        Assert.Contains("Remove or shrink", html);          // and what to do
    }

    [Fact]
    public void The_413_page_is_a_real_page_with_a_language_a_title_one_h1_a_main_landmark_and_the_stylesheet()
    {
        var context = Context(Limit + 1);

        new RequestTooLargeGuardAttribute(Limit).OnAuthorization(context);
        var html = Body(context);

        Assert.Contains("<html lang=\"en\">", html);
        Assert.Matches("<title>[^<]+</title>", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "<h1[ >]"));
        Assert.Contains("<main", html);
        Assert.Matches("<link rel=\"stylesheet\" href=\"/assets/portico\\.css\\?v=[0-9a-f]{12}\">", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotMatch("[Ee]xception|stack|at Microsoft", html);          // nothing internal
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(Limit)]            // exactly the limit is allowed
    public void A_body_at_or_under_the_limit_passes_through(long length)
    {
        var context = Context(length);

        new RequestTooLargeGuardAttribute(Limit).OnAuthorization(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public void A_request_with_no_declared_length_is_left_to_the_server_limit()
    {
        var context = Context(null);

        new RequestTooLargeGuardAttribute(Limit).OnAuthorization(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public void The_guard_runs_before_antiforgery_which_reads_the_whole_body()
    {
        // The antiforgery authorization filter has order 1000; this must come before it, or the body is read first.
        Assert.True(new RequestTooLargeGuardAttribute(Limit).Order < 1000);
    }

    [Fact]
    public void The_registration_page_carries_the_guard_with_the_same_limit_as_its_request_size_limit()
    {
        var page = typeof(Portico.Api.Pages.Register.FormModel);

        var guard = (RequestTooLargeGuardAttribute)Attribute.GetCustomAttribute(page, typeof(RequestTooLargeGuardAttribute))!;
        var limit = (Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute)Attribute.GetCustomAttribute(page, typeof(Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute))!;

        Assert.NotNull(guard);
        Assert.Equal(Portico.Api.Pages.Register.FormModel.PostLimitBytes, guard.LimitBytes);
        Assert.Equal(guard.LimitBytes, ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)limit).MaxRequestBodySize);
    }
}
