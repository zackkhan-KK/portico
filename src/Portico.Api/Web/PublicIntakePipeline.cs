// Request handling that has to sit in FRONT of routing, added through an IStartupFilter so Program.cs's pipeline is untouched.
//
//  1. A request timeout of five minutes (RequestTimeoutOptions.DefaultPolicy). A body sent a byte at a time cannot hold a
//     connection and a worker for longer than that; Kestrel's own minimum data rate cuts the slowest ones sooner.
//  2. BadHttpRequestException with status 413 becomes a 413 in plain words. The RequestTooLargeGuard answers a request that
//     DECLARES too much; this catches the one that declares nothing (chunked) or lies and trips the server's limit while its
//     body is being read, which would otherwise be a bare 400 or the pipeline's JSON 500. HTML requests get the page,
//     /api requests get the API's JSON error. Any other bad request keeps its own status.
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Web;

public sealed class PublicIntakePipeline : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseRequestTimeouts();
        app.Use((context, nextMiddleware) => AnswerTooLargeAsync(context, () => nextMiddleware()));
        next(app);
    };

    public static async Task AnswerTooLargeAsync(HttpContext context, Func<Task> next)
    {
        try
        {
            await next();
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                await ApiErrors.Of(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The request body is too large.").ExecuteAsync(context);
                return;
            }
            var assets = context.RequestServices.GetRequiredService<SiteAssets>();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(RequestTooLargeGuardAttribute.Page(assets.CssUrl, "less than you sent"));
        }
        catch (BadHttpRequestException e) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = e.StatusCode;
        }
    }
}
