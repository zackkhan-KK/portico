// RED STUB (W1.1c round 1, item 5): behaves like the code it replaces.
namespace Portico.Api.Infrastructure.Mail;

public sealed class OutboxLocation
{
    public OutboxLocation(IConfiguration config, IHostEnvironment env)
    {
        var configured = config["Mail:OutboxPath"];
        Directory = string.IsNullOrWhiteSpace(configured) ? Path.Combine(env.ContentRootPath, "outbox") : configured;
    }

    public string Directory { get; }

    public void Ensure() => System.IO.Directory.CreateDirectory(Directory);

    public int Sweep(DateTimeOffset now, TimeSpan maxAge) => 0;
}
