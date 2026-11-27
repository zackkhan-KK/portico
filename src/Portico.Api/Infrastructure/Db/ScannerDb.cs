// The scan and sweep worker's connection: the same transaction machinery as RequestDb, on the portico_scanner login role.
//
// portico_scanner has no table privilege of any kind. It reaches data only through the definer functions it may execute (the pin in
// db/migrations/990_role_grants.sql): set_document_scan_status, list_pending_documents, list_tenant_ids, list_unconsumed_upload_keys,
// delete_unconsumed_upload_keys and known_storage_keys. It is the ONLY role that may record a scan verdict, so a compromise of the request
// path (portico_app) cannot mark a file clean. Only the background worker holds this connection; nothing on a request ever opens it.
//
// Rules, each enforced by ArchitectureTests:
//   * Only the files in ScannerDb.MayName (this file, the guard that checks the connection, the worker and the work it runs) name
//     ScannerDb, ScannerDbFactory or ScannerDataSource. No endpoint, page or request service does.
//   * The context is established by RequestDb.EstablishAnonymousAsync (the one place that names app.* settings): this tenant, no actor, so
//     the audit rows the verdict writes say 'system'.
//
// Its own SMALL pool (the worker is one sequential loop; a few connections are plenty and the pool cannot starve the request path's).
using Npgsql;

namespace Portico.Api.Infrastructure.Db;

/// <summary>The portico_scanner data source. NOT configured is allowed only in Development and Testing (then there is no worker).</summary>
public sealed class ScannerDataSource(NpgsqlDataSource? source) : IAsyncDisposable
{
    /// <summary>The pool size when the connection string does not choose one.</summary>
    public const int DefaultMaxPoolSize = 4;

    /// <summary>Seconds between keepalive probes on the scanner's connections (a LISTEN connection that dies silently is otherwise noticed only by the next interval).</summary>
    public const int DefaultKeepaliveSeconds = 30;

    public NpgsqlDataSource? Source { get; } = source;
    public bool IsConfigured => Source is not null;

    /// <summary>Closes the pool with the host (a wrapper that is not disposed would leave its connections open).</summary>
    public ValueTask DisposeAsync() => Source?.DisposeAsync() ?? ValueTask.CompletedTask;
    public NpgsqlDataSource Required => Source ?? throw new InvalidOperationException("ConnectionStrings:Scanner is not configured.");

    /// <summary>Builds the data source from ConnectionStrings:Scanner; null when it is not set and the environment allows that.</summary>
    public static ScannerDataSource Create(IConfiguration config, IHostEnvironment env)
    {
        var cs = config.GetConnectionString("Scanner");
        if (string.IsNullOrWhiteSpace(cs))
        {
            if (env.IsDevelopment() || env.IsEnvironment("Testing")) return new ScannerDataSource(null);
            throw new InvalidOperationException(
                "ConnectionStrings:Scanner is not configured. Scanning uploaded files and sweeping unfinished uploads run on the portico_scanner role " +
                "(migration 011, pinned by 990), a different login from ConnectionStrings:App with a different password (PORTICO_SCANNER_PASSWORD). " +
                "Without it no file is ever scanned, so none is ever released. Only Development and Testing may start without it.");
        }
        var builder = new NpgsqlConnectionStringBuilder(cs);
        // (ContainsKey is true for every known keyword; the serialized string holds only what the operator wrote.)
        if (!builder.ConnectionString.Contains("Pool Size", StringComparison.OrdinalIgnoreCase)) builder.MaxPoolSize = DefaultMaxPoolSize;
        if (string.IsNullOrWhiteSpace(builder.ApplicationName)) builder.ApplicationName = "portico-scanner";
        // A LISTEN connection that dies silently (a dropped route, a restarted proxy) would otherwise be noticed only by the next interval: probe it.
        if (!builder.ConnectionString.Contains("Keepalive", StringComparison.OrdinalIgnoreCase)) builder.KeepAlive = DefaultKeepaliveSeconds;
        return new ScannerDataSource(new NpgsqlDataSourceBuilder(builder.ConnectionString).Build());
    }
}

/// <summary>One transaction on the scanner connection. Commit it, or it is rolled back on dispose.</summary>
public sealed class ScannerDb : RequestDb
{
    /// <summary>The ONLY files that may name the scanner connection (checked by ArchitectureTests).</summary>
    public static readonly string[] MayName =
        ["ScannerDb.cs", "ScannerRoleGuard.cs", "ScanRunner.cs", "ScanWorker.cs", "ScanWakeListener.cs", "UploadSweep.cs"];

    internal ScannerDb() { }
}

/// <summary>Opens scanner transactions: with no tenant (to list the tenants) or for one tenant with no actor.</summary>
public sealed class ScannerDbFactory(ScannerDataSource data)
{
    public bool IsConfigured => data.IsConfigured;

    /// <summary>A transaction with NO tenant: list_tenant_ids is the one function that wants that.</summary>
    public async Task<ScannerDb> OpenAsync(CancellationToken ct)
    {
        var db = new ScannerDb();
        try { await db.BeginAsync(data.Required, ct); }
        catch { await db.DisposeAsync(); throw; }
        return db;
    }

    /// <summary>A transaction for one tenant, as no actor (the audit rows say 'system').</summary>
    public async Task<ScannerDb> OpenForTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var db = await OpenAsync(ct);
        try { await db.EstablishAnonymousAsync(tenantId, ct); }
        catch { await db.DisposeAsync(); throw; }
        return db;
    }
}

public static class DataSourceRegistrationScanner
{
    /// <summary>Registers the portico_scanner data source and the factory. ConnectionStrings:Scanner is required outside Development and Testing.</summary>
    public static IServiceCollection AddPorticoScannerDataSource(this IServiceCollection services)
    {
        services.AddSingleton(sp => ScannerDataSource.Create(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>()));
        services.AddSingleton<ScannerDbFactory>();
        return services;
    }
}
