// Business sign-in, sign-out, claim, and "who am I".
//
//   POST /api/auth/business/login           { email, password }   -> 204 + session cookie, or 401/403/429
//   POST /api/auth/business/logout                                -> 204 (idempotent)
//   POST /api/auth/business/claim/verify    { token }             -> 200 { legal_name, account_exists }, or 410
//   POST /api/auth/business/claim/complete  { token, password? }  -> 204, or 400/401/403/410
//   GET  /api/business/me                                         -> 200 { account, businesses }
//
// Sign-in follows the staff rules: one 401 for unknown account, wrong password, suspended and locked; a
// dummy Argon2 verification on every miss so timing does not say whether the account exists; a per-account
// lock (begin_business_login) so a parallel burst cannot out-guess the 10-failure lockout; a wait of more
// than 3 s behind another attempt on the same account is the same 401.
//
// The one difference is WHERE the expensive hash runs. Argon2id takes tens to hundreds of milliseconds, and
// holding the per-account lock across it made every queued attempt wait for every hash ahead of it. So the
// attempt is two short transactions on ONE connection with the hash between them. No LOCK is held across the hash, but the
// connection is (it stays checked out, so the bounded pool, PoolDefaults, is what limits how many hashes run at once):
//   1. lock, read the account, commit (the lock is released);
//   2. verify the password (no lock, no open transaction work);
//   3. lock again, RE-READ the account, and only then decide: if it is locked now, or its hash changed, a
//      correct password still gets the same 401. So guesses that were in flight when the account locked
//      cannot succeed, and the 10-guess bound holds.
//
// Claim: the token is checked FIRST, so a bad token is a 410 for everybody. The account that gets bound is
// never named by the caller: it is the signed-in business session's own, or an account created here from the
// token (which proves control of the invited mailbox). claim_business (migration 008) reads it from the
// session, and the request body rejects unknown members, so sending `account_id` is a visible 400.
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Auth;

public sealed class BusinessAuthEndpoints : IEndpointModule
{
    private const int MaxEmailLength = 320;
    private const int MaxPasswordLength = 1024;
    internal const int MinNewPasswordLength = 12;
    internal const int MaxTokenLength = 256;

    public sealed record ClaimVerifyRequest(string? Token);
    public sealed record ClaimCompleteRequest(string? Token, string? Password);
    public sealed record AccountMe(Guid Id, string Email, string Status);
    public sealed record BusinessRef(Guid Id, string LegalName);
    public sealed record BusinessMe(AccountMe Account, IReadOnlyList<BusinessRef> Businesses);

    private sealed record AccountRow(Guid Id, string? PasswordHash, string Status, DateTime? EmailVerifiedAt, DateTime? LockedUntil);
    internal sealed record ClaimInfo(string LegalName, bool AccountExists);

    public void Map(IEndpointRouteBuilder app)
    {
        // Sign-in and claim run on the portico_auth connection (AuthDb), one transaction per request. The claim
        // pages are bearer-credential pages (the link IS the credential): never cached, never leaking a Referer.
        var auth = app.MapAuthApiGroup("/api/auth/business");
        auth.MapPost("/login", LoginAsync);
        auth.MapPost("/claim/verify", ClaimVerifyAsync);
        auth.MapPost("/claim/complete", ClaimCompleteAsync);
        app.MapApiGroup("/api/auth/business").MapPost("/logout", StaffAuthEndpoints.LogoutAsync);

        app.MapApiGroup("/api/business/me").MapGet("", MeAsync);
    }

    private static IResult InvalidCredentials() =>
        ApiErrors.Of(StatusCodes.Status401Unauthorized, "invalid_credentials", "Email or password is incorrect.");

    private static IResult ClaimGone() =>
        ApiErrors.Of(StatusCodes.Status410Gone, "claim_token_invalid", "This link has expired or has already been used.");

    // ---------------------------------------------------------------------------------------- login

    private static async Task<IResult> LoginAsync(
        HttpRequest request, HttpContext ctx, AuthDb db, SessionContext session,
        IPasswordHasher hasher, DummyPasswordHash dummy, AuthRateLimiter limiter, CancellationToken ct)
    {
        var body = await ApiBody.ReadAsync<StaffAuthEndpoints.LoginRequest>(request, ct);
        return await LoginCoreAsync(body?.Email, body?.Password, ctx, db, session, hasher, dummy, limiter, ct);
    }

