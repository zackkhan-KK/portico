// An empty or whitespace password is a FAILED login, never a 500 (found by the W4.2 reproduction: POST /api/auth/staff/login with an empty
// password answered 500 "Argon2 needs a password set"). Every endpoint that takes a password must answer an empty one, a whitespace one and
// a missing one exactly as it answers a wrong one: the same status, the same body, the same audit, and the same work (the dummy hash).
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class EmptyPasswordTests(PorticoFixture fx)
{
    public static IEnumerable<object[]> Passwords() =>
    [
        [""],
        [" "],
        ["   \t  "],
        ["\n"],
    ];

    [Theory]
    [MemberData(nameof(Passwords))]
    public async Task Staff_login_with_an_empty_or_blank_password_is_the_same_401_as_a_wrong_one(string password)
    {
        var client = fx.ClientFor("lakeforest");
        var (wrong, _) = await StaffLogin.PasswordStepAsync(client, "nobody-empty-pw@lakeforest.test", "a wrong password");
        var (blank, cookie) = await StaffLogin.PasswordStepAsync(client, "nobody-empty-pw@lakeforest.test", password);

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, blank.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await blank.Content.ReadAsStringAsync());
        Assert.Null(cookie);
    }

    [Fact]
    public async Task Staff_login_with_no_password_member_at_all_is_a_401_not_a_500()
    {
        var client = fx.ClientFor("lakeforest");
        var response = await client.PostAsJsonAsync("/api/auth/staff/login", new { email = "nobody-empty-pw@lakeforest.test" });
        var nullPassword = await client.PostAsync("/api/auth/staff/login", JsonContent.Create(JsonDocument.Parse("""{"email":"nobody-empty-pw@lakeforest.test","password":null}""").RootElement));

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.InternalServerError, nullPassword.StatusCode);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest, $"missing password: {(int)response.StatusCode}");
    }

    [Theory]
    [MemberData(nameof(Passwords))]
    public async Task Staff_login_with_a_blank_password_for_a_REAL_account_is_a_failed_login_that_is_audited_and_counted_like_any_other(string password)
    {
        var client = fx.ClientFor("lakeforest");
        var before = await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeWrongPassword.Email, "wrong_password");

        var (response, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeWrongPassword.Email, password);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(cookie);
        Assert.Equal(before + 1, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeWrongPassword.Email, "wrong_password"));
    }

    [Theory]
    [MemberData(nameof(Passwords))]
    public async Task Business_login_with_an_empty_or_blank_password_is_the_same_401_as_a_wrong_one(string password)
    {
        var client = fx.ClientFor("lakeforest");
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("blank"));
        var (wrong, _) = await BusinessLogin.LoginAsync(client, account.Email, "a wrong password");
        var (blank, cookie) = await BusinessLogin.LoginAsync(client, account.Email, password);
        var (unknown, _) = await BusinessLogin.LoginAsync(client, BusinessLogin.NewEmail("nobody"), password);

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, blank.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await blank.Content.ReadAsStringAsync());
        Assert.Null(cookie);
    }

    [Fact]
    public async Task Business_login_with_no_password_member_is_not_a_500()
    {
        var client = fx.ClientFor("lakeforest");
        var response = await client.PostAsJsonAsync("/api/auth/business/login", new { email = BusinessLogin.NewEmail("nopw") });
        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(Passwords))]
    public async Task Claim_complete_with_a_blank_new_password_is_a_400_not_a_500(string password)
    {
        var client = fx.ClientFor("lakeforest");
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Blank Password Co", BusinessLogin.NewEmail("claim"));

        var response = await BusinessLogin.PostAsync(client, "/api/auth/business/claim/complete", new { token = claim.Token, password });

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Gone or HttpStatusCode.Unauthorized, $"claim complete: {(int)response.StatusCode}");
    }

    // ---- the hasher itself: a typed answer, never an exception ----

    [Theory]
    [MemberData(nameof(Passwords))]
    public void The_hasher_refuses_an_empty_or_blank_password_with_false_and_never_throws(string password)
    {
        var hasher = new Argon2idPasswordHasher();
        var stored = hasher.Hash("a real password, long enough");

        Assert.False(hasher.Verify(password, stored));
    }

    [Fact]
    public void The_hasher_refuses_to_HASH_an_empty_password_with_an_ArgumentException_not_a_crash_deep_in_Argon2()
    {
        // Hash("") would store a hash of a placeholder, which Verify can then never match: a silent lock-out. Refuse it at the door.
        var ex = Assert.Throws<ArgumentException>(() => new Argon2idPasswordHasher().Hash(""));
        Assert.Contains("password", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
