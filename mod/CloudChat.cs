using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace BloonsAgent;

// Build both values on the client. The Worker gets an opaque routing label,
// never the native lobby code or the AES key. Keep private invite codes private.
internal sealed class RelayCodec : IDisposable
{
    public const int Header = 40, MaxFrame = ChatPacket.MaxBytes + Header;
    public string Label { get; }
    private readonly AesGcm aes;
    private readonly HashSet<string> seen = new();
    private readonly Queue<string> order = new();

    public RelayCodec(string room)
    {
        var material = Rfc2898DeriveBytes.Pbkdf2(room, Encoding.UTF8.GetBytes("BloonsAgent/relay/1"),
            180000, HashAlgorithmName.SHA256, 64);
        Label = Convert.ToHexString(material, 0, 32);
#if NET8_0_OR_GREATER
        aes = new AesGcm(material.AsSpan(32), 16);
#else
        aes = new AesGcm(material.AsSpan(32));
#endif
        CryptographicOperations.ZeroMemory(material);
    }

    public byte[] Seal(ChatPacket p)
    {
        var bytes = (p with { route = "cloud", relay = null }).Encode();
        if (bytes.Length > ChatPacket.MaxBytes) throw new ArgumentException("Oversize packet");
        var frame = new byte[Header + bytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, 0x42414733);
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(4), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        RandomNumberGenerator.Fill(frame.AsSpan(12, 12));
        lock (aes) aes.Encrypt(frame.AsSpan(12, 12), bytes, frame.AsSpan(Header), frame.AsSpan(24, 16), frame.AsSpan(0, 12));
        return frame;
    }

    public ChatPacket? Open(ReadOnlySpan<byte> frame)
    {
        if (frame.Length is <= Header or > MaxFrame || BinaryPrimitives.ReadUInt32BigEndian(frame) != 0x42414733)
            return null;
        var timestamp = BinaryPrimitives.ReadInt64BigEndian(frame[4..]);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (timestamp < now - 120 || timestamp > now + 120) return null;
        var nonce = Convert.ToHexString(frame.Slice(12, 12));
        if (seen.Contains(nonce)) return null;
        var bytes = new byte[frame.Length - Header];
        try
        {
            lock (aes) aes.Decrypt(frame.Slice(12, 12), frame[Header..], frame.Slice(24, 16), bytes, frame[..12]);
        }
        catch (CryptographicException) { return null; }
        seen.Add(nonce);
        order.Enqueue(nonce);
        if (order.Count > 4096) seen.Remove(order.Dequeue());
        var p = ChatPacket.Decode(bytes);
        return p is { route: "cloud", relay: null } && p.kind is not ("hello" or "welcome") ? p : null;
    }
    public void Dispose() => aes.Dispose();
}

// One connection per local private room. All I/O and key derivation stay off
// the game thread. Replacing this instance discards its queues and its key.
internal sealed class CloudChat : IDisposable
{
    internal const string Endpoint = "wss://bloons-private-relay.specinbox.workers.dev/v1";
    private readonly Channel<(ChatPacket packet, long at)> outgoing =
        Channel.CreateBounded<(ChatPacket, long)>(64);
    private readonly Channel<ChatPacket> incoming = Channel.CreateBounded<ChatPacket>(128);
    private readonly CancellationTokenSource stop = new();
    public volatile bool Connected;
    public volatile string? Error;
    public int Sent, Received, Rejected, Connections;
    public object Status => new { connected = Connected, error = Error, sent = Sent, received = Received,
        rejected = Rejected, connections = Connections };

    public CloudChat(string room) => _ = Task.Run(() => Run(room, stop.Token));
    public void Dispose() => stop.Cancel();
    public bool Read(out ChatPacket? p) => incoming.Reader.TryRead(out p);
    public void Send(ChatPacket packet)
    {
        if (!outgoing.Writer.TryWrite((packet, Environment.TickCount64)))
            throw new InvalidOperationException("Relay send queue full");
    }

    private async Task Run(string room, CancellationToken shutdown)
    {
        try
        {
            using var codec = new RelayCodec(room);
            int delay = 1;
            while (!shutdown.IsCancellationRequested)
            {
                using var ws = new ClientWebSocket();
                using var session = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                try
                {
                    ws.Options.SetRequestHeader("X-Bloons-Room", codec.Label);
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                    session.CancelAfter(10000);
                    await ws.ConnectAsync(new Uri(Endpoint), session.Token);
                    session.CancelAfter(Timeout.Infinite);
                    Connected = true;
                    Error = null;
                    Connections++;
                    delay = 1;
                    var send = WriteLoop(ws, codec, session.Token);
                    var read = ReadLoop(ws, codec, session.Token);
                    var ended = await Task.WhenAny(send, read);
                    session.Cancel();
                    ws.Abort();
                    try { await Task.WhenAll(send, read); } catch { /* surface the first failure below */ }
                    await ended;
                    Error = "Closed";
                }
                catch (Exception e)
                {
                    Error = e is WebSocketException w ? w.WebSocketErrorCode.ToString() : e.GetType().Name;
                }
                finally { Connected = false; }
                await Task.Delay(delay * 1000 + System.Random.Shared.Next(250), shutdown);
                delay = Math.Min(30, delay * 2);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception e) { Error = e.GetType().Name; }
    }

    private async Task WriteLoop(ClientWebSocket ws, RelayCodec codec, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var item = await outgoing.Reader.ReadAsync(ct);
            if (Environment.TickCount64 - item.at >= 3000) continue;
            var bytes = codec.Seal(item.packet);
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, ct);
            Sent++;
        }
    }

    private async Task ReadLoop(ClientWebSocket ws, RelayCodec codec, CancellationToken ct)
    {
        var buffer = new byte[RelayCodec.MaxFrame];
        while (!ct.IsCancellationRequested)
        {
            int count = 0;
            WebSocketReceiveResult part;
            do
            {
                if (count == buffer.Length) throw new InvalidDataException("Oversize frame");
                part = await ws.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), ct);
                if (part.MessageType != WebSocketMessageType.Binary) return;
                count += part.Count;
            } while (!part.EndOfMessage);
            var packet = codec.Open(buffer.AsSpan(0, count));
            if (packet == null || !incoming.Writer.TryWrite(packet)) Rejected++;
            else Received++;
        }
    }
}
