// The one database connection and transaction a request uses.
//
// Opened by SessionContextMiddleware, which sets the RLS session variables
// before anything else can query. Committed by the unit-of-work endpoint filter
// AFTER the handler returns and BEFORE the result is written, so a commit
// failure becomes a 500 rather than a 200 for work that never landed. Anything
// not committed is rolled back on dispose: an exception anywhere, including in
// an audit insert, discards the whole request's writes.
//
// The transaction-local RLS settings (app.tenant_id, app.actor_type, ...) are remembered here, so a
// handler that must END its transaction mid-request (to release an advisory lock before an expensive
// Argon2 verification, or to continue after a statement failed and the transaction is aborted) can
// start a fresh one with the SAME context: RestartAsync / RollbackAndRestartAsync.
//
// Not adapted from KynexOne. KynexOne commits the business change and writes
// the audit row in a separate SaveChanges (see its AuditService comment on
// "post-commit 500"), which is exactly what Portico must not do.
using System.Data;
using Dapper;
using Npgsql;

namespace Portico.Api.Infrastructure.Db;

/// <remarks>
/// Not sealed for exactly one reason: <see cref="AuthDb"/>, the same transaction machinery on the portico_auth
/// connection. Nothing else may derive from it.
/// </remarks>
public class RequestDb : IAsyncDisposable
{
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private NpgsqlDataSource? _dataSource;
    private bool _completed;
    private readonly Dictionary<string, string> _settings = new();
    private readonly Dictionary<string, string> _promoted = new();

    public bool IsOpen => _transaction is not null && !_completed;

    /// <summary>True only on the portico_auth connection (AuthDb). The audit writer uses it to pick the full or the narrow audit function.</summary>
    internal virtual bool IsSignInConnection => false;

    private NpgsqlTransaction Tx => IsOpen
        ? _transaction!
        : throw new InvalidOperationException(
            "No request transaction. Data access is only possible inside the session-context middleware.");