    /// <summary>The sign-in itself, for the JSON endpoint above and for the sign-in page (BusinessPageAuth below): one implementation.</summary>
    internal static async Task<IResult> LoginCoreAsync(
        string? rawEmail, string? rawPassword, HttpContext ctx, AuthDb db, SessionContext session,
        IPasswordHasher hasher, DummyPasswordHash dummy, AuthRateLimiter limiter, CancellationToken ct)
    {
        var audit = db.Audit;
        var email = rawEmail?.Trim() ?? "";
        var password = rawPassword ?? "";
        // An EMPTY or blank password is not rejected here: it is a failed sign-in like any other (the hasher answers false for it, never throws),
        // so it is counted, audited and costs the same hash as a wrong one. Only a malformed email, or a password too long to hash, short-circuits.
        if (email.Length is 0 or > MaxEmailLength || password.Length > MaxPasswordLength)
        {
            hasher.Verify(password.Length <= MaxPasswordLength ? password : "", dummy.Value);
            return InvalidCredentials();
        }
        // The per-email limit counts FAILED sign-ins only (see AuthRateLimiter); every rejection below counts one.
        if (limiter.IsEmailThrottled(session.TenantId, email, out var retryAfter))
            return new RateLimitedResult(retryAfter);
        IResult Rejected() { limiter.RecordEmailFailure(session.TenantId, email); return InvalidCredentials(); }

        // Phase 1: read the account under the lock, then let the lock go.
        if (!await TryLockAsync(db, audit, session.TenantId, email, ct))
        {
            hasher.Verify(password, dummy.Value);
            return Rejected();
        }
        var first = await ResolveAsync(db, session.TenantId, email, ct);
        await db.RestartAsync(ct);

        // The hash, with no lock held. A miss costs the same as a hit.
        var verified = hasher.Verify(password, first?.PasswordHash ?? dummy.Value);
        var passwordOk = verified && first?.PasswordHash is not null;

        // Phase 2: lock again and decide on the account as it is NOW.
        if (!await TryLockAsync(db, audit, session.TenantId, email, ct)) return Rejected();
        var user = await ResolveAsync(db, session.TenantId, email, ct);

        if (user is null || first is null)
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, null, "unknown_account", ct);
            return Rejected();
        }
        if (user.Id != first.Id || user.PasswordHash != first.PasswordHash)
        {
            // The account changed while the hash ran (a password change, a deletion and re-creation): not a sign-in.
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, "stale_credentials", ct);
            return Rejected();
        }
        if (user.LockedUntil > DateTime.UtcNow)
        {
            // The same database calls as every other rejection (record_login_attempt, the audit row, the failure
            // function), so a locked account does not answer measurably faster. The function leaves an active lock
            // as it was. This reduces the timing difference between the paths; it does not close it.
            await RecordAttemptAsync(ctx, db, session.TenantId, email, succeeded: false, ct);
            await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason = "locked" }, ct);
            await db.ExecuteScalarAsync<DateTime?>(
                "select record_business_login_failure(@tenantId, @accountId)", new { tenantId = session.TenantId, accountId = user.Id }, ct);
            return Rejected();
        }
        if (!passwordOk)
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, "wrong_password", ct);
            return Rejected();
        }
        if (user.Status == "suspended")
        {
            await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason = "suspended" }, ct);
            return Rejected();
        }
        // Only reachable with the correct password, so this does not reveal whether an email exists.
        if (user.Status != "active" || user.EmailVerifiedAt is null)
        {
            await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason = "email_not_verified" }, ct);
            return ApiErrors.Of(StatusCodes.Status403Forbidden, "email_not_verified",
                "Confirm your email address before signing in.");
        }

        await RecordAttemptAsync(ctx, db, session.TenantId, email, succeeded: true, ct);
        await db.PromoteToVerifiedBusinessAsync(user.Id, ct);   // only now, after the password verified
        // auth.login_succeeded is written by session_create itself, as this account, in this transaction.
        await IssueSessionAsync(ctx, db, session.TenantId, ct);
        return Results.NoContent();
    }

    /// <summary>
    /// The per-account lock. false when the wait timed out (55P03, lock_timeout) or was cancelled
    /// (57014, statement_timeout): the transaction is aborted, so it is rolled back, restarted, and the
    /// attempt is audited. The caller answers with the ordinary 401.
    /// </summary>
    private static async Task<bool> TryLockAsync(AuthDb db, AuditWriter audit, Guid tenantId, string email, CancellationToken ct)
    {
        try
        {
            await db.ExecuteAsync("select begin_business_login(@tenantId, @email::citext)", new { tenantId, email }, ct);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
        {
            await db.RollbackAndRestartAsync(ct);
            await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason = "lock_timeout" }, ct);
            return false;
        }
    }

    private static Task<AccountRow?> ResolveAsync(AuthDb db, Guid tenantId, string email, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<AccountRow>("""
            select id, password_hash, status, email_verified_at, locked_until
            from resolve_business_login(@tenantId, @email::citext)
            """, new { tenantId, email }, ct);

    private static Task RecordAttemptAsync(HttpContext ctx, AuthDb db, Guid tenantId, string email, bool succeeded, CancellationToken ct) =>
        db.ExecuteScalarAsync<long>("""
            select record_login_attempt(@tenantId, 'business', @email::citext, @succeeded, @ip::inet)
            """, new { tenantId, email, succeeded, ip = ctx.Connection.RemoteIpAddress?.ToString() }, ct);

    private static async Task RecordFailureAsync(HttpContext ctx, AuthDb db, AuditWriter audit,
        Guid tenantId, string email, Guid? accountId, string reason, CancellationToken ct)
    {
        await RecordAttemptAsync(ctx, db, tenantId, email, succeeded: false, ct);
        await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason }, ct);
        // An unknown email makes the same database call, against a random id that matches nothing, so the
        // work done (and the time it takes) does not say whether the account exists.
        // The function audits auth.locked itself when it newly sets a lock (migration 010).
        await db.ExecuteScalarAsync<DateTime?>(
            "select record_business_login_failure(@tenantId, @accountId)", new { tenantId, accountId = accountId ?? Guid.NewGuid() }, ct);
    }

    /// <summary>Issues the server-side session for the actor already promoted in this request, and sets the cookie.</summary>
    private static async Task IssueSessionAsync(HttpContext ctx, AuthDb db, Guid tenantId, CancellationToken ct)
    {
        var token = SessionCookie.NewToken();
        await db.ExecuteScalarAsync<Guid>(
            "select session_id from session_create(@tenantId, @hash, @ip::inet, @userAgent, @replace::text)",
            new
            {
                tenantId,
                hash = SessionCookie.Hash(token),
                ip = ctx.Connection.RemoteIpAddress?.ToString(),
                userAgent = ctx.Request.Headers.UserAgent.ToString(),
                replace = SessionCookie.Read(ctx.Request) is { } presented ? SessionCookie.Hash(presented) : null,   // a fresh sign-in ends the session the browser presented
            }, ct);
        SessionCookie.Append(ctx.Response, token);
    }

    // ---------------------------------------------------------------------------------------- me

    private static async Task<IResult> MeAsync(RequestDb db, SessionContext session, CancellationToken ct)
    {
        // No tenant or owner filter: row-level security scopes both reads to the signed-in account.
        var account = await db.QuerySingleOrDefaultAsync<AccountMe>(
            "select id, email::text as email, status from business_account where id = @id", new { id = session.AccountId }, ct);
        if (account is null) return ApiErrors.Unauthenticated();
        var businesses = (await db.QueryAsync<BusinessRef>(
            "select id, legal_name from business where account_id = @id order by legal_name, id", new { id = session.AccountId }, ct)).ToList();
        return Results.Ok(new BusinessMe(account, businesses));
    }

    // ---------------------------------------------------------------------------------------- claim

    private static async Task<IResult> ClaimVerifyAsync(
        HttpRequest request, AuthDb db, SessionContext session, CancellationToken ct)
    {
        var audit = db.Audit;
        var body = await ApiBody.ReadAsync<ClaimVerifyRequest>(request, ct);
        if (body?.Token is not { Length: > 0 and <= MaxTokenLength } token)
            return ApiBody.Invalid("token", "A claim token is required.");

        var info = await ReadClaimAsync(db, audit, session.TenantId, TokenHash.Of(token), "verify", ct);
        return info is null
            ? ClaimGone()
            : Results.Ok(new { legal_name = info.LegalName, account_exists = info.AccountExists });
    }

    private static async Task<IResult> ClaimCompleteAsync(
        HttpRequest request, HttpContext ctx, AuthDb db, SessionContext session,
        IPasswordHasher hasher, CancellationToken ct)
    {
        var body = await ApiBody.ReadAsync<ClaimCompleteRequest>(request, ct);
        return await ClaimCompleteCoreAsync(body?.Token, body?.Password, session.IsBusiness, ctx, db, session, hasher, ct);
    }

    /// <summary>
    /// The claim itself, for the JSON endpoint above and the claim page. <paramref name="signedInBusiness"/> only chooses the route
    /// (bind the signed-in account, or create one from the token): the DATABASE decides who the actor is, from the session cookie on
    /// its own connection, so a wrong flag can only fail, never bind someone else.
    /// </summary>
    internal static async Task<IResult> ClaimCompleteCoreAsync(
        string? rawToken, string? rawPassword, bool signedInBusiness, HttpContext ctx, AuthDb db, SessionContext session,
        IPasswordHasher hasher, CancellationToken ct)
    {
        var audit = db.Audit;
        if (rawToken is not { Length: > 0 and <= MaxTokenLength } token)
            return ApiBody.Invalid("token", "A claim token is required.");
        var tokenHash = TokenHash.Of(token);

        // 1. The token, before anything else, so a bad token is a 410 whoever is asking.
        var info = await ReadClaimAsync(db, audit, session.TenantId, tokenHash, "complete", ct);
        if (info is null) return ClaimGone();

        // 2a. A signed-in business binds ITS OWN account. Nothing in the request names an account.
        if (signedInBusiness)
            return await BindAsync(db, audit, session.TenantId, tokenHash, createdSession: false, ctx, ct);

        // 2b. Otherwise an account is created from the token, unless one already exists for that mailbox.
        if (info.AccountExists)
            return ApiErrors.Of(StatusCodes.Status401Unauthorized, "sign_in_required",
                "An account already exists for this email address. Sign in, then open this link again.");
        var password = rawPassword ?? "";
        if (password.Length < MinNewPasswordLength || password.Length > MaxPasswordLength)
            return ApiBody.Invalid("password", $"Use at least {MinNewPasswordLength} characters.");

        var passwordHash = hasher.Hash(password);   // no lock is held here
        Guid accountId;
        try
        {
            accountId = await db.ExecuteScalarAsync<Guid>(
                "select register_business_account(@tenantId, @tokenHash, @passwordHash)",
                new { tenantId = session.TenantId, tokenHash, passwordHash }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InvalidParameterValue or PostgresErrorCodes.DeadlockDetected)
        {
            await db.RollbackAndRestartAsync(ct);
            if (ex.MessageText == "account_exists")
                return ApiErrors.Of(StatusCodes.Status401Unauthorized, "sign_in_required",
                    "An account already exists for this email address. Sign in, then open this link again.");
            await audit.WriteAuthEventAsync(AuthAuditAction.ClaimFailed, null, new { reason = "complete_register" }, ct);
            return ClaimGone();
        }

        await db.PromoteToVerifiedBusinessAsync(accountId, ct);   // the token proved control of the mailbox
        return await BindAsync(db, audit, session.TenantId, tokenHash, createdSession: true, ctx, ct);
    }

    /// <summary>claim_business (008): binds the session's own account and consumes the token; maps its errors.</summary>
    private static async Task<IResult> BindAsync(
        AuthDb db, AuditWriter audit, Guid tenantId, string tokenHash, bool createdSession, HttpContext ctx, CancellationToken ct)
    {
        try
        {
            await db.ExecuteScalarAsync<Guid>("select business_id from claim_business(@tenantId, @tokenHash)",
                new { tenantId, tokenHash }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.InvalidParameterValue
                                                         or PostgresErrorCodes.DeadlockDetected)
        {
            // 42501: the actor is not an eligible business account (401 / 403).  22023: the token is gone (410).
            // 40P01: a deadlock with a concurrent claim or invitation (the lock order is business first, so this
            // should not happen; if it ever does, the loser is told the link is no longer usable, the same 410).
            await db.RollbackAndRestartAsync(ct);
            switch (ex.MessageText)
            {
                case "not_authenticated":
                    return ApiErrors.Unauthenticated();
                case "claim_account_not_eligible":
                    return ApiErrors.Of(StatusCodes.Status403Forbidden, "claim_account_not_eligible",
                        "This account cannot claim a business yet. Confirm your email address first.");
                default:
                    var reason = ex.SqlState == PostgresErrorCodes.DeadlockDetected ? "deadlock" : ex.MessageText;
                    await audit.WriteAuthEventAsync(AuthAuditAction.ClaimFailed, null, new { reason }, ct);
                    return ClaimGone();
            }
        }

        if (createdSession) await IssueSessionAsync(ctx, db, tenantId, ct);
        return Results.NoContent();
    }

    /// <summary>The claim token's business name and whether an account exists, or null (and an audit row) when the token is gone.</summary>
    internal static async Task<ClaimInfo?> ReadClaimAsync(
        AuthDb db, AuditWriter audit, Guid tenantId, string tokenHash, string stage, CancellationToken ct)
    {
        try
        {
            return await db.QuerySingleOrDefaultAsync<ClaimInfo>(
                "select legal_name, account_exists from token_consume(@tenantId, 'claim_invitation', @tokenHash, false)",
                new { tenantId, tokenHash }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            await db.RollbackAndRestartAsync(ct);
            await audit.WriteAuthEventAsync(AuthAuditAction.ClaimFailed, null, new { reason = "token_invalid", stage }, ct);
            return null;
        }
    }
}

/// <summary>
/// The sign-in and claim for the business PORTAL PAGES, which work with no script: a browser posts a form to the page, the page calls
/// this, and this runs the very same code as the JSON endpoints (LoginCoreAsync, ClaimCompleteCoreAsync, ReadClaimAsync) on the
/// portico_auth connection, in one transaction with one commit. It lives in this file because this file is, with the other sign-in
/// endpoints, the only place that may name the auth connection (ArchitectureTests). It applies the same per-IP limit the middleware
/// applies to /api/auth/*, because the pages are not under that prefix.
/// </summary>
public sealed class BusinessPageAuth(AuthDb db, SessionContext session, IPasswordHasher hasher, DummyPasswordHash dummy, AuthRateLimiter limiter)
{
    /// <summary>What happened, in the terms a page needs. <c>Code</c> and <c>Fields</c> are the API's own error code and field messages.</summary>
    public sealed record Outcome(bool Ok, int Status, string? Code, string? Message, IReadOnlyDictionary<string, string>? Fields, int? RetryAfterSeconds);

    public sealed record ClaimView(string LegalName, bool AccountExists);

    /// <summary>The claim a token names, or null when the token is missing, unknown, expired or used (one answer for all four). Consumes nothing.</summary>
    public async Task<(ClaimView? View, int? RetryAfterSeconds)> LookUpClaimAsync(HttpContext ctx, string? token, CancellationToken ct)
    {
        if (token is not { Length: > 0 and <= BusinessAuthEndpoints.MaxTokenLength }) return (null, null);
        if (!limiter.TryAcquireIp(ctx.Connection.RemoteIpAddress?.ToString(), out var retry)) return (null, retry);
        await db.OpenAsync(ctx, ct);
        var info = await BusinessAuthEndpoints.ReadClaimAsync(db, db.Audit, session.TenantId, TokenHash.Of(token), "verify", ct);
        await db.CommitAsync(ct);
        return (info is null ? null : new ClaimView(info.LegalName, info.AccountExists), null);
    }

    public async Task<Outcome> SignInAsync(HttpContext ctx, string? email, string? password, CancellationToken ct)
    {
        if (!limiter.TryAcquireIp(ctx.Connection.RemoteIpAddress?.ToString(), out var retry)) return Limited(retry);
        await db.OpenAsync(ctx, ct);
        var result = await BusinessAuthEndpoints.LoginCoreAsync(email, password, ctx, db, session, hasher, dummy, limiter, ct);
        await db.CommitAsync(ct);
        return Read(result);
    }

    public async Task<Outcome> CompleteClaimAsync(HttpContext ctx, string? token, string? password, bool signedInBusiness, CancellationToken ct)
    {
        if (!limiter.TryAcquireIp(ctx.Connection.RemoteIpAddress?.ToString(), out var retry)) return Limited(retry);
        await db.OpenAsync(ctx, ct);
        var result = await BusinessAuthEndpoints.ClaimCompleteCoreAsync(token, password, signedInBusiness, ctx, db, session, hasher, ct);
        await db.CommitAsync(ct);
        return Read(result);
    }

    private static Outcome Limited(int retry) =>
        new(false, StatusCodes.Status429TooManyRequests, "rate_limited", "Too many attempts. Wait a moment and try again.", null, retry);

    private static Outcome Read(IResult result) => result switch
    {
        Microsoft.AspNetCore.Http.HttpResults.NoContent => new(true, StatusCodes.Status204NoContent, null, null, null, null),
        Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApiErrors.ErrorBody> json when json.Value is { } body =>
            new(false, json.StatusCode ?? StatusCodes.Status500InternalServerError, body.Error.Code, body.Error.Message, body.Error.Fields?.ToDictionary(kv => kv.Key, kv => kv.Value), null),
        RateLimitedResult limited => Limited(limited.RetryAfterSeconds),
        _ => new(false, StatusCodes.Status500InternalServerError, "internal_error", "Something went wrong. Nothing was changed.", null, null),
    };
}
