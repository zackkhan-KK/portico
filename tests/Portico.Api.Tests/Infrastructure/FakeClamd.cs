// A clamd stand-in on a local TCP port, speaking just enough of the protocol: it reads "zINSTREAM\0" and the
// length-prefixed chunks up to the zero-length terminator, records what it received, then answers as configured.
// There is no local ClamAV on this machine (no clamd, clamdscan or freshclam), so the scanner's fail-closed behaviour is
// proved against this, and the real daemon is a deployment check (docs: Scanner:Clamd:Endpoint).
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Portico.Api.Tests.Infrastructure;

public sealed class FakeClamd : IDisposable
{
    public enum Mode { Reply, Hang, CloseWithoutReply, ReadThenReset }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public Mode Behaviour { get; set; } = Mode.Reply;
    /// <summary>What to answer, without the trailing NUL.</summary>
    public string ReplyText { get; set; } = "stream: OK";
    /// <summary>How long to wait after the stream ends before answering: widens the window in which concurrent scans overlap.</summary>
    public TimeSpan ReplyDelay { get; set; } = TimeSpan.Zero;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Endpoint => $"tcp://127.0.0.1:{Port}";

    /// <summary>A stream longer than this (per connection) is never answered: one document hangs the daemon while the others scan fine.</summary>
    public long HangIfStreamOver { get; set; } = long.MaxValue;
    /// <summary>While set and not completed, a reply waits at the gate (after the whole stream arrived): a latch, so a test decides WHEN scans overlap instead of sleeping for it.</summary>
    public TaskCompletionSource? ReplyGate { get; set; }
    /// <summary>How many connections have sent their whole stream and are waiting at the gate.</summary>
    public int AtGate;
    public int Connections;
    public string? Command;
    public long PayloadBytes;
    /// <summary>The bytes of the last stream that arrived whole (up to the terminator): what the daemon was actually asked to scan.</summary>
    public volatile byte[]? LastPayload;
    /// <summary>When set, the answer is chosen from the bytes of THIS stream (so a test can answer the canaries one way and ordinary documents another, or change its mind between passes); ReplyText otherwise.</summary>
    public volatile Func<byte[], string>? ReplyFor;
    /// <summary>Every payload that arrived whole, in order of arrival (a test reads what the daemon was asked to scan).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<byte[]> Payloads { get; } = new();
    public int Chunks;
    public bool SawTerminator;
    public int MaxChunk;

    public FakeClamd()
    {
        _listener.Start();
        _loop = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref Connections);
                _ = Task.Run(() => Serve(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var command = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one, _stop.Token) == 1)
            {
                if (one[0] == 0) break;
                command.Add(one[0]);
            }
            Command = Encoding.ASCII.GetString(command.ToArray());

            long received = 0;
            var len = new byte[4];
            var payload = new MemoryStream();
            byte[] thisPayload = [];
            while (true)
            {
                if (!await ReadExactly(stream, len)) return;
                var size = (len[0] << 24) | (len[1] << 16) | (len[2] << 8) | len[3];
                if (size == 0) { SawTerminator = true; thisPayload = payload.ToArray(); LastPayload = thisPayload; Payloads.Enqueue(thisPayload); break; }
                var chunk = new byte[size];
                if (!await ReadExactly(stream, chunk)) return;
                payload.Write(chunk);
                received += size;
                Interlocked.Add(ref PayloadBytes, size);
                Interlocked.Increment(ref Chunks);
                MaxChunk = Math.Max(MaxChunk, size);
            }

            if (received > HangIfStreamOver) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
            var gate = ReplyGate;
            if (gate is not null) { Interlocked.Increment(ref AtGate); await gate.Task.WaitAsync(_stop.Token); }

            switch (Behaviour)
            {
                case Mode.Reply:
                    if (ReplyDelay > TimeSpan.Zero) await Task.Delay(ReplyDelay, _stop.Token);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes((ReplyFor is { } reply ? reply(thisPayload) : ReplyText) + "\0"), _stop.Token);
                    break;
                case Mode.Hang:
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                    break;
                case Mode.CloseWithoutReply:
                    break;
                case Mode.ReadThenReset:
                    client.Client.LingerState = new LingerOption(true, 0);
                    break;
            }
        }
        catch (Exception) { /* the client went away: not the fake's problem */ }
    }

    private async Task<bool> ReadExactly(NetworkStream s, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read), _stop.Token);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>A loopback port nothing listens on: connecting is refused.</summary>
    public static string ClosedEndpoint()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return $"tcp://127.0.0.1:{port}";
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try { _loop.Wait(1000); } catch (AggregateException) { }
        _stop.Dispose();
    }
}
