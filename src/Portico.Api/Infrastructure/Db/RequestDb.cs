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

    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (!IsOpen) return;
        await _transaction!.CommitAsync(ct);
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
