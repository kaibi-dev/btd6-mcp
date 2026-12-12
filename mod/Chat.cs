using System.Collections.Concurrent;
using Il2CppNinjaKiwi.NKMulti;

namespace BloonsAgent;

public sealed partial class Agent
{
    private const string Channel = "BloonsAgent1";
    private sealed record Line(long seq, ChatPacket message, bool local);
    private readonly ConcurrentQueue<ChatPacket> incoming = new();
    private readonly Queue<Line> transcript = new();
    private long chatSeq, lastSend;
    private bool expanded = true;

    private void ClearChat()
    {
        transcript.Clear();
        incoming.Clear();
        lastSend = 0;
    }

    public override bool ActOnMessage(Message message)
    {
        if (message.code != Channel) return false;
        if (message.bytes != null && message.bytes.Length <= 1536 && incoming.Count < 32 &&
            ChatPacket.Decode((byte[])message.bytes) is { } packet) incoming.Enqueue(packet);
        return true;
    }

    private void Append(ChatPacket packet, bool local)
    {
        if (transcript.Any(x => x.message.nonce == packet.nonce)) return;
        transcript.Enqueue(new(++chatSeq, packet, local));
        if (transcript.Count > 100) transcript.Dequeue();
        Emit("chat", chatSeq);
    }

    private void DrainChat()
    {
        if (!incoming.TryDequeue(out var packet)) return;
        if (Ready && I.IsCoop && !Game.instance.IsInPublicCoop()) Append(packet, false);
    }

    private object SendChat(JsonElement j)
    {
        Require(I.IsCoop && I.IsCoOpReady(), "Requires a private online co-op match");
        var text = Arg(j, "text").Trim();
        Require(ChatPacket.Valid(text), "Use 1–180 printable characters without angle brackets");
        var net = I.coopGame.TryCast<Il2CppAssets.Scripts.Unity.Network.Btd6CoopGameNetworked>()?.Connection?.Connection?.NKGI ?? Game.instance.GetNkGI();
        Require(net != null && net.IsConnected, "Relay disconnected");
        long now = Environment.TickCount64;
        Require(now - lastSend >= 1000, "Wait a second between messages");
        var packet = new ChatPacket(Guid.NewGuid().ToString("N"), I.coopGame.OwnPlayerNumber, text);
        var bytes = packet.Encode();
        net!.SendMessage(new Message(Channel, bytes));
        lastSend = now;
        Append(packet, true);
        return new { submitted = "chat_send", chatSeq };
    }

    private object ReadChat(JsonElement j)
    {
        long after = j.TryGetProperty("after", out var cursor) ? cursor.GetInt64() : 0;
        return new { match, chatSeq, messages = transcript.Where(x => x.seq > after).ToArray() };
    }

    public override void OnGUI()
    {
        if (transcript.Count == 0 || !Ready || !I.IsCoop) return;
        float y = Screen.height * .19f;
        if (GUI.Button(new Rect(14, y, 170, 26), $"Agent chat  {chatSeq}  {(expanded ? "−" : "+")}"))
            expanded = !expanded;
        if (!expanded) return;
        var lines = transcript.TakeLast(4).ToArray();
        float width = Math.Min(Screen.width * .55f, 460);
        foreach (var line in lines)
        {
            y += 28;
            var msg = line.message;
            string label = (line.local ? "You" : $"P{msg.player}") + "   " + msg.text;
            var style = GUI.skin.label;
            int columns = Math.Max(12, (int)((width - 20) / 10));
            label = string.Join("\n", label.Chunk(columns).Select(row => new string(row)));
            float height = 18 * (1 + label.Count(c => c == '\n')) + 14;
            GUI.Box(new Rect(14, y, width, height), "");
            GUI.Label(new Rect(24, y + 5, width - 20, height - 8), label, style);
            y += height - 25;
        }
    }
}
