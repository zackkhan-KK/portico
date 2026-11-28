// What the server does with the rest of a body it has just refused (PILOT-READINESS gap 27).
//
// A post that is too large is answered 413 from its headers, before a byte of the body is used. But the browser is still sending, and the server's receive buffer holds what has
// already arrived. If the server then closes the connection with that unread data, the operating system answers the client with a RESET, and the reset can overtake the 413: the
// registrant sees "connection reset" and nothing else. (Measured: ECONNRESET with zero response bytes read, in a fraction of runs and in 43 of 80 under load.)
//
// So after the 413 has been sent, the server READS AND THROWS AWAY what is still arriving, and only then lets the connection go. Bounded, on purpose (a drain is a hold on the server):
//   * never more than `bound` bytes (twice the limit the guard enforces: the post cap is 56 MB, so 112 MB): a body that DECLARES more than that is not read at all, and the connection
//     closes as it always did (the registrant who sends 500 MB gets the old behaviour);
//   * never longer than the request's own body deadline (Intake:BodyDeadlineSeconds), which still ends a body sent a byte at a time, and Kestrel's minimum data rate still applies
//     to the reads;
//   * nothing is kept: bytes are read into one small buffer and dropped;
//   * a read that fails (the client left, the server's own limit tripped) ends the drain quietly: it is an outcome, never an exception.
// It does not run for a request that sent `Expect: 100-continue` (the client is waiting for permission and has not sent the body: there is nothing to drain), and it cannot run for a
// body whose limit tripped in the middle of a read (the framework has already closed that read; those are the chunked bodies with no declared length).
using Microsoft.AspNetCore.Http.Features;

namespace Portico.Api.Web;

public enum DrainOutcome { Drained, OverTheBound, TimedOut, Failed }

public static class BodyDrain
{
    private const int BufferBytes = 64 * 1024;

    /// <summary>Reads <paramref name="body"/> to its end and discards it. See the file header for the bounds. Never throws for a body problem or a cancelled request.</summary>
    public static async Task<DrainOutcome> DrainAsync(Stream body, long? declared, long bound, TimeSpan budget, CancellationToken ct = default)
    {
        if (declared is { } d && d > bound) return DrainOutcome.OverTheBound;           // nothing is read: a body this large is not worth holding the connection for
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        var buffer = new byte[BufferBytes];
        long total = 0;
        try
        {
            int read;
            while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
            {
                total += read;
                if (total > bound) return DrainOutcome.OverTheBound;
            }
            return DrainOutcome.Drained;
        }
        catch (OperationCanceledException) { return ct.IsCancellationRequested ? DrainOutcome.Failed : DrainOutcome.TimedOut; }
        catch (Exception e) when (e is IOException or BadHttpRequestException or ObjectDisposedException or InvalidOperationException) { return DrainOutcome.Failed; }
    }

    /// <summary>
    /// Drains the request in <paramref name="context"/> after its 413 has been sent. Raises the server's limit for THIS read to the bound (it is the limit that would trip the read
    /// and turn it into the very reset this is meant to avoid), then drains what the client declared. Quiet whatever happens.
    /// </summary>
    public static async Task AfterAnswerAsync(HttpContext context, long? declared, long bound, Stream? rawBody, DateTime? deadlineUtc)
    {
        try
        {
            if (rawBody is null) return;
            if (context.Request.Headers.Expect.ToString().Contains("100-continue", StringComparison.OrdinalIgnoreCase)) return;       // the body was never sent
            var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is null || feature.IsReadOnly) return;                                                                        // the read already started and its limit tripped
            feature.MaxRequestBodySize = bound;
            var budget = deadlineUtc is { } until ? until - DateTime.UtcNow : TimeSpan.FromSeconds(PublicIntakePipeline.DefaultBodyDeadlineSeconds);
            if (budget <= TimeSpan.Zero) return;
            await DrainAsync(rawBody, declared, bound, budget, context.RequestAborted);
        }
        catch (Exception) { /* the answer has gone out; whatever happens to the rest is not the registrant's problem */ }
    }
}
