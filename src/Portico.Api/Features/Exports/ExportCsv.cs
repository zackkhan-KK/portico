// W5.2 RED STUB: the columns are final (db/migrations/012_export.sql header and 013's page functions, with the "_utc" names of supervisor decision 10);
// the cell escaping and the timestamp format are not written yet.
namespace Portico.Api.Features.Exports;

public static class ExportCsv
{
    public const string LineEnd = "\r\n";

    /// <summary>The one list of businesses.csv columns, in order. The worker writes the header from it and ExportWorkerTests reads the header row back and compares.</summary>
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
    public static readonly string[] ManifestColumns = ["file", "rows", "made_at_utc"];

    /// <summary>One cell, escaped. STUB: the value as it is.</summary>
    public static string Cell(string? value) => value ?? "";

    /// <summary>One row: the cells escaped and joined by commas, without the line terminator. STUB.</summary>
    public static string Row(IEnumerable<string?> cells) => string.Join(',', cells.Select(Cell));

    /// <summary>A timestamp as ISO 8601 in UTC, to the second (2026-11-27T10:00:00Z). STUB.</summary>
    public static string Timestamp(DateTime? value) => value?.ToString("o") ?? "";
}
