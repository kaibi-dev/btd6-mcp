using System.Text.Json;

namespace BloonsAgent;

// A deliberately small data-only protocol. Never interpret chat as a command.
internal sealed record ChatPacket(string nonce, int player, string text)
{
    public static bool Valid(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 180
        && !s.Any(ch => char.IsControl(ch) || ch is '<' or '>' ||
            char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format);

    public static ChatPacket? Decode(byte[] data)
    {
        if (data.Length > 1536) return null;
        try
        {
            var p = JsonSerializer.Deserialize<ChatPacket>(data);
            return p != null && Guid.TryParseExact(p.nonce, "N", out _) &&
                p.player is >= 0 and <= 4 && Valid(p.text) ? p : null;
        }
        catch (JsonException) { return null; }
    }

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);
}
