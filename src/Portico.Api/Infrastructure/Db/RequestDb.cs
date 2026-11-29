// The one database connection and transaction a request uses.
//
// Opened by SessionContextMiddleware, which sets the RLS session variables
// before anything else can query. Committed by the unit-of-work endpoint filter
// AFTER the handler returns and BEFORE the result is written, so a commit
// failure becomes a 500 rather than a 200 for work that never landed. Anything
// not committed is rolled back on dispose: an exception anywhere, including in
// an audit insert, discards the whole request's writes.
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
    /// Makes this request transaction the staff actor (app.actor_type = 'staff'), exactly as the
    /// session-context middleware does from a verified staff cookie.
    ///
    /// CALL ONLY AFTER the staff member has been verified in this request (password AND TOTP).
    /// Calling it earlier is the bootstrap deadlock reopened: it would let an unauthenticated
    /// request read and write staff-only rows. Transaction-local; it ends with the transaction.
    /// </summary>
    internal Task PromoteToVerifiedStaffAsync(Guid verifiedStaffId, CancellationToken ct = default)
    {
        if (verifiedStaffId == Guid.Empty) throw new ArgumentException("A verified staff id is required.", nameof(verifiedStaffId));
        return ExecuteAsync("select set_config('app.actor_type', 'staff', true)", null, ct);
    }

    /// <summary>
    /// Spends a TOTP step for a staff member (see MfaStepGuard). CALL ONLY AFTER PromoteToVerifiedStaffAsync,
    /// and before the sign-in is recorded as a success: a false return is a replayed code.
    /// </summary>
    internal Task<bool> TryConsumeMfaStepAsync(Guid tenantId, Guid staffId, long step, CancellationToken ct = default) =>
        Auth.MfaStepGuard.TryConsumeAsync(Tx, tenantId, staffId, step, ct);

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
