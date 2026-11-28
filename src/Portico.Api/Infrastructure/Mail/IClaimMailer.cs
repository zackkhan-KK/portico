// Delivery of a claim invitation, behind ONE interface.
//
// Choosing a real mail provider (and what it costs, and what data leaves the building) is an owner
// decision. Until then the only implementation writes the message to a local file outbox, so a person
// (or a test) can read the link and nothing leaves the machine. The raw claim token exists in exactly
// two places: the link inside the message handed to this interface, and the SHA-256 of it in the database.
// It is never in an HTTP response, an audit row or a log line.
using System.Text.Json;

namespace Portico.Api.Infrastructure.Mail;

public sealed record ClaimInvitationMessage(
    string TenantSlug, Guid BusinessId, string To, string LegalName, string Link, DateTimeOffset ExpiresAt);

/// <summary>
/// A password-reset link for a business owner (gap 25, docs/design/surface-password-reset.md section D). It goes to the account's SIGN-IN
/// address, never the business contact address. The business's name and the owner's address are never in the text.
/// </summary>
public sealed record PasswordResetMessage(
    string TenantSlug, string TenantName, string? SupportEmail, string? SupportPhone,
    Guid BusinessId, string To, string Link, DateTimeOffset ExpiresAt);

public interface IClaimMailer
{
    /// <summary>Delivers the message or throws. A throw fails the request, so no invitation is reported as sent that was not queued.</summary>
    Task SendAsync(ClaimInvitationMessage message, CancellationToken ct);

    /// <summary>
    /// Delivers a password-reset link or throws (the request then rolls back: no token, no audit row, the cooldown slot given back). There is
    /// deliberately NO default delivery: an implementation written before gap 25 that does not override this fails closed, loudly, instead
    /// of dropping a credential on the floor.
    /// </summary>
    Task SendAsync(PasswordResetMessage message, CancellationToken ct) =>
        throw new NotSupportedException($"{GetType().Name} cannot deliver password-reset links: implement SendAsync(PasswordResetMessage, CancellationToken).");
}

/// <summary>
/// Writes each message as one JSON file under Mail:OutboxPath (default in Development and Testing only: ./outbox under the
/// content root). The file contains the claim link, so the directory is as sensitive as the tokens it holds (0700, files 0600,
/// swept after 24 hours: see OutboxLocation). Keep it off shared storage, and expect it to be replaced by a real mailer.
/// </summary>
public sealed class FileOutboxClaimMailer(OutboxLocation location) : IClaimMailer
{
    public async Task SendAsync(ClaimInvitationMessage message, CancellationToken ct)
    {
        location.Ensure();

        var body = JsonSerializer.Serialize(new
        {
            to = message.To,
            subject = $"Claim your business record: {message.LegalName}",
            text = $"{message.LegalName} has a record with the City. Use this link to claim it. " +
                   $"It works once and expires {message.ExpiresAt:u}.\n\n{message.Link}\n",
            tenant = message.TenantSlug,
            business_id = message.BusinessId,
            expires_at = message.ExpiresAt,
            queued_at = DateTimeOffset.UtcNow,
        }, new JsonSerializerOptions { WriteIndented = true });

        await using var file = location.CreateMessageFile($"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.json");
        await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body), ct);
    }

    /// <summary>
    /// A reset link as one more JSON file, the same directory, the same modes (0700 directory, 0600 file, created exclusively), the same
    /// sweep. Fields: the seven of a claim message, in the same order, then <c>kind</c> = "password_reset" so a reader can tell the two apart.
    /// The text is the W9 email (docs/design/surface-password-reset.md D): plain text, one link, no business name, no owner address.
    /// ANYONE WHO CAN READ THIS DIRECTORY CAN TAKE OVER THE OWNER'S ACCOUNT: a real mailer is required before real owners get reset links.
    /// </summary>
    public async Task SendAsync(PasswordResetMessage message, CancellationToken ct)
    {
        location.Ensure();

        var expires = message.ExpiresAt.UtcDateTime;
        var contact = (message.SupportEmail, message.SupportPhone) switch
        {
            (null, null) => "",
            ({ } email, null) => $"Questions? Email {email}.\n",
            (null, { } phone) => $"Questions? Call {phone}.\n",
            ({ } email, { } phone) => $"Questions? Email {email}. Call {phone}.\n",
        };
        var text =
            "Hello,\n\n" +
            $"{message.TenantName} sent this message because a password reset was requested for your business account.\n\n" +
            "Use this link to choose a new password:\n\n" +
            $"{message.Link}\n\n" +
            $"The link works once and expires in 1 hour, at {expires.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture)} UTC on {expires.ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)}. " +
            "After you choose a new password, you will be signed out on every device and asked to sign in again.\n\n" +
            "If you did not ask for this, you can ignore this email. Your password stays the same unless you open the link and choose a new one.\n\n" +
            "Do not forward this email. Anyone who has the link can choose a new password for your account.\n\n" +
            contact +
            $"{message.TenantName}\n";

        var body = JsonSerializer.Serialize(new
        {
            to = message.To,
            subject = $"Reset your password for {message.TenantName}",
            text,
            tenant = message.TenantSlug,
            business_id = message.BusinessId,
            expires_at = message.ExpiresAt,
            queued_at = DateTimeOffset.UtcNow,
            kind = "password_reset",
        }, new JsonSerializerOptions { WriteIndented = true });

        await using var file = location.CreateMessageFile($"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.json");
        await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body), ct);
    }
}
