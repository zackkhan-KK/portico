// Which process this is. One binary, two roles:
//   web      (the default)  serves HTTP. Holds the App and Auth logins and NEVER the scanner's.
//   scanner  (--role scanner, or PORTICO_ROLE=scanner)  the scan worker as a process of its own: holds the scanner login and nothing else, serves no HTTP.
//
// The reason is the credential. portico_scanner is the only login that may record a scan verdict ('clean' is what releases a file to staff), so it must not live in the process
// that parses every visitor's multipart body and renders every page. A compromise of the web process then has no way to mark a file clean (gap 21c).
namespace Portico.Api.Infrastructure.Hosting;

public enum PorticoRole { Web, Scanner }

public static class PorticoRoles
{
    public const string EnvironmentVariable = "PORTICO_ROLE";

    /// <summary>The role named by --role, else PORTICO_ROLE, else web. Anything else is refused: a typo must not start the wrong process.</summary>
    public static PorticoRole Resolve(string[] args, Func<string, string?>? environment = null)
    {
        string? value = null;
        for (var i = 0; i < args.Length; i++)
        {
            // A --role with no value is an error, never "the default role": the process that starts must be the one that was asked for.
            if (args[i] == "--role") { value = i + 1 < args.Length && args[i + 1].Length > 0 ? args[i + 1] : throw new InvalidOperationException("--role needs a value: web or scanner."); break; }
            if (args[i].StartsWith("--role=", StringComparison.Ordinal))
            {
                value = args[i]["--role=".Length..];
                if (value.Length == 0) throw new InvalidOperationException("--role= needs a value: web or scanner.");
                break;
            }
        }
        value ??= (environment ?? Environment.GetEnvironmentVariable)(EnvironmentVariable);
        return value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "web" => PorticoRole.Web,
            "scanner" => PorticoRole.Scanner,
            var other => throw new InvalidOperationException($"--role / {EnvironmentVariable} must be 'web' or 'scanner' (it is '{other}')."),
        };
    }

    /// <summary>The web process refuses to start with the scanner credential anywhere in its configuration, so it cannot creep back (a compose file, an env file, a copied secret).</summary>
    public static void AssertWebHoldsNoScannerCredential(IConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("Scanner")))
            throw new InvalidOperationException(
                "Refusing to start the web process: ConnectionStrings:Scanner is set. The scan worker is a process of its own (--role scanner, or PORTICO_ROLE=scanner) and the " +
                "scanner login is the only one that may record a scan verdict, so it must not be in the process that serves visitors. Remove it from the web process's configuration.");
    }
}
