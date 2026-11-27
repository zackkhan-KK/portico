// The export file's CELL rules (W5.2). No database. A spreadsheet runs a cell that begins with = + - @ (or a tab or a carriage return, which some
// spreadsheets skip before reading the formula) as a FORMULA: a business that registers as =HYPERLINK(...) would run in the administrator's own
// spreadsheet when the export is opened. Every cell that begins with one of those six characters is therefore prefixed with a single quote, which makes the
// spreadsheet read it as text. The mutant "the injection prefix removed" (db/tests/export_013_mutants.sh and artifacts/w5/w5.2/app-mutants) is killed by
// Formula_injection_a_cell_that_starts_with_a_formula_character_is_defanged.
using Portico.Api.Features.Exports;

namespace Portico.Api.Tests;

public sealed class ExportCsvTests
{
    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+1 555 0101", "'+1 555 0101")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1:A9)", "'@SUM(A1:A9)")]
    [InlineData("=HYPERLINK(\"http://evil.test\",\"click\")", "\"'=HYPERLINK(\"\"http://evil.test\"\",\"\"click\"\")\"")]   // prefixed AND quoted: it holds quotes and a comma
    [InlineData("=cmd|' /C calc'!A0", "'=cmd|' /C calc'!A0")]
    public void Formula_injection_a_cell_that_starts_with_a_formula_character_is_defanged(string value, string expected) =>
        Assert.Equal(expected, ExportCsv.Cell(value));

    [Fact]
    public void Formula_injection_a_tab_or_a_carriage_return_first_is_defanged_too()
    {
        Assert.Equal("'\t=1+1", ExportCsv.Cell("\t=1+1"));
        Assert.Equal("\"'\r=1+1\"", ExportCsv.Cell("\r=1+1"));   // a carriage return also forces quoting
    }

    [Theory]
    [InlineData("a=b")]
    [InlineData("x-y")]
    [InlineData("a@b.test")]
    [InlineData("1+1")]
    [InlineData("Lake Forest")]
    [InlineData("'already quoted")]
    [InlineData("2026-11-27T10:00:00Z")]
    public void A_cell_with_a_formula_character_anywhere_but_first_is_left_alone(string value) => Assert.Equal(value, ExportCsv.Cell(value));

    [Fact]
    public void A_dangerous_cell_that_also_needs_quoting_is_prefixed_first_and_quoted_around_the_prefix() =>
        Assert.Equal("\"'=a,b\"", ExportCsv.Cell("=a,b"));

    [Theory]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("two\r\nlines", "\"two\r\nlines\"")]
    public void A_cell_with_a_comma_a_quote_or_a_line_break_is_quoted_and_its_quotes_are_doubled(string value, string expected) =>
        Assert.Equal(expected, ExportCsv.Cell(value));

    [Fact]
    public void Null_and_empty_are_empty_cells() { Assert.Equal("", ExportCsv.Cell(null)); Assert.Equal("", ExportCsv.Cell("")); }

    [Fact]
    public void A_row_joins_escaped_cells_with_commas() =>
        Assert.Equal("id-1,'=x,\"a,b\",,end", ExportCsv.Row(["id-1", "=x", "a,b", null, "end"]));

    [Fact]
    public void A_timestamp_is_ISO_8601_in_UTC_to_the_second_whatever_the_kind_it_arrives_with()
    {
        Assert.Equal("2026-11-27T10:00:05Z", ExportCsv.Timestamp(new DateTime(2026, 11, 27, 10, 0, 5, 987, DateTimeKind.Utc)));
        Assert.Equal("2026-11-27T10:00:05Z", ExportCsv.Timestamp(new DateTime(2026, 11, 27, 10, 0, 5, DateTimeKind.Unspecified)));   // Npgsql hands timestamptz back as UTC
        Assert.Equal("", ExportCsv.Timestamp(null));
    }

    [Fact]
    public void The_columns_are_the_ones_migration_012_documents_with_UTC_written_in_the_timestamp_names_and_nothing_it_left_out()
    {
        Assert.Equal(
            ["id", "legal_name", "dba", "business_type", "naics", "contact_name", "contact_email", "contact_phone", "address_line1", "address_line2", "city", "state", "postal_code", "website", "status", "source", "claimed", "created_at_utc", "updated_at_utc"],
            ExportCsv.BusinessColumns);
        Assert.Equal(["id", "business_id", "form_key", "form_version", "status", "submitter_email", "submitted_at_utc", "reviewed_at_utc", "answers"], ExportCsv.SubmissionColumns);
        Assert.Equal(["file", "rows", "made_at_utc", "note"], ExportCsv.ManifestColumns);
        var left = new[] { "account_id", "assigned_to", "reviewed_by", "idempotency_key", "payload_hash", "password_hash", "storage_key", "ip_hash", "token_hash" };
        Assert.Empty(ExportCsv.BusinessColumns.Concat(ExportCsv.SubmissionColumns).Intersect(left));
    }
}
