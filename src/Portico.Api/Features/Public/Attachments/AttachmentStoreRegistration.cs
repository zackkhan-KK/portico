// The attachment store registration, shared by the two processes that touch the attachment root: the web process (stages and moves uploaded files, serves clean ones) and the
// scanner process (reads them to scan, sweeps and reconciles). One interface, one local-disk implementation, outside the content root. Attachments:RootPath is required outside
// Development and Testing, and the process refuses to start without it, so a missing setting is found at deploy, not by the first visitor with a file.
namespace Portico.Api.Features.Public.Attachments;

public static class AttachmentStoreRegistration
{
    public static IServiceCollection AddPorticoAttachmentStore(this IServiceCollection services) =>
        services.AddSingleton<IAttachmentStore>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var root = config["Attachments:RootPath"];
            if (string.IsNullOrWhiteSpace(root))
            {
                if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("Attachments:RootPath must be configured outside Development.");
                root = Path.Combine(Path.GetTempPath(), "portico-attachments");
            }
            return new LocalDiskAttachmentStore(root, env.ContentRootPath);
        });
}
