using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace BloonsAgent;

internal sealed record ChatPacket(string nonce, int player, string text, string room, int to, string kind = "message",
    string route = "peer", string? relay = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Funding? funds = null)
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
                p.player is < 1 or > 4 || p.to is < 1 or > 4 || p.player == p.to ||
                p.route is not ("peer" or "team" or "helper" or "cloud") || p.relay is { Length: not 24 }) return null;
            if (p.funds != null && p.kind != "cash") return null;
            return p.kind switch {
                "cash" when p.funds is { amount: >= 1 and <= 100000000, round: >= 1 and <= 10000 } &&
                    p.text is { Length: <= 100 } && (p.text == "" || Valid(p.text)) => p,
                "fulfilled" or "cancelled" when Guid.TryParseExact(p.text, "N", out _) => p,
                "message" when Valid(p.text) => p,
                "ready" or "ready_ack" when p.text is { Length: 25 } && p.text[..24].All(Uri.IsHexDigit)
                    && (p.text[24] is '0' or '1' || p.kind == "ready_ack" && p.text[24] == '?') => p,
                "ack" or "hello" or "welcome" or "probe" or "pong" when p.text == "" => p,
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);
}

internal sealed class NativeChat
{
    public const string HelperCode = "BTD6_ModHelper";
    public static readonly string[] Routes = { "peer", "team", "helper" };
    private readonly Dictionary<int, HashSet<string>> verified = new();
    private readonly Dictionary<int, string> probes = new();
    private readonly Dictionary<int, Dictionary<string, long>> replies = new();
    public string? ProbeId { get; private set; }
    public long Started { get; private set; }

    // On the shared Mod Helper code, claim only our own explicitly tagged envelope.
    private sealed record Envelope(string protocol, ChatPacket packet);
    public static byte[] Wrap(ChatPacket packet) =>
        JsonSerializer.SerializeToUtf8Bytes(new Envelope("bloons-agent/2", packet));
    public static ChatPacket? Unwrap(byte[] bytes)
    {
        if (bytes.Length > ChatPacket.MaxBytes) return null;
        try
        {
            var e = JsonSerializer.Deserialize<Envelope>(bytes);
            return e is { protocol: "bloons-agent/2", packet.route: "helper" } ?
                ChatPacket.Decode(e.packet.Encode()) : null;
        }
        catch (JsonException) { return null; }
    }

    public void Begin(IEnumerable<int> peers, long now)
    {
        ProbeId = Guid.NewGuid().ToString("N");
        Started = now;
        probes.Clear();
        replies.Clear();
        foreach (int peer in peers) probes[peer] = ProbeId;
    }

    public void Prune(int[] peers)
    {
        foreach (var peer in verified.Keys.Except(peers).ToArray()) verified.Remove(peer);
        foreach (var peer in probes.Keys.Except(peers).ToArray()) probes.Remove(peer);
        foreach (var peer in replies.Keys.Except(peers).ToArray()) replies.Remove(peer);
    }

    public bool Confirm(ChatPacket p, long now)
    {
        if (p.kind == "pong")
        {
            if (now - Started > 6000 || probes.GetValueOrDefault(p.player) != p.nonce) return false;
            if (!replies.TryGetValue(p.player, out var times)) replies[p.player] = times = new();
            if (!times.TryAdd(p.route, now - Started)) return false;
        }
        if (p.kind is not ("ack" or "pong" or "ready_ack")) return false;
        if (!verified.TryGetValue(p.player, out var routes)) verified[p.player] = routes = new();
        return routes.Add(p.route) || p.kind == "pong";
    }

    public string[] Verified(int peer) => Routes.Where(r => verified.GetValueOrDefault(peer)?.Contains(r) == true).ToArray();
    public bool CloudVerified(int peer) => verified.GetValueOrDefault(peer)?.Contains("cloud") == true;
    public Dictionary<string, long> ProbeTimes(int peer) =>
        replies.TryGetValue(peer, out var times) ? new(times) : new();
    public string Route(int peer, int attempt) => Verified(peer).Concat(Routes).Distinct().ElementAt(attempt - 1);
    public static bool SameRoom(ChatPacket packet, string room, string? relay) =>
        packet.room == room || (relay != null && packet.relay == relay);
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
    public void Cancel(string nonce, int to) => pending.Remove((nonce, to));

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
