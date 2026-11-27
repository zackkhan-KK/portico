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

public sealed class RequestDb : IAsyncDisposable
{
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private bool _completed;
    private readonly Dictionary<string, string> _settings = new();

    public bool IsOpen => _transaction is not null && !_completed;

    private NpgsqlTransaction Tx => IsOpen
        ? _transaction!
        : throw new InvalidOperationException(
            "No request transaction. Data access is only possible inside the session-context middleware.");

    internal async Task BeginAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        if (_connection is not null) throw new InvalidOperationException("Request transaction already open.");
        _connection = await dataSource.OpenConnectionAsync(ct);
        _transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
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
    /// Makes this request transaction the staff actor, exactly as the session-context middleware does
    /// from a verified session. CALL ONLY AFTER the staff member has been verified in this request
    /// (password AND TOTP): it lets session_create issue a session for them. Transaction-local.
    /// </summary>
    internal async Task PromoteToVerifiedStaffAsync(Guid verifiedStaffId, CancellationToken ct = default)
    {
        if (verifiedStaffId == Guid.Empty) throw new ArgumentException("A verified staff id is required.", nameof(verifiedStaffId));
        await SetContextAsync("app.actor_type", "staff", ct);
        await SetContextAsync("app.staff_id", verifiedStaffId.ToString(), ct);
    }

    /// <summary>
    /// The business twin: the password was verified, or a claim token proved control of the account's
    /// mailbox, in THIS request. CALL ONLY AFTER that verification. Transaction-local.
    /// </summary>
    internal async Task PromoteToVerifiedBusinessAsync(Guid verifiedAccountId, CancellationToken ct = default)
    {
        if (verifiedAccountId == Guid.Empty) throw new ArgumentException("A verified account id is required.", nameof(verifiedAccountId));
        await SetContextAsync("app.actor_type", "business", ct);
        await SetContextAsync("app.account_id", verifiedAccountId.ToString(), ct);
    }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (!IsOpen) return;
        await _transaction!.CommitAsync(ct);
        _completed = true;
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
        await ReopenAsync(ct);
    }

    /// <summary>
    /// Discards the current (possibly aborted) transaction and opens a fresh one carrying the same RLS
    /// settings, so the handler can write an audit row for a failure the database itself raised.
    /// </summary>
    public async Task RollbackAndRestartAsync(CancellationToken ct = default)
    {
        await RollbackAsync(ct);
        await ReopenAsync(ct);
    }

    private async Task ReopenAsync(CancellationToken ct)
    {
        if (_connection is null) throw new InvalidOperationException("No connection to restart on.");
        await _transaction!.DisposeAsync();
        _transaction = await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        _completed = false;
        foreach (var (name, value) in _settings)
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
