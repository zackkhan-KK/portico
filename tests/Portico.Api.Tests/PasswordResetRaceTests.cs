// Two-connection tests for reset_business_password (migration 014). Each holds one transaction open on one connection while the reset runs on another, and
// knows that the reset is WAITING (pg_stat_activity says it is blocked on a lock) before it lets the first one go: nothing here depends on timing or on a sleep.
//
//   * A sign-in racing a reset. A sign-in decides on the account as it read it, then inserts its session. begin_business_login (010) holds an advisory lock for
//     all of that, and the reset takes the SAME lock, so the two take turns. Without it a sign-in that had read the OLD hash could insert its session after the
//     reset had revoked the account's sessions, with an issued_at later than password_changed_at: the new password would not have ended that session.
//   * The re-check after the locks. The reset reads the link unlocked, then waits for the account's row lock; whatever happened to the link meanwhile (here: it was
//     used by someone else) must be seen when the wait ends.
using Dapper;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PasswordResetRaceTests(PorticoFixture fx)
{
    private const string NewHash = "$argon2id$v=19$raced-new";

    private static HttpClient Client(PorticoApiFactory factory) =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });

    private const string CompletePath = "/api/auth/business/password-reset/complete";

    /// <summary>An owner and a live reset link for it (issued through the real endpoint, so the token is the mailed one); the hash is what the database stores.</summary>
    private async Task<(BusinessSeed Owner, string TokenHash)> OwnerWithALinkAsync(string legalName)
    {
        var (owner, token) = await OwnerWithATokenAsync(legalName);
        return (owner, TokenHash.Of(token));
    }

    /// <summary>An owner and the RAW token of a live reset link for it (what the owner's page would send to /complete).</summary>
    private async Task<(BusinessSeed Owner, string Token)> OwnerWithATokenAsync(string legalName)
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var owner = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("race"), legalName: legalName);
        await using (var db = await fx.OpenPrivilegedAsync())      // back-dated: see PasswordResetTests.BackdateAsync (these must not crowd the fixture off a first page)
            await db.ExecuteAsync("update business set created_at = timestamptz '2000-01-01 00:00:00+00' where id = @id", new { id = owner.BusinessId });
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var response = await BusinessLogin.PostAsync(client, $"/api/staff/businesses/{owner.BusinessId}/password-resets", null, cookie);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var message = host.Outbox().Last(m => m.GetProperty("to").GetString() == owner.Email);
        var link = message.GetProperty("text").GetString()!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        return (owner, System.Web.HttpUtility.ParseQueryString(new Uri(link).Query)["token"]!);
    }

    /// <summary>A sign-in that holds the account's sign-in lock and does not let go until the returned transaction is rolled back (begin_business_login, as the endpoint runs it).</summary>
    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> HoldTheSignInLockAsync(string email)
    {
        var connection = new NpgsqlConnection(fx.AuthConnectionString);
        await connection.OpenAsync();
        var tx = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("select set_config('app.tenant_id', @t, true)", new { t = fx.LakeForestId.ToString() }, tx);
        await connection.ExecuteAsync("select begin_business_login(@t, @e::citext)", new { t = fx.LakeForestId, e = email }, tx);
        return (connection, tx);
    }

    /// <summary>The reset, as the endpoint runs it: its own portico_auth connection and transaction, the tenant set, the function called, committed.</summary>
    private async Task<Guid> ResetAsync(string tokenHash)
    {
        await using var connection = new NpgsqlConnection(fx.AuthConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync("select set_config('app.tenant_id', @t, true)", new { t = fx.LakeForestId.ToString() }, tx);
        var id = await connection.ExecuteScalarAsync<Guid>(
            "select reset_business_password(@t, @h, @p, @ip::inet, @ua)",
            new { t = fx.LakeForestId, h = tokenHash, p = NewHash, ip = "198.51.100.77", ua = "RaceTest/1.0" }, tx);
        await tx.CommitAsync();
        return id;
    }

    /// <summary>Waits until a reset_business_password call is blocked on a lock, and says so; a reset that never blocks fails the test here, not by a timeout somewhere else.</summary>
    private async Task WaitUntilTheResetIsBlockedAsync(string what)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var blocked = await db.ExecuteScalarAsync<long>(
                "select count(*) from pg_stat_activity where wait_event_type = 'Lock' and query ilike '%reset_business_password%' and pid <> pg_backend_pid()");
            if (blocked > 0) return;
            await Task.Delay(25);
        }
        Assert.Fail($"the reset never waited ({what}): it did not take the lock a sign-in holds, so it can run between a sign-in's read and its session insert");
    }

    [Fact]
    public async Task A_sign_in_held_open_across_a_reset_is_ended_by_it_the_reset_waits_for_the_sign_in_and_then_revokes_its_session()
    {
        var (owner, tokenHash) = await OwnerWithALinkAsync("Race Sign In Co");
        var sessionToken = TokenHash.Of("race-session-" + Guid.NewGuid());

        // The sign-in, as BusinessAuthEndpoints.LoginAsync runs its second phase, in ONE transaction the test holds open: the per-account lock, the read of the
        // account (the OLD hash: the reset has not run), and then (below) the session insert.
        await using var signIn = new NpgsqlConnection(fx.AuthConnectionString);
        await signIn.OpenAsync();
        await using var tx = await signIn.BeginTransactionAsync();
        await signIn.ExecuteAsync("select set_config('app.tenant_id', @t, true)", new { t = fx.LakeForestId.ToString() }, tx);
        await signIn.ExecuteAsync("select begin_business_login(@t, @e::citext)", new { t = fx.LakeForestId, e = owner.Email }, tx);
        var oldHash = await signIn.ExecuteScalarAsync<string>("select password_hash from resolve_business_login(@t, @e::citext)", new { t = fx.LakeForestId, e = owner.Email }, tx);
        Assert.StartsWith("$argon2id$", oldHash);

        // The reset starts NOW, on its own connection, and must wait for that sign-in.
        var reset = Task.Run(() => ResetAsync(tokenHash));
        await WaitUntilTheResetIsBlockedAsync("a sign-in holds the account's sign-in lock");
        Assert.False(reset.IsCompleted, "the reset finished while a sign-in that had read the old hash was still open");

        // The sign-in finishes: its session is inserted (session_create, as the account) and committed. Its issued_at is later than the reset's start.
        await signIn.ExecuteAsync("select set_config('app.actor_type', 'business', true), set_config('app.account_id', @a, true)", new { a = owner.Id.ToString() }, tx);
        await signIn.ExecuteAsync("select session_id from session_create(@t, @h, '203.0.113.5'::inet, 'sign-in', null)", new { t = fx.LakeForestId, h = sessionToken }, tx);
        await tx.CommitAsync();

        Assert.Equal(owner.Id, await reset);

        await using var check = await fx.OpenPrivilegedAsync();
        var (revokedAt, passwordChangedAt, issuedAt) = await check.QuerySingleAsync<(DateTime?, DateTime, DateTime)>(
            "select s.revoked_at, a.password_changed_at, s.issued_at from app_session s join business_account a on a.id = s.account_id where s.token_hash = @h", new { h = sessionToken });
        Assert.NotNull(revokedAt);                                                        // the session the racing sign-in made is ended by the reset
        Assert.Equal(0, await check.ExecuteScalarAsync<long>("select count(*) from app_session where account_id = @a and revoked_at is null", new { a = owner.Id }));
        Assert.True(passwordChangedAt > issuedAt, "password_changed_at is the moment of the change, later than the start of the sign-in's transaction");
        Assert.Equal(NewHash, await check.ExecuteScalarAsync<string>("select password_hash from business_account where id = @a", new { a = owner.Id }));
    }

    [Fact]
    public async Task A_sign_in_that_begins_after_the_reset_has_it_waits_for_the_reset_and_reads_the_NEW_hash()
    {
        var (owner, tokenHash) = await OwnerWithALinkAsync("Race After Co");
        // the reset holds the lock (the test holds the reset's transaction open by holding the ACCOUNT ROW the reset needs next, so it is parked right after the lock)
        await using var holder = await fx.OpenPrivilegedAsync();
        await using var holderTx = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("select 1 from business_account where id = @a for update", new { a = owner.Id }, holderTx);
        var reset = Task.Run(() => ResetAsync(tokenHash));
        await WaitUntilTheResetIsBlockedAsync("the account row is held");          // the reset has the sign-in lock and waits for the row

        // a sign-in now asks for the same lock: it must wait for the reset
        var signIn = Task.Run(async () =>
        {
            await using var c = new NpgsqlConnection(fx.AuthConnectionString);
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await c.ExecuteAsync("select set_config('app.tenant_id', @t, true)", new { t = fx.LakeForestId.ToString() }, t);
            await c.ExecuteAsync("select begin_business_login(@t, @e::citext)", new { t = fx.LakeForestId, e = owner.Email }, t);
            var hash = await c.ExecuteScalarAsync<string>("select password_hash from resolve_business_login(@t, @e::citext)", new { t = fx.LakeForestId, e = owner.Email }, t);
            await t.CommitAsync();
            return hash;
        });
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && await db.ExecuteScalarAsync<long>(
                       "select count(*) from pg_stat_activity where wait_event_type = 'Lock' and query ilike '%begin_business_login%' and pid <> pg_backend_pid()") == 0)
                await Task.Delay(25);
            Assert.True(await db.ExecuteScalarAsync<long>(
                "select count(*) from pg_stat_activity where wait_event_type = 'Lock' and query ilike '%begin_business_login%' and pid <> pg_backend_pid()") > 0,
                "the sign-in did not wait for the reset: the two do not share a lock");
        }
        Assert.False(signIn.IsCompleted);

        await holderTx.CommitAsync();                                                  // the reset carries on and commits
        Assert.Equal(owner.Id, await reset);

        Assert.Equal(NewHash, await signIn);                                           // the sign-in that waited reads the NEW hash: its old-password verification is stale and refused
    }

    [Fact]
    public async Task A_link_used_by_someone_else_while_the_reset_waited_for_the_account_is_refused_when_the_wait_ends()
    {
        var (owner, tokenHash) = await OwnerWithALinkAsync("Race Recheck Co");
        await using var holder = await fx.OpenPrivilegedAsync();
        await using var holderTx = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("select 1 from business_account where id = @a for update", new { a = owner.Id }, holderTx);   // the account row, held

        var reset = Task.Run(() => ResetAsync(tokenHash));                              // it read the link (open), took the sign-in lock, and now waits for the row
        await WaitUntilTheResetIsBlockedAsync("the account row is held");

        // meanwhile the link is spent (another request used it) and the holder lets go
        await holder.ExecuteAsync("update auth_token set consumed_at = now() where token_hash = @h", new { h = tokenHash }, holderTx);
        await holderTx.CommitAsync();

        var refused = await Assert.ThrowsAnyAsync<PostgresException>(() => reset);
        Assert.Equal("token_invalid", refused.MessageText);                             // the re-check after the locks saw it
        Assert.Equal("22023", refused.SqlState);
        await using var check = await fx.OpenPrivilegedAsync();
        Assert.NotEqual(NewHash, await check.ExecuteScalarAsync<string>("select password_hash from business_account where id = @a", new { a = owner.Id }));
        Assert.Equal(0, await check.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'auth.password_reset' and entity_id = @a", new { t = fx.LakeForestId, a = owner.Id }));
    }

    // ------------------------------------------------------------------------------------------------------------ a lock that is never given up (W1.3.1)

    [Fact]
    public async Task The_reset_function_gives_up_on_a_held_sign_in_lock_after_three_seconds_with_55P03_and_changes_nothing()
    {
        var (owner, tokenHash) = await OwnerWithALinkAsync("Race Function Timeout Co");
        var (holder, holderTx) = await HoldTheSignInLockAsync(owner.Email);
        await using var _ = holder;
        await using var __ = holderTx;

        var reset = Task.Run(() => ResetAsync(tokenHash));
        await WaitUntilTheResetIsBlockedAsync("a sign-in holds the account's sign-in lock and never lets go");
        var finished = await Task.WhenAny(reset, Task.Delay(TimeSpan.FromSeconds(15)));
        await holderTx.RollbackAsync();                                                  // let go either way: a failed test must not leave the lock held
        Assert.True(ReferenceEquals(finished, reset), "the reset was still waiting for the lock after 15 seconds: reset_business_password has no lock_timeout");

        var gaveUp = await Assert.ThrowsAsync<PostgresException>(() => reset);
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, gaveUp.SqlState);              // 55P03, lock_timeout (begin_business_login gives up the same way)
        await using var check = await fx.OpenPrivilegedAsync();
        Assert.NotEqual(NewHash, await check.ExecuteScalarAsync<string>("select password_hash from business_account where id = @a", new { a = owner.Id }));
        Assert.Equal(1, await check.ExecuteScalarAsync<long>(
            "select count(*) from auth_token where account_id = @a and purpose = 'password_reset' and consumed_at is null", new { a = owner.Id }));   // the link is still open
    }

    [Fact]
    public async Task A_reset_that_cannot_get_the_sign_in_lock_is_the_one_410_answer_not_a_500_and_the_link_still_works_afterwards()
    {
        var (owner, token) = await OwnerWithATokenAsync("Race Endpoint Timeout Co");
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var (holder, holderTx) = await HoldTheSignInLockAsync(owner.Email);
        await using var _ = holder;
        await using var __ = holderTx;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var complete = Task.Run(() => BusinessLogin.PostAsync(client, CompletePath, new { token, password = "a passphrase that is long enough" }));
        await WaitUntilTheResetIsBlockedAsync("a sign-in holds the account's sign-in lock and never lets go");
        var finished = await Task.WhenAny(complete, Task.Delay(TimeSpan.FromSeconds(15)));
        clock.Stop();
        await holderTx.RollbackAsync();
        Assert.True(ReferenceEquals(finished, complete), "the request was still waiting after 15 seconds: reset_business_password has no lock_timeout");

        var refused = await complete;
        Assert.Equal(System.Net.HttpStatusCode.Gone, refused.StatusCode);                // the same answer as a used or expired link, never a 500
        Assert.Contains("reset_token_invalid", await refused.Content.ReadAsStringAsync());
        Assert.InRange(clock.Elapsed.TotalSeconds, 2.5, 12);                             // it waited its three seconds: not refused at once, and not for ever

        // nothing was half done: with the lock gone the same link completes
        var again = await BusinessLogin.PostAsync(client, CompletePath, new { token, password = "a passphrase that is long enough" });
        Assert.Equal(System.Net.HttpStatusCode.NoContent, again.StatusCode);
    }
}
