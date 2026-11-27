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

/// <summary>What a mailer does with a message, in words a page may use: it never says an email went out unless a mailer that sends one is registered.</summary>
public enum ClaimDelivery { Unknown, Outbox, Email }

public interface IClaimMailer
{
    /// <summary>How this mailer delivers. Unknown unless it says (so a page claims nothing it cannot know).</summary>
    ClaimDelivery Delivery => ClaimDelivery.Unknown;

    /// <summary>Delivers the message or throws. A throw fails the request, so no invitation is reported as sent that was not queued.</summary>
    Task SendAsync(ClaimInvitationMessage message, CancellationToken ct);
}

/// <summary>
/// Writes each message as one JSON file under Mail:OutboxPath (default in Development and Testing only: ./outbox under the
/// content root). The file contains the claim link, so the directory is as sensitive as the tokens it holds (0700, files 0600,
/// swept after 24 hours: see OutboxLocation). Keep it off shared storage, and expect it to be replaced by a real mailer.
/// </summary>
public sealed class FileOutboxClaimMailer(OutboxLocation location) : IClaimMailer
{
    /// <summary>It writes a file. Nothing is emailed: whoever reads the outbox passes the link on.</summary>
    public ClaimDelivery Delivery => ClaimDelivery.Outbox;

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
}
