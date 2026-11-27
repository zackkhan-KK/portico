// The guard may LOWER the server's request-body limit to its own, never raise it (W2.2 security review). W2.2's public routes set a 256 KB
// ceiling of their own; a configured Http:BodyLimits override of up to 1 MiB must not lift the server's limit above what a stage in front
// of the guard already set.
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

public sealed class BodyGuardServerLimitTests
{
    private sealed class FakeLimit(long? existing) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; } = existing;
    }

    private static async Task<long?> LimitAfterAsync(long? existing, string path, IDictionary<string, string?>? config = null)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(config ?? new Dictionary<string, string?>()).Build();
        var guard = new RequestBodyGuardMiddleware(_ => Task.CompletedTask, cfg);
        var ctx = new DefaultHttpContext();
        var feature = new FakeLimit(existing);
        ctx.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
        ctx.Request.Method = "POST";
        ctx.Request.Path = path;
        ctx.Request.Body = Stream.Null;
        await guard.InvokeAsync(ctx);
        return feature.MaxRequestBodySize;
    }

    [Fact]
    public async Task A_higher_server_limit_is_lowered_to_the_guards_own()
    {
        Assert.Equal(RequestBodyGuardMiddleware.ApiBodyLimit, await LimitAfterAsync(30_000_000, "/api/staff/me"));      // Kestrel's 30 MB default
        Assert.Equal(RequestBodyGuardMiddleware.AuthBodyLimit, await LimitAfterAsync(30_000_000, "/api/auth/staff/login"));
        Assert.Equal(RequestBodyGuardMiddleware.ApiBodyLimit, await LimitAfterAsync(null, "/api/staff/me"));            // no limit at all
    }

    [Fact]
    public async Task A_limit_a_stage_in_front_already_set_lower_is_never_raised_by_an_override()
    {
        var override256 = new Dictionary<string, string?> { ["Http:BodyLimits:/api/public"] = "1048576" };   // an override up to 1 MiB

        // The stage in front said 256 KB for this route. The guard's own limit for it is 1 MiB. The server limit must stay 256 KB.
        Assert.Equal(262_144, await LimitAfterAsync(262_144, "/api/public/register", override256));
        // And a lower existing limit than the guard's default stays too.
        Assert.Equal(10_000, await LimitAfterAsync(10_000, "/api/staff/me"));
    }
}
