// W2.2 round 2, blocker 2: the 256 KB cap for bodies that are not multipart/form-data must hold for CHUNKED bodies too (no declared length
// for the guard to look at). It is the server's own limit, set per request through IHttpMaxRequestBodySizeFeature before anything reads the body,
// and re-applied after [RequestSizeLimit] on the form page, which would otherwise raise it to 56 MB for every content type.
// TestServer applies no request limits, so these are handler-level tests of what is SET; tests/e2e/request-limits.spec.ts shows the served
// app enforcing it (chunked 5 MB urlencoded to the form, 1 MB JSON to staff sign-in).
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class NonMultipartLimitTests
{
    private sealed class Limit(long? value) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; set; }
        public long? MaxRequestBodySize { get; set; } = value;
    }

    private static (DefaultHttpContext Context, Limit Feature) Request(string? contentType, long? serverDefault = 30_000_000, long? contentLength = null, bool readOnly = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        if (contentType is not null) context.Request.ContentType = contentType;
        context.Request.ContentLength = contentLength;
        var feature = new Limit(serverDefault) { IsReadOnly = readOnly };
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
        return (context, feature);
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("text/plain")]
    [InlineData(null)]
    public void Every_body_that_is_not_multipart_is_limited_to_256_KB_whether_or_not_it_declares_a_length(string? contentType)
    {
        var (context, feature) = Request(contentType);

        PublicIntakePipeline.LimitEveryBody(context);

        Assert.Equal(256L * 1024, feature.MaxRequestBodySize);
    }

    [Theory]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("MULTIPART/FORM-DATA; boundary=x")]
    public void A_multipart_body_is_capped_at_256_KB_too_until_the_form_page_raises_it_with_RequestSizeLimit(string contentType)
    {
        var (context, feature) = Request(contentType, serverDefault: 30_000_000);

        PublicIntakePipeline.LimitEveryBody(context);

        Assert.Equal(256L * 1024, feature.MaxRequestBodySize);
    }

    [Fact]
    public void A_server_default_that_is_already_lower_is_not_raised()
    {
        var (context, feature) = Request("application/json", serverDefault: 1000);

        PublicIntakePipeline.LimitEveryBody(context);

        Assert.Equal(1000, feature.MaxRequestBodySize);
    }

    [Fact]
    public void A_read_only_feature_after_the_body_was_started_is_left_alone_not_thrown_at()
    {
        var (context, feature) = Request("application/json", readOnly: true);

        PublicIntakePipeline.LimitEveryBody(context);

        Assert.Equal(30_000_000, feature.MaxRequestBodySize);
    }

    [Fact]
    public void A_request_with_no_such_feature_is_left_alone()
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";

        PublicIntakePipeline.LimitEveryBody(context);          // must not throw
    }

    private static AuthorizationFilterContext FilterContext(HttpContext http) =>
        new(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);

    [Fact]
    public void The_guard_runs_after_the_size_limit_attribute_and_puts_256_KB_back_for_a_non_multipart_form_post()
    {
        // [RequestSizeLimit(56 MB)] has just set the feature to 56 MB for this request, whatever its content type.
        var (context, feature) = Request("application/x-www-form-urlencoded", serverDefault: 56L * 1024 * 1024);
        var filter = FilterContext(context);

        new RequestTooLargeGuardAttribute(56L * 1024 * 1024).OnAuthorization(filter);

        Assert.Equal(256L * 1024, feature.MaxRequestBodySize);
        Assert.Null(filter.Result);                                       // nothing declared: the guard itself refuses nothing
    }

    [Fact]
    public void The_guard_leaves_a_multipart_form_post_at_56_MB()
    {
        var (context, feature) = Request("multipart/form-data; boundary=x", serverDefault: 56L * 1024 * 1024);

        new RequestTooLargeGuardAttribute(56L * 1024 * 1024).OnAuthorization(FilterContext(context));

        Assert.Equal(56L * 1024 * 1024, feature.MaxRequestBodySize);
    }

    [Fact]
    public void The_guard_runs_after_RequestSizeLimit_in_filter_order()
    {
        var order = new RequestTooLargeGuardAttribute(1).Order;
        var sizeLimit = new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1).Order;

        Assert.True(order > sizeLimit, $"guard {order} must come after RequestSizeLimit {sizeLimit}");
    }
}
