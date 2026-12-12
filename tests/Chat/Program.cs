using BloonsAgent;

var original = new ChatPacket(Guid.NewGuid().ToString("N"), 2, "Cover camo by R24 🐒");
var wire = original.Encode();
if (ChatPacket.Decode(wire) != original) throw new Exception("Chat round-trip failed");
var invalid = new[] {
    wire[..^1], new byte[1537], "null"u8.ToArray(), "{}"u8.ToArray(),
    (original with { text = "<size=99>hi" }).Encode(),
    (original with { text = new string('z', 181) }).Encode(),
    (original with { text = "hello\nworld" }).Encode(),
    (original with { text = "\u202e" }).Encode(),
    (original with { player = 6 }).Encode(),
    (original with { nonce = "spoof" }).Encode()
};
foreach (byte[] message in invalid)
    if (ChatPacket.Decode(message) != null) throw new Exception("Malformed chat accepted");
Console.WriteLine($"Chat round-trip and {invalid.Length} rejection checks passed.");
