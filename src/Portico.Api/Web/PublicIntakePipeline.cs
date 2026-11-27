// STUB for the red run (W2.2 round 1).
using Microsoft.AspNetCore.Hosting;

namespace Portico.Api.Web;

public sealed class PublicIntakePipeline : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => next;
    public static Task AnswerTooLargeAsync(HttpContext context, Func<Task> next) => next();
}
