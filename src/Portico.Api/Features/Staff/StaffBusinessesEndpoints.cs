// GET /api/staff/businesses — min role staff_viewer, cursor paginated, limit capped at 100.
//
// There is deliberately no "where tenant_id = ..." in the query. Tenant scoping is
// row-level security on business, driven by app.tenant_id from the verified session.
// The integration tests prove isolation through this endpoint, which only means
// something if the application is not also filtering.
//
// Every record returned writes a business.read audit row in the same transaction
// (one INSERT ... SELECT unnest). If that insert fails, the request fails and no
// data is returned: reads of business records are accountable, per the contract.
//
// Adapted from KynexOne: no direct source. KynexOne paginates with page/offset;
// Portico uses a keyset cursor on (created_at desc, id desc), which matches the
// business_tenant_created_idx index and does not drift when rows are inserted.
using System.Buffers.Binary;
using Microsoft.AspNetCore.WebUtilities;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Features.Staff;

public sealed class StaffBusinessesEndpoints : IEndpointModule
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/staff/businesses")
            .MapGet("", ListAsync)
            .RequireStaff(StaffRole.Viewer);
    }

    public sealed record BusinessSummary(
        Guid Id, string LegalName, string? Dba, string? BusinessType, string? Naics,
        string? ContactName, string? ContactEmail, string? ContactPhone,
        string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode,
        string? Website, string Status, string Source, bool Claimed,
        DateTime CreatedAt, DateTime UpdatedAt);

    public sealed record Page(IReadOnlyList<BusinessSummary> Items, string? NextCursor);

    private static async Task<IResult> ListAsync(
        HttpRequest request, RequestDb db, AuditWriter audit, CancellationToken ct)
    {
        if (!TryLimit(request.Query["limit"], out var limit))
            return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_limit", "limit must be a whole number of at least 1.");

        Cursor? after = null;
        var rawCursor = request.Query["cursor"].ToString();
        if (rawCursor.Length > 0)
        {
            if (!Cursor.TryDecode(rawCursor, out var decoded))
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_cursor", "cursor is not valid. Start again from the first page.");
            after = decoded;
        }

        var rows = (await db.QueryAsync<BusinessSummary>("""
            select id, legal_name, dba, business_type, naics,
                   contact_name, contact_email::text as contact_email, contact_phone,
                   address_line1, address_line2, city, state, postal_code,
                   website, status, source, account_id is not null as claimed,
                   created_at, updated_at
            from business
            where @hasCursor = false or (created_at, id) < (@afterAt, @afterId)
            order by created_at desc, id desc
            limit @take
            """,
            new
            {
                hasCursor = after is not null,
                afterAt = after?.CreatedAt ?? DateTime.UnixEpoch,
                afterId = after?.Id ?? Guid.Empty,
                take = limit + 1,
            }, ct)).ToList();

        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);

        await audit.WriteManyAsync("business.read", "business", rows.Select(r => r.Id).ToList(), ct);

        var next = hasMore ? new Cursor(rows[^1].CreatedAt, rows[^1].Id).Encode() : null;
        return Results.Ok(new Page(rows, next));
    }

    /// <summary>Absent -> default. Non-integer or below 1 -> invalid. Above the cap -> the cap.</summary>
    private static bool TryLimit(string? raw, out int limit)
    {
        limit = DefaultLimit;
        if (string.IsNullOrEmpty(raw)) return true;
        if (!int.TryParse(raw, out var parsed) || parsed < 1) return false;
        limit = Math.Min(parsed, MaxLimit);
        return true;
    }

    /// <summary>Opaque keyset cursor: base64url of (created_at as Unix microseconds, id).</summary>
    public sealed record Cursor(DateTime CreatedAt, Guid Id)
    {
        private const int Size = 8 + 16;

        public string Encode()
        {
            Span<byte> buf = stackalloc byte[Size];
            var micros = (CreatedAt.ToUniversalTime() - DateTime.UnixEpoch).Ticks / 10;
            BinaryPrimitives.WriteInt64BigEndian(buf, micros);
            Id.TryWriteBytes(buf[8..]);
            return WebEncoders.Base64UrlEncode(buf.ToArray());
        }

        public static bool TryDecode(string raw, out Cursor cursor)
        {
            cursor = null!;
            byte[] buf;
            try { buf = WebEncoders.Base64UrlDecode(raw); }
            catch (FormatException) { return false; }
            if (buf.Length != Size) return false;

            var micros = BinaryPrimitives.ReadInt64BigEndian(buf);
            if (micros < 0 || micros > (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / 10) return false;

            cursor = new Cursor(DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(micros * 10), DateTimeKind.Utc), new Guid(buf.AsSpan(8)));
            return true;
        }
    }
}
