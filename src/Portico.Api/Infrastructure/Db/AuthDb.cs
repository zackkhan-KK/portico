// The sign-in connection: the same request transaction as RequestDb, on the portico_auth login role.
//
// portico_auth has no table privileges at all. It reaches data only through the definer functions it may
// execute, and it is the ONLY role that may execute session_create and token_issue (migration 010), so a
// compromise of the request path (portico_app) cannot mint a session or a claim link. Everything that ends in
// session_create therefore runs ENTIRELY on this connection: the password or TOTP verification, the lockout
// counters, the audit rows, register_business_account, claim_business and the session itself, in ONE transaction
// with ONE commit. Nothing ever assumes atomicity across the app connection and this one.
//
// Rules, each enforced by ArchitectureTests:
//   * An endpoint mapped with MapAuthApiGroup resolves AuthDb and never RequestDb.
//   * Only Features/Auth/** and the staff claim-invitation endpoint may name AuthDb.
//   * The connection establishes its OWN context: the tenant the middleware resolved, then the actor from
//     session_validate on THIS connection (portico_auth may execute it for exactly this), never a value copied
//     from the app connection. A sign-in request with no session cookie is the anonymous actor, as always.
//
// Not adapted from KynexOne (it has one database role).
using Npgsql;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Infrastructure.Db;

public static class AuthDataSource
{
    /// <summary>The service key of the portico_auth data source.</summary>
    public const string Key = "auth";
}

public class AuthDb : RequestDb
{
    private readonly NpgsqlDataSource _source;
    private readonly SessionContext _session;

    internal override bool IsSignInConnection => true;

    /// <summary>Audit rows for the sign-in flows, written on THIS connection so they commit with the work they record.</summary>
    public AuditWriter Audit { get; }

    public AuthDb([FromKeyedServices(AuthDataSource.Key)] NpgsqlDataSource source, SessionContext session, IHttpContextAccessor http)
    {
        _source = source;
        _session = session;
        Audit = new AuditWriter(this, session, http);
    }

    /// <summary>Opens the transaction on portico_auth and establishes tenant and actor on it. Called by MapAuthApiGroup.</summary>
    internal virtual async Task OpenAsync(HttpContext ctx, CancellationToken ct)
    {
        if (!_session.IsEstablished) throw new InvalidOperationException("AuthDb needs the tenant the session-context middleware resolved.");
        await BeginAsync(_source, ct);
        await SessionContextMiddleware.EstablishAsync(ctx, this, _session.TenantId, ct);
    }

    /// <summary>
    /// Spends a TOTP step for a staff member (consume_staff_mfa_step, 015; see MfaStepGuard). False is a replayed code.
    /// Only here, on the sign-in connection: portico_app may not execute the function. Needs no promoted actor, so call it
    /// BEFORE PromoteToVerifiedStaffAsync and before the sign-in is recorded as a success.
    /// </summary>
    internal Task<bool> TryConsumeMfaStepAsync(Guid tenantId, Guid staffId, long step, CancellationToken ct = default) =>
        Auth.MfaStepGuard.TryConsumeAsync(Tx, tenantId, staffId, step, ct);
}

public static class DataSourceRegistrationAuth
{
    /// <summary>Registers the keyed portico_auth data source and the scoped AuthDb. ConnectionStrings:Auth is required.</summary>
    public static IServiceCollection AddPorticoAuthDataSource(this IServiceCollection services)
    {
        services.AddKeyedSingleton<NpgsqlDataSource>(AuthDataSource.Key, (sp, _) =>
        {
            var cs = sp.GetRequiredService<IConfiguration>().GetConnectionString("Auth");
            if (string.IsNullOrWhiteSpace(cs))
                throw new InvalidOperationException(
                    "ConnectionStrings:Auth is not configured. Sign-in and claim run on the portico_auth role (migration 010), " +
                    "a different login from ConnectionStrings:App with a different password.");
            return new NpgsqlDataSourceBuilder(PoolDefaults.Apply(cs, PoolDefaults.AuthMaxPoolSize)).Build();
        });
        services.AddScoped<AuthDb>();
        return services;
    }
}
