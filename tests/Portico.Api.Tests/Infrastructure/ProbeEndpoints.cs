// Test-only endpoint module. The skeleton ships exactly one real endpoint
// (GET /api/staff/businesses, min role staff_viewer), so the role gate is proven
// against a probe that requires staff_reviewer, registered only in the test host
// through the same IEndpointModule seam real modules use.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Tests.Infrastructure;

/// <summary>A held request for the concurrency-cap tests: the endpoint waits on this gate (or until its client goes away). One test at a time (the collection runs serially).</summary>
public static class ProbeHold
{
    public static TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static int Reached;
    public static void Reset() { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously); Volatile.Write(ref Reached, 0); }
}

public sealed class ProbeEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/_probe/hold", async (HttpContext ctx) =>
        {
            Interlocked.Increment(ref ProbeHold.Reached);
            await ProbeHold.Gate.Task.WaitAsync(ctx.RequestAborted);
            return Results.Ok(new { held = true });
        });

        // The scheme the application sees (gap 24: what X-Forwarded-Proto from a trusted proxy changes, and what SameOriginWrites compares an Origin with).
        app.MapGet("/api/_probe/scheme", (HttpContext ctx) => Results.Text(ctx.Request.Scheme));

        app.MapApiGroup("/api/staff/_probe")
            .MapGet("/reviewer", () => Results.Ok(new { ok = true }))
            .RequireStaff(StaffRole.Reviewer);

        // The promoted-identity lifecycle, on the real AuthDb: promote, restart (a commit: the verification stands),
        // then roll back and restart (the work that earned the identity is gone, so the identity must go with it),
        // and write the audit row a failed claim writes. Reports the identity settings after each step.
        app.MapAuthApiGroup("/api/auth/_probe")
            .MapGet("/promoted-identity", async (Guid account, AuthDb db, HttpContext ctx) =>
            {
                async Task<string> Identity() =>
                    await db.ExecuteScalarAsync<string>("select coalesce(nullif(current_setting('app.actor_type', true), ''), 'none') || '|' || coalesce(current_setting('app.account_id', true), '')") ?? "";
                var baseline = await Identity();
                await db.PromoteToVerifiedBusinessAsync(account);
                var promoted = await Identity();
                await db.RestartAsync();
                var afterRestart = await Identity();
                await db.RollbackAndRestartAsync();
                var afterRollback = await Identity();
                // A LATER restart (a commit) must not bring the rolled-back identity back from the remembered promotions.
                await db.RestartAsync();
                var afterLaterRestart = await Identity();

                // The consequence that matters: with the identity gone, session_create must REFUSE (42501). A resurrected
                // identity would mint a session for an account whose verification was rolled back.
                var mintHash = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                string mint;
                try
                {
                    await db.ExecuteScalarAsync<Guid>("select session_id from session_create(@t, @h, null, null, null)",
                        new { t = ctx.RequestServices.GetRequiredService<Portico.Api.Infrastructure.Session.SessionContext>().TenantId, h = mintHash });
                    mint = "minted";
                }
                catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.InsufficientPrivilege)
                {
                    mint = "refused";
                    await db.RollbackAndRestartAsync();   // the refusal aborted the transaction
                }
                await db.Audit.WriteAuthEventAsync(AuthAuditAction.ClaimFailed, null, new { reason = "probe" });
                return Results.Ok(new { baseline, promoted, afterRestart, afterRollback, afterLaterRestart, mint, mintHash });
            });
    }
}
