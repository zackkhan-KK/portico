// The export file's cell, row and timestamp rules, and the one list of columns of each file in the export ZIP.
//
//   * Columns: db/migrations/012_export.sql documents them; the page functions of 013 return them. THE LISTS BELOW ARE THE ONLY PLACE the worker reads them from, and
//     ExportWorkerTests reads the header rows of a real export back and compares them with these constants (supervisor decision 11). Timestamp columns carry "_utc"
//     in their names (decision 10) and hold ISO 8601 in UTC to the second (2026-11-27T10:00:00Z).
//   * Cells: RFC 4180 (a cell with a comma, a quote or a line break is quoted, quotes doubled; rows end in CRLF).
//   * FORMULA INJECTION. A spreadsheet runs a cell that begins with = + - @ (or a tab or a carriage return, which some spreadsheets skip before reading the formula)
//     as a formula: a business that registered as =HYPERLINK(...) would run in the administrator's own spreadsheet when the export is opened. Every such cell is
//     prefixed with a single quote, which makes the spreadsheet read it as text. The price is one visible apostrophe in front of a phone number that starts with +.
using System.Globalization;

namespace Portico.Api.Features.Exports;

public static class ExportCsv
{
    public const string LineEnd = "\r\n";

    /// <summary>The one list of businesses.csv columns, in order.</summary>
    public static readonly string[] BusinessColumns =
    [
        "id", "legal_name", "dba", "business_type", "naics", "contact_name", "contact_email", "contact_phone", "address_line1", "address_line2",
        "city", "state", "postal_code", "website", "status", "source", "claimed", "created_at_utc", "updated_at_utc",
    ];

    /// <summary>The one list of submissions.csv columns, in order.</summary>
    public static readonly string[] SubmissionColumns =
    [
        "id", "business_id", "form_key", "form_version", "status", "submitter_email", "submitted_at_utc", "reviewed_at_utc", "answers",
    ];

    /// <summary>The one list of manifest.csv columns: one row per data file, with its data-row count.</summary>
    public static readonly string[] ManifestColumns = ["file", "rows", "made_at_utc", "note"];

    /// <summary>The files are read in separate transactions (a page at a time, the lease renewed between pages), so on a tenant that is being written to while the export runs, a
    /// submission may name a business that businesses.csv does not hold yet, and the counts are those of the moments each file was read. The manifest says so.</summary>
    public const string ManifestNote = "Each file is read separately while the export runs; on a busy day the files may differ by the records added in between.";

    private static bool StartsAFormula(char c) => c is '=' or '+' or '-' or '@' or '\t' or '\r';

    /// <summary>One cell, defanged and quoted. Null and empty are the empty cell.</summary>
    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var v = StartsAFormula(value[0]) ? "'" + value : value;
        return v.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    /// <summary>One row: the cells escaped and joined by commas, without the line terminator.</summary>
    public static string Row(IEnumerable<string?> cells) => string.Join(',', cells.Select(Cell));

    /// <summary>A timestamp as ISO 8601 in UTC, to the second. A value of unspecified kind is UTC (Npgsql hands timestamptz back as UTC); a local one is converted.</summary>
    public static string Timestamp(DateTime? value)
    {
        if (value is not { } v) return "";
        v = v.Kind switch { DateTimeKind.Local => v.ToUniversalTime(), DateTimeKind.Unspecified => DateTime.SpecifyKind(v, DateTimeKind.Utc), _ => v };
        return v.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>A database value as the text of a cell: a Guid in lower case with hyphens, a boolean as true/false, a timestamp as above, anything else invariantly.</summary>
    public static string? Value(object? v) => v switch
    {
        null or DBNull => null,
        Guid g => g.ToString("D"),
        bool b => b ? "true" : "false",
        DateTime d => Timestamp(d),
        DateTimeOffset o => Timestamp(o.UtcDateTime),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };
}
