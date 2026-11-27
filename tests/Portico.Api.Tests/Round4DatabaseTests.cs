// W2.2 round 4, database 2: the copy of W1.1b's 990 that the rollback of 011 restores cannot drift.
//
// db/rollback/990_before_011.sql is W1.1b's db/migrations/990_role_grants.sql as it was BEFORE 011 added its functions, below a header that says where it came
// from. Rolling 011 back restores the per-role EXECUTE lists from it, so a copy that quietly differs from W1.1b's file restores the wrong lists. This test pins
// the body (everything from the file's own first line, "-- Portico 990:", on) to the SHA-256 of W1.1b's final file. When W1.1b's file changes (its line-87 fix is
// the next change), the rebase refreshes the body from it (git show <w1.1b>:db/migrations/990_role_grants.sql) and updates the constant below in the same commit:
// this test failing is the reminder, and the only way to make it pass is to carry W1.1b's file.
using System.Security.Cryptography;
using System.Text;

namespace Portico.Api.Tests;

public sealed class Round4DatabaseTests
{
    /// <summary>SHA-256 of the body of 990_before_011.sql (hex), which must equal the SHA-256 of W1.1b's 990 at the commit named in the file's header.</summary>
    public const string Expected990BodySha256 = "0000000000000000000000000000000000000000000000000000000000000000";

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }

    internal static string BodyOf990Copy(out string header)
    {
        var text = File.ReadAllText(Path.Combine(Root(), "db", "rollback", "990_before_011.sql")).Replace("\r\n", "\n");
        const string start = "-- Portico 990:";
        var at = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at > 0, "990_before_011.sql must keep W1.1b's own first line (\"-- Portico 990:\") after its header");
        header = text[..at];
        return text[at..];
    }

    [Fact]
    public void The_body_of_the_990_copy_is_exactly_the_file_it_claims_to_be()
    {
        var body = BodyOf990Copy(out _);

        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

        Assert.True(sha == Expected990BodySha256,
            $"db/rollback/990_before_011.sql's body is {sha}, not {Expected990BodySha256}. It must be W1.1b's db/migrations/990_role_grants.sql, byte for byte: refresh it " +
            "from W1.1b's branch and update Expected990BodySha256 in the same commit.");
    }

    [Fact]
    public void The_header_names_the_commit_it_was_taken_from_and_the_workaround_it_carries_if_any()
    {
        _ = BodyOf990Copy(out var header);

        Assert.Matches(@"[0-9a-f]{7,40}", header);                                  // a commit of W1.1b's branch
        Assert.Contains("W1.1b", header);
    }
}
