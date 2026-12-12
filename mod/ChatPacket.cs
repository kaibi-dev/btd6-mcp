using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace BloonsAgent;

internal sealed record ChatPacket(string nonce, int player, string text, string room, int to, string kind = "message")
{
    public const int MaxBytes = 1536;
    public static bool Valid(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 180
        && !s.Any(ch => char.IsControl(ch) || ch is '<' or '>' ||
            char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format);

    public static string Room(string stage, string lobby) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"bloons-agent/2/{stage}/{lobby}")))[..24];

    public static ChatPacket? Decode(byte[] data)
    {
        if (data.Length > MaxBytes) return null;
        try
        {
            var p = JsonSerializer.Deserialize<ChatPacket>(data);
            if (p == null || !Guid.TryParseExact(p.nonce, "N", out _) || p.room?.Length != 24 ||
                p.player is < 1 or > 4 || p.to is < 1 or > 4 || p.player == p.to) return null;
            return p.kind switch {
                "message" when Valid(p.text) => p,
                "ack" or "hello" or "welcome" when p.text == "" => p,
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);
}

// Owns retries and deduplication. One logical chat line can have several transport attempts.
internal sealed class Delivery
{
    internal sealed record Pending(ChatPacket Packet, long Started, int Attempt);
    private readonly Dictionary<(string, int), Pending> pending = new();
    private readonly HashSet<(string, int)> seen = new();
    private readonly Queue<(string, int)> order = new();
    private static readonly int[] Delays = { 0, 2000, 5000, 11000 };

    public IEnumerable<Pending> Queue => pending.Values;

    public void Start(ChatPacket packet, long now) =>
        pending.Add((packet.nonce, packet.to), new(packet, now, 0));

    public bool Acknowledge(ChatPacket ack) => ack.kind == "ack" &&
        pending.TryGetValue((ack.nonce, ack.player), out var item) &&
        item.Packet.room == ack.room && item.Packet.player == ack.to &&
        pending.Remove((ack.nonce, ack.player));

    public bool First(ChatPacket packet)
    {
        var key = (packet.nonce, packet.player);
        if (!seen.Add(key)) return false;
        order.Enqueue(key);
        if (order.Count > 1024) seen.Remove(order.Dequeue());
        return true;
    }

    public void Tick(long now, Action<ChatPacket,int> send, Action<ChatPacket> expire)
    {
        foreach (var (key, item) in pending.ToArray())
        {
            if (now - item.Started < Delays[item.Attempt]) continue;
            if (item.Attempt == Delays.Length - 1)
            {
                pending.Remove(key);
                expire(item.Packet);
                continue;
            }
            pending[key] = item with { Attempt = item.Attempt + 1 };
            send(item.Packet, item.Attempt + 1);
        }
    }
}
