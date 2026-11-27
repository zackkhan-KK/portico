// Reads an active form and writes a submission, both through the security-definer functions in
// migration 004 (get_active_form, public_submit). The anonymous role has no table privileges, so
// these two calls are the whole of what a visitor's request can do to the database.
//
// Runs on the request's own transaction (RequestDb), after the session context has been set.
using System.Text.Json;
using Npgsql;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Public;

public sealed record ActiveForm(Guid Id, string Key, int Version, string Title, FormSchema Schema);

/// <param name="WasCreated">False when the call was an idempotent replay of an earlier submission.</param>
public sealed record SubmitResult(string Reference, bool WasCreated);

/// <summary>The key was already used for a different submission (other answers, or another form). Answer 409.</summary>
public sealed class IdempotencyConflictException() : Exception("idempotency_conflict");

/// <summary>The form changed between the page and the write. Answer 409.</summary>
public sealed class FormVersionChangedException() : Exception("form_version_changed");

public enum FormLookupStatus { Found, NotFound, Unavailable }

public sealed record FormLookup(FormLookupStatus Status, ActiveForm? Form)
{
    public static readonly FormLookup Missing = new(FormLookupStatus.NotFound, null);
    public static readonly FormLookup Broken = new(FormLookupStatus.Unavailable, null);
}

public sealed class PublicFormService(RequestDb db, SessionContext session, ILogger<PublicFormService> log)
{
    public const int MaxKeyLength = 64;

    /// <summary>Idempotency keys the server issues for pages: 128+ bits as base64url.</summary>
    public static string NewIdempotencyKey() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// The address stored with a submission, in a form the ::inet cast accepts: an IPv6 zone id
    /// ("fe80::1%5") is not valid inet text, and an IPv4-mapped IPv6 address is stored as the IPv4 it is.
    /// </summary>
    public static string? ClientIp(System.Net.IPAddress? ip)
    {
        if (ip is null) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && ip.ScopeId != 0) ip = new System.Net.IPAddress(ip.GetAddressBytes());
        return ip.ToString();
    }

    public static bool IsIssuedKeyShape(string? key) =>
        key is { Length: >= 22 and <= 128 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// The SHAPE a JSON client's key must have: 22 to 200 characters from a safe alphabet. That is all this
    /// proves. A charset and a length do not show the key is random, or that the server issued it; a client can
    /// send "aaaaaaaaaaaaaaaaaaaaaaaa". The contract therefore tells clients to send a random value of at least
    /// 128 bits (api/openapi.yaml). Keys are looked up per tenant, so a guessable key lets someone learn the
    /// reference of another caller's submission; the page never accepts a client-chosen key for that reason.
    /// </summary>
    public static bool IsClientKeyShape(string? key) =>
        key is { Length: >= 22 and <= 200 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    public async Task<FormLookup> GetActiveAsync(string key, CancellationToken ct)
    {
        if (key.Length is 0 or > MaxKeyLength) return FormLookup.Missing;

        var row = await db.QuerySingleOrDefaultAsync<FormRow>(
            "select id, key, version, title, schema::text as schema from get_active_form(@tenant, @key)",
            new { tenant = session.TenantId, key }, ct);
        if (row is null) return FormLookup.Missing;

        try
        {
            return new FormLookup(FormLookupStatus.Found,
                new ActiveForm(row.Id, row.Key, row.Version, row.Title, FormSchema.Parse(row.Schema)));
        }
        catch (FormSchemaException e)
        {
            // A form that cannot be validated must not be shown half-working.
            log.LogError("Form {FormKey} (version {Version}) has a schema Portico cannot use: {Reason}", row.Key, row.Version, e.Message);
            return FormLookup.Broken;
        }
    }

    /// <summary>
    /// Creates the submission, or returns the one already created for this idempotency key.
    ///
    /// The database (migration 011) binds the key to what it was first used for. The application sends a SHA-256 over
    /// (key, form, version, the validated answers, the files' checksums); the same key with a different hash, or against
    /// another form, raises idempotency_conflict, and a stale form version raises form_version_changed. Both become
    /// exceptions the callers answer with 409, after rolling back to the savepoint so the transaction stays usable.
    ///
    /// Two requests with one key race on the unique index; the loser's insert fails with 23505, its work is rolled back
    /// to the savepoint, and the retry finds the winner's committed row (and reports was_created false).
    /// </summary>
    public async Task<SubmitResult> SubmitAsync(ActiveForm form, IReadOnlyDictionary<string, object> data, string idempotencyKey,
        string? ip, CancellationToken ct, string[]? storageKeys = null, IReadOnlyCollection<string>? fileChecksums = null)
    {
        var business = new Dictionary<string, string>();
        foreach (var field in form.Schema.Fields)
        {
            if (field.MapsTo is not { } target || !target.StartsWith("business.", StringComparison.Ordinal)) continue;
            if (data.TryGetValue(field.Key, out var v) && v is string or long or decimal)
                business[target["business.".Length..]] = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!;
        }

        var args = new
        {
            tenant = session.TenantId,
            form = form.Key,
            data = JsonSerializer.Serialize(data),
            business = JsonSerializer.Serialize(business),
            keys = storageKeys,
            key = idempotencyKey,
            ip,
            version = form.Version,
            hash = PayloadHash.Compute(idempotencyKey, form.Key, form.Version, data, fileChecksums ?? []),
        };
        const string call = """
            select reference as "Reference", was_created as "WasCreated"
            from public_submit(@tenant, @form, @data::jsonb, @business::jsonb, @keys::text[], @key, @ip::inet, @version, @hash)
            """;

        await db.ExecuteAsync("savepoint public_submit", null, ct);
        try
        {
            var result = await db.QuerySingleOrDefaultAsync<SubmitResult>(call, args, ct);
            await db.ExecuteAsync("release savepoint public_submit", null, ct);
            return result ?? throw new InvalidOperationException("public_submit returned no row.");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await db.ExecuteAsync("rollback to savepoint public_submit", null, ct);
            return await ReplayAsync(call, args, ct);
        }
        catch (PostgresException e) when (e.SqlState == "22023" && e.MessageText is "idempotency_conflict")
        {
            await db.ExecuteAsync("rollback to savepoint public_submit", null, ct);
            throw new IdempotencyConflictException();
        }
        catch (PostgresException e) when (e.SqlState == "22023" && e.MessageText is "form_version_changed")
        {
            await db.ExecuteAsync("rollback to savepoint public_submit", null, ct);
            throw new FormVersionChangedException();
        }
    }

    // The retry after losing a race can itself meet a conflicting claim.
    private async Task<SubmitResult> ReplayAsync(string call, object args, CancellationToken ct)
    {
        try
        {
            return await db.QuerySingleOrDefaultAsync<SubmitResult>(call, args, ct)
                   ?? throw new InvalidOperationException("public_submit returned no row on replay.");
        }
        catch (PostgresException e) when (e.SqlState == "22023" && e.MessageText is "idempotency_conflict")
        {
            await db.ExecuteAsync("rollback to savepoint public_submit", null, ct);
            throw new IdempotencyConflictException();
        }
    }

    private sealed class FormRow
    {
        public Guid Id { get; set; }
        public string Key { get; set; } = "";
        public int Version { get; set; }
        public string Title { get; set; } = "";
        public string Schema { get; set; } = "";
    }
}
