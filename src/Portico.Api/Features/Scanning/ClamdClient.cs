// The clamd client. ONE implementation, INSTREAM over TCP (host:port, the default) or a unix socket, so the same code
// runs against a local clamd and the Compose sidecar; only the endpoint setting differs (Scanner:Clamd:Endpoint).
//
// FAIL CLOSED. The only way to get ScanVerdict.Clean is a reply that is exactly "...: OK". Unreachable, a refused
// connection, a timeout, a reset, a stream longer than clamd's StreamMaxLength, a size-exceeded reply, an error
// reply, an empty reply, a reply nobody expected: every one is ScanVerdict.Failed, and a Failed scan leaves the
// document pending with its download blocked. Nothing in this file defaults to clean.
//
// The attachment size cap (AttachmentRules.HardMaxBytes, 10 MB) must equal clamd's StreamMaxLength, so a file the
// application accepts is never one clamd will cut off. A stream longer than the limit configured here is refused
// before a byte is sent; a size-exceeded reply from the daemon is a failure, not a verdict.
using System.Net.Sockets;
using System.Text;

namespace Portico.Api.Features.Scanning;

public enum ScanVerdict { Clean, Infected, Failed }

/// <param name="Detail">What clamd said or why the scan failed. Stored in the audit row; never shown to a visitor.</param>
public sealed record ScanResult(ScanVerdict Verdict, string Detail);

public sealed record ClamdEndpoint(string? Host, int Port, string? UnixSocket, TimeSpan Timeout, long StreamMaxLength)
{
    /// <summary>"tcp://host:port", "host:port" or "unix:///path/to/socket". Anything else fails at startup.</summary>
    public static ClamdEndpoint Parse(string text, TimeSpan timeout, long streamMaxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Scanner:Clamd:Endpoint is empty.");
        text = text.Trim();

        if (text.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            var path = text["unix://".Length..];
            if (path.Length == 0) throw new InvalidOperationException("Scanner:Clamd:Endpoint names a unix socket with no path.");
            return new ClamdEndpoint(null, 0, path, timeout, streamMaxLength);
        }

        var hostPort = text.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) ? text["tcp://".Length..] : text;
        var colon = hostPort.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(hostPort[(colon + 1)..], out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException($"Scanner:Clamd:Endpoint '{text}' is not tcp://host:port or unix:///path.");
        return new ClamdEndpoint(hostPort[..colon], port, null, timeout, streamMaxLength);
    }
}

/// <summary>Holds the endpoint so a test (or a config reload) can point the client elsewhere.</summary>
public sealed class ClamdEndpointProvider(ClamdEndpoint initial)
{
    public ClamdEndpoint Current { get; set; } = initial;
}

public sealed class ClamdClient(ClamdEndpointProvider provider)
{
    private const int ChunkSize = 32 * 1024;
    private const int MaxReplyBytes = 2048;

    /// <summary>
    /// Streams the content to clamd. Never throws for a scan problem (that is a Failed result); an
    /// OperationCanceledException caused by the CALLER's token still propagates.
    /// </summary>
    public async Task<ScanResult> ScanAsync(Stream content, CancellationToken ct)
    {
        var endpoint = provider.Current;

        if (content.CanSeek && content.Length > endpoint.StreamMaxLength)
            return new ScanResult(ScanVerdict.Failed, $"size_exceeded: {content.Length} bytes is over the {endpoint.StreamMaxLength} byte scan limit");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(endpoint.Timeout);
        try
        {
            using var socket = await ConnectAsync(endpoint, timeout.Token);
            await using var stream = new NetworkStream(socket, ownsSocket: false);

            await stream.WriteAsync(Encoding.ASCII.GetBytes("zINSTREAM\0"), timeout.Token);

            var buffer = new byte[ChunkSize];
            var lengthPrefix = new byte[4];
            long sent = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, timeout.Token)) > 0)
            {
                sent += read;
                if (sent > endpoint.StreamMaxLength)
                    return new ScanResult(ScanVerdict.Failed, $"size_exceeded: the stream is over the {endpoint.StreamMaxLength} byte scan limit");
                lengthPrefix[0] = (byte)(read >> 24); lengthPrefix[1] = (byte)(read >> 16); lengthPrefix[2] = (byte)(read >> 8); lengthPrefix[3] = (byte)read;
                await stream.WriteAsync(lengthPrefix, timeout.Token);
                await stream.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            await stream.WriteAsync(new byte[4], timeout.Token);          // the zero-length chunk ends the stream
            await stream.FlushAsync(timeout.Token);

            return Interpret(await ReadReplyAsync(stream, timeout.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ScanResult(ScanVerdict.Failed, $"timeout: no answer from clamd within {endpoint.Timeout.TotalSeconds:0.#} s");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Anything else that goes wrong (a socket, a reset, a file that cannot be read, a bug) is "no verdict", never an exception that
            // escapes and never a clean result. Only the CALLER's own cancel, handled above, passes through.
            return new ScanResult(ScanVerdict.Failed, $"unreachable: {e.GetType().Name}: {e.Message}");
        }
    }

    private static async Task<Socket> ConnectAsync(ClamdEndpoint endpoint, CancellationToken ct)
    {
        Socket socket;
        if (endpoint.UnixSocket is { } path)
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct); }
            catch { socket.Dispose(); throw; }
        }
        else
        {
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try { await socket.ConnectAsync(endpoint.Host!, endpoint.Port, ct); }
            catch { socket.Dispose(); throw; }
        }
        return socket;
    }

    private static async Task<string> ReadReplyAsync(Stream stream, CancellationToken ct)
    {
        var reply = new List<byte>();
        var one = new byte[1];
        while (reply.Count < MaxReplyBytes && await stream.ReadAsync(one, ct) == 1)
        {
            if (one[0] is 0 or (byte)'\n') break;
            reply.Add(one[0]);
        }
        return Encoding.ASCII.GetString(reply.ToArray()).Trim();
    }

    /// <summary>Only "...OK" is clean; FOUND is infected; everything else, including silence, is a failure.</summary>
    public static ScanResult Interpret(string reply)
    {
        if (reply.Length == 0) return new ScanResult(ScanVerdict.Failed, "empty_reply: clamd closed the connection without an answer");
        if (reply.EndsWith(" FOUND", StringComparison.Ordinal))
            return new ScanResult(ScanVerdict.Infected, reply);
        if (reply.Contains("size limit exceeded", StringComparison.OrdinalIgnoreCase))
            return new ScanResult(ScanVerdict.Failed, "size_exceeded: " + reply);
        if (reply.Contains("FOUND", StringComparison.Ordinal))
            return new ScanResult(ScanVerdict.Infected, reply);          // never "clean" while the word is anywhere in it
        // The answer to INSTREAM is "stream: OK" and nothing else. A bare "OK", another name before the colon, or text after it is not that answer.
        if (reply == "stream: OK")
            return new ScanResult(ScanVerdict.Clean, reply);
        return new ScanResult(ScanVerdict.Failed, "unexpected_reply: " + reply);
    }
}
