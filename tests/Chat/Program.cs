using BloonsAgent;
using System.Text.Json;

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
}

var room = ChatPacket.Room("match", "example");
var lobby = ChatPacket.Room("lobby", "example");
Check(room != lobby, "Different stages");
var original = new ChatPacket(Guid.NewGuid().ToString("N"), 2, "Cover camo by R24 🐒", room, 1);
var wire = original.Encode();
Check(ChatPacket.Decode(wire) == original, "Chat round-trip");
var invalid = new[] {
    wire[..^1], new byte[1537], "null"u8.ToArray(), "{}"u8.ToArray(),
    (original with { text = "<size=99>hi" }).Encode(),
    (original with { text = new string('z', 181) }).Encode(),
    (original with { text = "hello\nworld" }).Encode(),
    (original with { text = "\u202e" }).Encode(),
    (original with { player = 6 }).Encode(),
    (original with { kind = "ack" }).Encode(),
    (original with { kind = "unknown" }).Encode(),
    (original with { room = "" }).Encode(),
    (original with { to = 2 }).Encode(),
    (original with { nonce = "spoof" }).Encode()
};
foreach (var message in invalid) Check(ChatPacket.Decode(message) == null, "Rejected malformed chat");

var sender = new Delivery();
var receiver = new Delivery();
var attempts = new List<(int peer, int attempt)>();
var expired = new List<int>();
int visible = 0;
sender.Start(original, 0);
sender.Start(original with { to = 3 }, 0);
var ack = new ChatPacket(original.nonce, 1, "", room, 2, "ack");
Check(!sender.Acknowledge(ack with { room = lobby }) && !sender.Acknowledge(ack with { player = 4 })
    && !sender.Acknowledge(ack with { to = 3 }), "Foreign acknowledgements");
foreach (var t in new[] { 0, 5, 1999, 2000, 5000, 10999, 11000, 12000 })
{
    sender.Tick(t, (p, n) => {
        attempts.Add((p.to, n));
        if (p.to == 3) return;
        if (receiver.First(ChatPacket.Decode(p.Encode())!)) visible++;
        if (n >= 2) Check(sender.Acknowledge(ChatPacket.Decode(ack.Encode())!), "Retry acknowledgement");
    }, p => expired.Add(p.to));
}
Check(visible == 1 && attempts.Count == 5 && expired.SequenceEqual(new[] { 3 }) &&
    !sender.Queue.Any() && !sender.Acknowledge(ack), "Delivery, deduplication and expiry");

static Timeline Plan(string steps) => new(JsonSerializer.Deserialize<JsonElement>(steps), 5, 90);
var plan = Plan("""
    [{"op":"ability","id":17,"round":90,"frame":10,"bloon":"Ddt"},
     {"op":"aim","id":3,"points":[{"x":2,"y":-3}],"delay":4},
     {"op":"upgrade","id":5,"path":0,"round":98,"cash":3000}]
    """);
var ran = new List<string>();
void Tick(int t, int round, int frame, bool ready = true) =>
    plan.Tick(t, round, frame, true, s => !s.ready || ready, s => ran.Add(s.op));
Tick(10,90,5);
Tick(15,90,10,false);
Check(ran.Count == 0 && plan.Next?.bloon == "Ddt", "Wait for readiness");
Tick(16,90,11);
Tick(19,90,14);
Check(ran.Count == 1, "Delay");
Tick(20,90,15);
Tick(100,97,50);
Check(plan.Next?.cash == 3000, "Future round");
Tick(110,98,2);
Tick(111,98,3);
Check(plan.State == "submitted" && ran.SequenceEqual(new[] {"ability","aim","upgrade"}), "Ordered submission");
plan = Plan("""[{"op":"ability","id":5,"timeout":2}]""");
Tick(10,90,5,false);
Tick(13,90,8);
Check(plan.State == "timeout", "Timeout");
plan = Plan("""[{"op":"start","round":90}]""");
Tick(15,91,1);
Check(plan.State == "missed_round", "Round missed");
plan = Plan("""[{"op":"start"}]""");
plan.Stop("cancelled");
Tick(20,90,9);
Check(ran.Count == 3 && plan.Index == 0, "Cancellation");
foreach (var bad in new[] { "[]", """[{"op":"restart"}]""", """[{"op":"start","round":89}]""",
    """[{"op":"start"},{"op":"ability","id":5,"frame":2}]""",
    """[{"op":"aim","id":1,"points":[]}]""", """[{"op":"upgrade","id":1,"path":5}]""" })
{
    try { Plan(bad); throw new Exception("Invalid plan accepted"); }
    catch (ArgumentException) { }
}
Console.WriteLine("Chat codec, two-peer retry simulation, receipt isolation, expiry and micro timeline passed.");
