// A POST bigger than the limit is answered with a 413 page in plain words, not the bare 400 the framework gives.
//
// Why a filter and not just the limit: the framework's request-size limit is enforced while the BODY is read,
// and the first thing to read it is the antiforgery check, which fails and answers 400 with no content. A
// visitor who attached files that were too big then sees a blank page and no reason. This runs BEFORE
// antiforgery (order 950, antiforgery is 1000) and looks only at the declared Content-Length, so it never USES
// the body. It does read and throw away the rest of it AFTER the 413 has been sent, within a bound (BodyDrain: at most twice
// the limit, and never past the body deadline), because closing a connection with the body unread makes the operating system
// reset it, and the reset can arrive before the 413 does (PILOT-READINESS gap 27).
//
// Limits of this guard, stated plainly: it sees the declared length. A body sent with no length (chunked) that
// grows past the limit is still stopped by the server's own limit, and gets the framework's answer. A browser
// always declares the length for a form post.
//
// The page is built by hand (no tenant lookup, no database): a request this large is not worth a transaction,
// and the guard must work even when the host does not name a tenant. It uses the shell's stylesheet and no
// script, so it looks like the rest of the site and works anywhere.
using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Portico.Api.Web;

[AttributeUsage(AttributeTargets.Class)]
public sealed class RequestTooLargeGuardAttribute(long limitBytes) : Attribute, IAuthorizationFilter, IOrderedFilter
{
    /// <summary>A form with no files never needs more than this. Only multipart (files) may be larger.</summary>
    public const long NonMultipartLimit = 256 * 1024;

    /// <summary>How much of a refused body the server will read and throw away so its 413 can arrive (BodyDrain): twice the limit this guard enforces.</summary>
    public static long DrainBoundFor(long limit) => 2 * limit;

    public int Order => 950;
    public long LimitBytes { get; } = limitBytes;

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var request = context.HttpContext.Request;
        var length = request.ContentLength;
        var multipart = PublicIntakePipeline.IsMultipart(request);
        var limit = multipart ? LimitBytes : Math.Min(LimitBytes, NonMultipartLimit);
        // [RequestSizeLimit] (order 900) has just set the server's limit for the whole page, whatever the content type. Put the
        // smaller cap back for a body that is not multipart: this is what stops a CHUNKED one, which declares nothing to look at.
        if (!multipart) PublicIntakePipeline.LimitEveryBody(context.HttpContext);
        if (length is not { } declared || declared <= limit) return;

        var assets = context.HttpContext.RequestServices.GetRequiredService<SiteAssets>();
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        var (raw, deadline) = PublicIntakePipeline.DrainSource(context.HttpContext);
        context.Result = new TooLargeResult(Page(assets.CssUrl, Describe(limit), BackHref(context.HttpContext.Request)), declared, DrainBoundFor(LimitBytes), raw, deadline);
    }

    /// <summary>
    /// The 413 page, SENT AND FINISHED, and then the rest of the body read and thrown away within a bound (BodyDrain): the answer reaches the registrant first, and the connection
    /// closes with nothing unread, so no reset follows it (PILOT-READINESS gap 27).
    /// </summary>
    private sealed class TooLargeResult(string html, long declared, long drainBound, Stream? rawBody, DateTime? deadlineUtc) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var http = context.HttpContext;
            var bytes = System.Text.Encoding.UTF8.GetBytes(html);
            http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            http.Response.ContentType = "text/html; charset=utf-8";
            http.Response.ContentLength = bytes.Length;
            await http.Response.Body.WriteAsync(bytes);
            await http.Response.CompleteAsync();                                      // the registrant has the whole answer now
            await BodyDrain.AfterAnswerAsync(http, declared, drainBound, rawBody, deadlineUtc);
        }
    }

    /// <summary>"56 MB", "256 KB": what a person reads, rounded the way the field hints round.</summary>
    public static string Describe(long bytes) =>
        bytes >= 1_048_576
            ? $"{bytes / 1_048_576} MB"
            : $"{Math.Max(1, bytes / 1024)} KB";

    public static string TimedOutPage(string cssUrl, string? backHref = null) => $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <title>Error: Sending took too long</title>
        <link rel="stylesheet" href="{WebUtility.HtmlEncode(cssUrl)}">
        </head>
        <body>
        <main id="main" class="wrap" tabindex="-1">
        <h1>Sending took too long</h1>
        <p>Nothing was saved. The form and its files were still arriving when we stopped waiting, usually because the connection is slow.</p>
        <p>Send the form again. If you attached large files, try a faster connection or fewer files.</p>
        {(backHref is null ? "" : $"<p><a href=\"{WebUtility.HtmlEncode(backHref)}\">Back to the form</a> (it starts a blank form: you will need to enter your answers and choose your files again)</p>")}
        </main>
        </body>
        </html>
        """;

    /// <summary>The form's own address when the request was for one of our forms (so "Back to the form" is honest), else null.</summary>
    public static string? BackHref(HttpRequest request) =>
        System.Text.RegularExpressions.Regex.IsMatch(request.Path.Value ?? "", "^/register/[a-z][a-z0-9_]*$") ? request.Path.Value : null;

    public static string Page(string cssUrl, string limit, string? backHref = null) => $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <title>Error: Too large to send</title>
        <link rel="stylesheet" href="{WebUtility.HtmlEncode(cssUrl)}">
        </head>
        <body>
        <main id="main" class="wrap" tabindex="-1">
        <h1>What you sent is too large</h1>
        <p>Nothing was saved. The most we can accept in one go is {WebUtility.HtmlEncode(limit)}, and what you sent was bigger.</p>
        <p>The size limit for each file is shown under its file box on the form. Remove or shrink the largest files, then send the form again.</p>
        <p>To keep your answers, use your browser's Back button. Most browsers keep what you typed, but you will need to choose your files again.</p>
        {(backHref is null ? "" : $"<p><a href=\"{WebUtility.HtmlEncode(backHref)}\">Or start a new blank form</a></p>")}
        </main>
        </body>
        </html>
        """;
}