    internal async Task BeginAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        if (_connection is not null) throw new InvalidOperationException("Request transaction already open.");
        _dataSource = dataSource;
        _connection = await dataSource.OpenConnectionAsync(ct);
        _transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
    }

    /// <summary>
    /// Gives the connection back to the pool while the caller does slow work that needs no database (writing an upload to disk): the transaction is ROLLED BACK and the
    /// connection released, so nothing of the pool is held while the work runs. ONLY for a request that has written nothing yet (its transaction so far only read); anything it
    /// had written is gone. <see cref="ResumeAsync"/> takes a connection again, with the same context settings, and every query in between throws.
    /// It refuses on the sign-in connection, and for a request that has PROMOTED its identity (a verified staff member or business: the rollback would drop what the request proved,
    /// and replaying a proof onto a different connection is exactly what must never be a side effect of "giving a connection back").
    /// </summary>
    internal async Task PauseAsync(CancellationToken ct = default)
    {
        if (!IsOpen) throw new InvalidOperationException("No request transaction to pause.");
        if (IsSignInConnection) throw new InvalidOperationException("The sign-in connection cannot be paused: its transaction is the sign-in itself.");
        if (_promoted.Count > 0) throw new InvalidOperationException("A request that has promoted its identity (a verified staff member or business) cannot pause its transaction.");
        await RollbackAsync(ct);
        await _transaction!.DisposeAsync();
        _transaction = null;
        await _connection!.DisposeAsync();
        _connection = null;
    }

    /// <summary>A new connection and transaction after <see cref="PauseAsync"/>, carrying the settings the request had (tenant and the rest of the baseline, and anything promoted).</summary>
    internal async Task ResumeAsync(CancellationToken ct = default)
    {
        if (_connection is not null || _dataSource is null) throw new InvalidOperationException("The request transaction is not paused.");
        try
        {
            _connection = await _dataSource.OpenConnectionAsync(ct);
            _transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            _completed = false;
            foreach (var (name, value) in _settings)
                await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
            foreach (var (name, value) in _promoted)
                await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
        }
        catch
        {
            // FAIL CLOSED: a transaction whose identity settings are not all in place is never kept. Roll it back, give the connection to the pool, and leave the request with no
            // connection at all (every query then throws), so nothing can run in a half-built context and nothing in the pool carries a tenant.
            if (_transaction is not null) { try { await _transaction.DisposeAsync(); } catch (Exception) { /* the connection is discarded below */ } }
            if (_connection is not null) { try { await _connection.DisposeAsync(); } catch (Exception) { /* nothing more to do */ } }
            _transaction = null;
            _connection = null;
            _completed = true;
            throw;
        }
    }

    public Task<IEnumerable<T>> QueryAsync<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Tx.Connection!.QueryAsync<T>(new CommandDefinition(sql, args, Tx, cancellationToken: ct));

    public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Tx.Connection!.QuerySingleOrDefaultAsync<T>(new CommandDefinition(sql, args, Tx, cancellationToken: ct));

    public Task<T?> ExecuteScalarAsync<T>(string sql, object? args = null, CancellationToken ct = default) =>
        Tx.Connection!.ExecuteScalarAsync<T>(new CommandDefinition(sql, args, Tx, cancellationToken: ct));

    public Task<int> ExecuteAsync(string sql, object? args = null, CancellationToken ct = default) =>
        Tx.Connection!.ExecuteAsync(new CommandDefinition(sql, args, Tx, cancellationToken: ct));

    /// <summary>
    /// Sets a transaction-local setting (app.*) AND remembers it, so a restarted transaction gets it again.
    /// Internal on purpose: only the session-context middleware and the Promote* methods below call it,
    /// and an architecture test fails if any other file names an app.* setting.
    /// </summary>
    internal async Task SetContextAsync(string name, string value, CancellationToken ct = default)
    {
        _settings[name] = value;
        await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
    }

    /// <summary>
    /// The ANONYMOUS request context: this tenant, no actor type, no account, no staff member. The one way any caller (the
    /// session-context middleware, and the public pages that run outside /api) establishes it, so no other file ever names an
    /// app.* identity setting (ArchitectureTests pins the allow-list at exactly RequestDb and the middleware). Remembered, so a
    /// restarted transaction gets it again. It also overwrites anything an earlier step set: an anonymous context never inherits
    /// an identity.
    /// </summary>
    internal async Task EstablishAnonymousAsync(Guid tenantId, CancellationToken ct = default)
    {
        await SetContextAsync("app.tenant_id", tenantId.ToString(), ct);
        await SetContextAsync("app.actor_type", "", ct);
        await SetContextAsync("app.account_id", "", ct);
        await SetContextAsync("app.staff_id", "", ct);
    }

    /// <summary>
    /// A setting established by a verification made in THIS request (a password, a claim token), as opposed to
    /// the baseline the middleware established from the validated session. It survives RestartAsync (a commit:
    /// the verification stands) but NOT RollbackAndRestartAsync (the work that established it was rolled back,
    /// so the identity must not outlive it).
    /// </summary>
    private async Task SetPromotedAsync(string name, string value, CancellationToken ct)
    {
        _promoted[name] = value;
        await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
    }

    /// <summary>
    /// Makes this request transaction the staff actor, exactly as the session-context middleware does
    /// from a verified session. CALL ONLY AFTER the staff member has been verified in this request
    /// (password AND TOTP): it lets session_create issue a session for them. Transaction-local.
    /// </summary>
    internal async Task PromoteToVerifiedStaffAsync(Guid verifiedStaffId, CancellationToken ct = default)
    {
        if (verifiedStaffId == Guid.Empty) throw new ArgumentException("A verified staff id is required.", nameof(verifiedStaffId));
        await SetPromotedAsync("app.actor_type", "staff", ct);
        await SetPromotedAsync("app.staff_id", verifiedStaffId.ToString(), ct);
    }

    /// <summary>
    /// The business twin: the password was verified, or a claim token proved control of the account's
    /// mailbox, in THIS request. CALL ONLY AFTER that verification. Transaction-local.
    /// </summary>
    internal async Task PromoteToVerifiedBusinessAsync(Guid verifiedAccountId, CancellationToken ct = default)
    {
        if (verifiedAccountId == Guid.Empty) throw new ArgumentException("A verified account id is required.", nameof(verifiedAccountId));
        await SetPromotedAsync("app.actor_type", "business", ct);
        await SetPromotedAsync("app.account_id", verifiedAccountId.ToString(), ct);
    }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (!IsOpen) return;
        await _transaction!.CommitAsync(ct);
        _completed = true;
    }

    /// <summary>
    /// Commits and GIVES THE CONNECTION BACK to the pool, for a request that is done with this connection but will
    /// run on. A committed transaction on a connection that stays checked out still costs a server connection slot
    /// for the rest of the request: during a sign-in's password check that doubled the slots in use, and under a
    /// burst the server ran out (53300). Nothing can be queried afterwards; the unit-of-work commit becomes a no-op.
    /// </summary>
    public async Task CommitAndReleaseAsync(CancellationToken ct = default)
    {
        await CommitAsync(ct);
        if (_transaction is not null) { await _transaction.DisposeAsync(); _transaction = null; }
        if (_connection is not null) { await _connection.DisposeAsync(); _connection = null; }
    }

    /// <summary>
    /// Ends the request transaction by rolling it back, and marks it complete so the unit-of-work
    /// filter's CommitAsync becomes a no-op. For a handler that has decided to discard everything
    /// it wrote and still return a normal response (an aborted transaction cannot be continued,
    /// and must never be committed). Nothing can be queried afterwards.
    /// </summary>
    public async Task RollbackAsync(CancellationToken ct = default)
    {
        if (!IsOpen) return;
        try { await _transaction!.RollbackAsync(ct); }
        catch (NpgsqlException) { /* connection already broken; dispose below discards it */ }
        _completed = true;
    }

    /// <summary>
    /// Commits what has been done so far, releasing every lock it holds, and opens a fresh transaction
    /// carrying the same RLS settings. Used to drop the per-account advisory lock before hashing a password.
    /// </summary>
    public async Task RestartAsync(CancellationToken ct = default)
    {
        await CommitAsync(ct);
        await ReopenAsync(keepPromoted: true, ct);
    }

    /// <summary>
    /// Discards the current (possibly aborted) transaction and opens a fresh one carrying the BASELINE settings
    /// only (tenant, and whoever the validated session says the caller is). Any identity this request promoted
    /// after a verification is dropped with the work that earned it, so the follow-up audit row (claim.failed)
    /// is written as the anonymous caller it now is.
    /// </summary>
    public async Task RollbackAndRestartAsync(CancellationToken ct = default)
    {
        await RollbackAsync(ct);
        _promoted.Clear();
        await ReopenAsync(keepPromoted: false, ct);
    }

    private async Task ReopenAsync(bool keepPromoted, CancellationToken ct)
    {
        if (_connection is null) throw new InvalidOperationException("No connection to restart on.");
        await _transaction!.DisposeAsync();
        _transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        _completed = false;
        foreach (var (name, value) in _settings)
            await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
        if (keepPromoted)
            foreach (var (name, value) in _promoted)
                await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_transaction is not null)
        {
            if (!_completed)
            {
                try { await _transaction.RollbackAsync(); }
                catch (NpgsqlException) { /* connection already broken; dispose below discards it */ }
            }
            await _transaction.DisposeAsync();
        }
        if (_connection is not null) await _connection.DisposeAsync();
        _completed = true;
    }
}
