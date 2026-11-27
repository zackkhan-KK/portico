// A test host has no TCP peer (TestServer): a trusted proxy is judged by the peer address, so a test that needs one puts the peer at 127.0.0.1 before anything else runs.
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;

namespace Portico.Api.Tests.Infrastructure;

public sealed class LoopbackPeerFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress = IPAddress.Parse("127.0.0.1"); return n(ctx); });
        next(app);
    };
}
