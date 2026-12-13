namespace BloonsAgent;

internal sealed record Funding(int amount, int round);

// A notice targets one donor. Only a local command may spend money. The
// requester's explicit resolution is independent of native credit notifications.
internal sealed class CashLedger
{
    internal sealed record Entry(string requestId, int from, int donor, int amount, int round, string purpose)
    {
        public string status { get; set; } = "open";
        public string receipt { get; set; } = "received";
        public int? submittedAmount { get; set; }
        internal long created;
        internal string? closing;
    }
    private readonly List<Entry> items = new();
    public void Invalidate()
    {
        foreach (var e in items)
            if (e.status == "open") e.status = "rewound";
    }
    private readonly HashSet<(string id, int from)> closed = new();
    private readonly Queue<(string id, int from)> order = new();
    private void Expire(long now)
    {
        foreach (var e in items)
            if (e.status == "open" && now - e.created >= 120000) e.status = "expired";
    }

    internal void Disconnect(int self, int[] peers)
    {
        foreach (var e in items)
            if (e.status == "open" && !peers.Contains(e.from == self ? e.donor : e.from))
                e.status = "disconnected";
    }

    internal Entry[] Snapshot(long now)
    {
        Expire(now);
        return items.Select(e => e with { }).ToArray();
    }

    internal Entry? Apply(ChatPacket p, bool local, long now)
    {
        if (p.kind == "cash")
        {
            if (closed.Contains((p.nonce, p.player)) || items.Any(i => i.requestId == p.nonce)) return null;
            var entry = new Entry(p.nonce, p.player, p.to, p.funds!.amount, p.funds.round, p.text) {
                receipt = local ? "pending" : "received", created = now };
            items.Add(entry);
            if (items.Count > 32) items.RemoveAt(0);
            return entry;
        }
        if (p.kind is not ("fulfilled" or "cancelled")) return null;
        // A close may overtake the original notice on a different route.
        if (!closed.Add((p.text, p.player))) return null;
        order.Enqueue((p.text, p.player));
        if (order.Count > 256) closed.Remove(order.Dequeue());
        var e = items.Find(i => i.requestId == p.text && i.from == p.player && i.donor == p.to);
        if (e == null) return null;
        e.status = p.kind;
        e.closing = p.nonce;
        if (local) e.receipt = "pending";
        return e;
    }

    internal Entry? Receipt(string nonce, int peer, string result)
    {
        var e = items.Find(i => (i.closing ?? i.requestId) == nonce && i.donor == peer);
        if (e != null) e.receipt = result;
        return e;
    }

    internal Entry Reserve(string id, int donor, int to, int amount, long now)
    {
        Expire(now);
        var e = items.Find(i => i.requestId == id && i.donor == donor && i.from == to);
        if (e == null || e.status != "open" || e.submittedAmount.HasValue || amount < 1 || amount > e.amount)
            throw new InvalidOperationException("Unknown, closed, expired, already attempted or mismatched cash request");
        // A bridge exception may occur after submission. Never retry automatically.
        e.submittedAmount = amount;
        return e;
    }
}
