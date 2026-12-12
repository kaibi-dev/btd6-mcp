namespace BloonsAgent;

// A peer must answer a current challenge about the same settings. Neither
// receiving chat nor a one-way declaration can enable the guarded start.
internal sealed class Readiness
{
    public const int FreshMs = 12000, LeaseMs = 120000;
    internal sealed record Reply(bool? ready, long at);
    private readonly Dictionary<int, Reply> replies = new();
    private readonly Dictionary<int, Reply> declarations = new();
    private readonly Dictionary<int, (string nonce, long at)> pending = new();
    private long declared, next;
    private int attempt;
    private bool? local;
    internal string Scope { get; private set; } = "";
    internal int Mismatches { get; private set; }

    internal bool Sync(string scope)
    {
        if (scope == Scope) return false;
        Scope = scope;
        local = null;
        replies.Clear();
        declarations.Clear();
        pending.Clear();
        Mismatches = 0;
        return true;
    }

    internal void Declare(bool value, long now)
    {
        local = value;
        declared = now;
        next = attempt = 0;
        replies.Clear();
        pending.Clear();
    }

    internal Reply? Status(int self, int player, long now)
    {
        if (self == player)
            return local.HasValue && now - declared < LeaseMs ? new(local, declared) : null;
        var reply = replies.GetValueOrDefault(player);
        return reply != null && now - reply.at < FreshMs ? reply : null;
    }

    internal bool All(int self, int[] peers, long now) => Scope != "" && peers.Length > 0 &&
        Status(self, self, now)?.ready == true && peers.All(p => Status(self, p, now)?.ready == true);

    // One-way observations are visible before this client declares. They
    // cannot satisfy All(), which always requires a round trip.
    internal bool? Declared(int self, int player, long now)
    {
        if (self == player) return Status(self, self, now)?.ready;
        return declarations.TryGetValue(player, out var d) && now - d.at < FreshMs ? d.ready : null;
    }

    internal void Poll(int self, int[] peers, string room, long now, Action<ChatPacket,int> send)
    {
        if (Scope == "" || now < next || Status(self, self, now) == null) return;
        next = now + 3000;
        foreach (int peer in peers)
        {
            var nonce = Guid.NewGuid().ToString("N");
            pending[peer] = (nonce, now);
            var p = new ChatPacket(nonce, self, Scope + (local == true ? "1" : "0"), room, peer, "ready");
            send(p, Status(self, peer, now) == null ? attempt % 3 + 1 : 1);
        }
        attempt++;
    }

    internal bool Receive(ChatPacket p, int self, long now, Action<ChatPacket> reply)
    {
        if (Scope == "" || p.to != self || p.text[..24] != Scope)
        {
            Mismatches++;
            return false;
        }
        if (p.kind == "ready")
        {
            bool withdrawal = p.text[24] == '0' && Declared(self, p.player, now) != false;
            declarations[p.player] = new(p.text[24] == '1', now);
            // Invalidate even an unanswered challenge. A positive reply sent
            // before the withdrawal might still be in flight.
            if (withdrawal)
            {
                replies.Remove(p.player);
                pending.Remove(p.player);
            }
            var value = Status(self, self, now)?.ready switch { true => "1", false => "0", _ => "?" };
            reply(new(p.nonce, self, Scope + value, p.room, p.player, "ready_ack", p.route));
            return false;
        }
        if (p.kind != "ready_ack" || !pending.TryGetValue(p.player, out var sent) ||
            sent.nonce != p.nonce || now - sent.at >= 3000) return false;
        pending.Remove(p.player);
        replies[p.player] = new(p.text[24] switch { '1' => true, '0' => false, _ => null }, now);
        declarations[p.player] = replies[p.player];
        return true;
    }
}
