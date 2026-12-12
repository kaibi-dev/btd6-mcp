using System.Collections.Concurrent;
using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Network;
using Il2CppAssets.Scripts.Unity.UI_New.Coop;
using Il2CppAssets.Scripts.Unity.UI_New.InGame.EmotesMenu;
using Il2CppNinjaKiwi.NKMulti;

namespace BloonsAgent;

public sealed partial class Agent
{
    private const string Channel = "BAG2";
    private sealed record Room(string token, string key, int self, int[] peers, NKMultiGameInterface? net);
    private sealed record Line(long seq, ChatPacket message, bool local, int[] recipients)
    {
        public HashSet<int> confirmed { get; } = new();
        public HashSet<int> unconfirmed { get; } = new();
        public string status => !local ? "received" : confirmed.Count == recipients.Length ?
            "delivered" : unconfirmed.Count > 0 ? "unconfirmed" : "pending";
    }
    private static Agent? activeAgent;
    private readonly ConcurrentQueue<ChatPacket> incoming = new();
    private readonly Queue<Line> transcript = new();
    private readonly SteamChat steam = new();
    private readonly Dictionary<int, (ChatPacket hello, long next, int count)> handshakes = new();
    private Delivery delivery = new();
    private long chatSeq, lastSend, nextChatPoll;
    private bool expanded = true;
    private string board = "";
    private string? boardError;
    private static readonly string Boards = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "BloonsAgent", "Boards");

    private void Log(string kind, object? data = null)
    {
        if (board.Length == 0) return;
        try {
            var entry = new { at = DateTimeOffset.UtcNow, room = board, kind, seq = chatSeq,
                round = Ready && board == match ? B.GetCurrentRound() + 1 : (int?)null, data };
            Directory.CreateDirectory(Boards);
            File.AppendAllText(Path.Combine(Boards, board + ".jsonl"), JsonSerializer.Serialize(entry) + "\n");
        }
        catch (Exception ex)
        {
            if (boardError == null) LoggerInstance.Warning("Messageboard write failed: " + ex.GetType().Name);
            boardError = ex.GetType().Name;
        }
    }

    private void ClearChat()
    {
        foreach (var item in delivery.Queue) Log("cancelled", new { item.Packet.nonce, item.Packet.to });
        Log("closed");
        board = "";
        boardError = null;
        delivery = new Delivery();
        handshakes.Clear();
        steam.Clear();
        transcript.Clear();
        incoming.Clear();
        lastSend = lastEmote = 0;
        nextChatPoll = 0;
    }

    private Room? CurrentRoom()
    {
        if (Game.instance == null || Game.instance.IsInPublicCoop()) return null;
        if (Ready)
        {
            if (match.Length == 0 || !I.IsCoop || I.coopGame == null) return null;
            var game = I.coopGame.TryCast<Btd6CoopGameNetworked>();
            if (game == null || string.IsNullOrEmpty(game.LobbyID)) return null;
            int self = game.OwnPlayerNumber;
            return new(match, ChatPacket.Room("match", game.LobbyID), self,
                game.AllPlayers.ToList().Where(p => p.PlayerNumber != self && !p.IsDisconnected)
                    .Select(p => (int)p.PlayerNumber).Distinct().ToArray(),
                game.Connection?.Connection?.NKGI ?? Game.instance.GetNkGI());
        }
        var lobby = CurrentMenu?.TryCast<CoopLobbyScreen>();
        if (lobby == null) return null;
        var token = TokenFor(lobby);
        var c = CoopLobbyScreen.lobbyConnection;
        if (token == "" || string.IsNullOrEmpty(c.ID)) return null;
        return new(token, ChatPacket.Room("lobby", c.ID), c.OwnPlayerNumber,
            Enumerable.Range(1, 4).Where(n => n != c.OwnPlayerNumber && c.AllPlayers.ContainsKey((byte)n)).ToArray(),
            c.Connection?.NKGI ?? Game.instance.GetNkGI());
    }

    private void EnsureBoard(Room r)
    {
        if (board == r.token) return;
        if (board.Length > 0) ClearChat();
        board = r.token;
        Log("opened", new { stage = Ready ? "match" : "lobby", player = r.self, r.peers,
            map = Ready ? B.GetMapName() : InGameData.Editable.selectedMap,
            mode = Ready ? B.Model.gameMode : InGameData.Editable.selectedMode,
            difficulty = Ready ? B.GetDifficultyName() : InGameData.Editable.selectedDifficulty });
    }

    public override bool ActOnMessage(Message message)
    {
        if (message.code != Channel)
        {
            if (message.code != PeerTargetedMessage.CODE) return false;
            var inner = message.TryCast<PeerTargetedMessage>()?.Message;
            if (inner == null || inner.code != Channel) return false;
            message = inner;
        }
        if (message.bytes != null && message.bytes.Length <= ChatPacket.MaxBytes && incoming.Count < 128 &&
            ChatPacket.Decode((byte[])message.bytes) is { } packet) incoming.Enqueue(packet);
        return true;
    }

    private Line Append(ChatPacket packet, bool local, int[] recipients)
    {
        var line = new Line(++chatSeq, packet, local, recipients);
        transcript.Enqueue(line);
        if (transcript.Count > 100) transcript.Dequeue();
        Log(local ? "outgoing" : "incoming", new { packet.nonce, packet.player, packet.text, recipients });
        Emit("chat", chatSeq);
        return line;
    }

    private void Transmit(Room r, ChatPacket p, int attempt, bool direct)
    {
        string route = direct ? "steam" : "game";
        string? error = null;
        try
        {
            Require(r.peers.Contains(p.to), "Peer disconnected");
            if (direct) steam.Send(p);
            else
            {
                Require(r.net != null && r.net.IsConnected, "Game relay offline");
                r.net!.SendToPeer(p.to, new Message(Channel, p.Encode()));
            }
        }
        catch (Exception e) { error = e is InvalidOperationException ? e.Message : e.GetType().Name; }
        Log("transmit", new { p.nonce, p.to, p.kind, route, attempt, error });
    }

    private void Receive(Room r, ChatPacket p, bool direct)
    {
        if (p.room != r.key || p.to != r.self || !r.peers.Contains(p.player)) return;
        string route = direct ? "steam" : "game";
        Log("receive", new { p.nonce, p.player, p.kind, route });
        if (p.kind == "ack")
        {
            if (delivery.Acknowledge(p))
            {
                transcript.FirstOrDefault(x => x.local && x.message.nonce == p.nonce)?.confirmed.Add(p.player);
                Log("delivered", new { p.nonce, p.player, route });
                Emit("chat_delivered", new { p.nonce, p.player, route });
            }
            return;
        }
        if (p.kind == "message" && delivery.First(p)) Append(p, false, new[] { r.self });
        if (p.kind == "message" || direct && p.kind == "hello")
            Transmit(r, new(p.nonce, r.self, "", p.room, p.player, p.kind == "hello" ? "welcome" : "ack"), 1, direct);
    }

    private void DrainChat()
    {
        long now = Environment.TickCount64;
        if (now < nextChatPoll) return;
        nextChatPoll = now + 100;
        if (Ready && !I.IsCoop && board == "") return;
        try
        {
            var r = CurrentRoom();
            if (r == null)
            {
                if (board != "" && match == "" && CurrentMenu?.TryCast<CoopLobbyScreen>() == null)
                {
                    ClearChat();
                    lobbyPointer = IntPtr.Zero;
                }
                return;
            }
            EnsureBoard(r);
            for (int i = 0; i < 16 && incoming.TryDequeue(out var packet); i++) Receive(r, packet, false);
            foreach (int peer in steam.Paired.Except(r.peers).ToArray())
            {
                steam.Unpair(peer);
                handshakes.Remove(peer);
                Log("unpaired_disconnected", new { player = peer });
            }
            var previousError = steam.Error;
            steam.Poll(r.key, r.self, p => Receive(r, p, true));
            if (previousError != steam.Error) Log("steam_status", new { error = steam.Error });
            foreach (var (peer, h) in handshakes.ToArray())
            {
                if (steam.Ready(peer))
                {
                    Log("steam_connected", new { player = peer });
                    handshakes.Remove(peer);
                }
                else if (now >= h.next)
                {
                    if (h.count >= 6)
                    {
                        Log("handshake_timeout", new { player = peer });
                        handshakes.Remove(peer);
                        continue;
                    }
                    Transmit(r, h.hello, h.count + 1, true);
                    handshakes[peer] = (h.hello, now + 5000, h.count + 1);
                }
            }
            TickDelivery(r, now);
        }
        catch (Exception e)
        {
            nextChatPoll = now + 2000;
            Log("poll_error", new { error = e.GetType().Name });
        }
    }

    private void TickDelivery(Room r, long now) => delivery.Tick(now, (p, n) =>
        Transmit(r, p, n, steam.Ready(p.to) && n != 2), p => {
            transcript.FirstOrDefault(x => x.local && x.message.nonce == p.nonce)?.unconfirmed.Add(p.to);
            Log("unconfirmed", new { p.nonce, p.to });
            Emit("chat_unconfirmed", new { p.nonce, p.to });
        });

    private object Chat(string op, JsonElement j)
    {
        if (op == "chat_read" && Ready && !I.IsCoop) return new { match, chatSeq, messages = Array.Empty<object>() };
        var r = CurrentRoom() ?? throw new InvalidOperationException("Requires a private online co-op match or lobby");
        Require(!j.TryGetProperty("match", out var token) || token.GetString() == r.token, "Stale match or lobby");
        EnsureBoard(r);
        if (op == "chat_read")
        {
            long after = j.TryGetProperty("after", out var cursor) ? cursor.GetInt64() : 0;
            return new { match = r.token, chatSeq, board, boardError, gap = after > chatSeq || after < chatSeq - transcript.Count,
                messages = transcript.Where(x => x.seq > after).ToArray() };
        }
        if (op == "chat_status") return new {
            match = r.token, player = r.self, r.peers, gameRelay = r.net?.IsConnected == true,
            steamPaired = steam.Paired, steamConnected = steam.Connected, steamError = steam.Error,
            steamId = j.TryGetProperty("include_steam_id", out var show) && show.GetBoolean() ? SteamChat.LocalId() : null,
            chatSeq, board, boardError, pending = delivery.Queue.Select(p => new { p.Packet.nonce, p.Packet.to, p.Attempt }).ToArray()
        };
        Require(Arg(j, "match") == r.token, "Stale match or lobby");
        if (op == "chat_pair")
        {
            int player = Int(j, "player", -1, 1, 4);
            if (!j.TryGetProperty("steam_id", out var target))
            {
                handshakes.Remove(player);
                steam.Unpair(player);
            }
            else
            {
                Require(r.peers.Contains(player), "Player not connected");
                if (!ulong.TryParse(target.GetString(), out var value)) throw new ArgumentException("Invalid SteamID64");
                steam.Pair(player, value);
                var hello = new ChatPacket(Guid.NewGuid().ToString("N"), r.self, "", r.key, player, "hello");
                handshakes[player] = (hello, Environment.TickCount64 + 5000, 1);
                Transmit(r, hello, 1, true);
            }
            Log("pair", new { player, paired = steam.Paired.Contains(player) });
            return new { paired = steam.Paired, connected = steam.Connected };
        }

        var text = Arg(j, "text").Trim();
        Require(ChatPacket.Valid(text), "Use 1–180 printable characters without angle brackets");
        Require(r.peers.Length > 0, "No other connected players");
        long now = Environment.TickCount64;
        Require(now - lastSend >= 1000, "Wait a second between messages");
        var packet = new ChatPacket(Guid.NewGuid().ToString("N"), r.self, text, r.key, r.peers[0]);
        lastSend = now;
        var line = Append(packet, true, r.peers);
        foreach (int peer in r.peers) delivery.Start(packet with { to = peer }, now);
        TickDelivery(r, now);
        return new { submitted = "chat_send", packet.nonce, chatSeq, line.status, line.recipients, boardError };
    }

    [HarmonyPatch(typeof(EmotesManager), nameof(EmotesManager.ReceiveMessage))]
    private static class EmoteReceived
    {
        [HarmonyPostfix]
        private static void Postfix(int __0, string __1)
        {
            var a = activeAgent;
            if (a == null) return;
            try
            {
                if (!Ready || !I.IsCoop || Game.instance.IsInPublicCoop()) return;
                if (a.board == "" && a.CurrentRoom() is { } r) a.EnsureBoard(r);
                var data = new { player = __0, id = __1 };
                a.Emit("emote", data);
                a.Log("emote", data);
            }
            catch (Exception e) { a.Log("emote_error", new { error = e.GetType().Name }); }
        }
    }

    public override void OnGUI()
    {
        if (transcript.Count == 0 || board == "") return;
        float y = Screen.height * .19f;
        if (GUI.Button(new Rect(14, y, 170, 26), $"Agent chat  {chatSeq}  {(expanded ? "−" : "+")}"))
            expanded = !expanded;
        if (!expanded) return;
        float width = Math.Min(Screen.width * .55f, 460);
        foreach (var line in transcript.TakeLast(4))
        {
            y += 28;
            var msg = line.message;
            string label = (line.local ? $"You [{line.status}]" : $"P{msg.player}") + "   " + msg.text;
            int columns = Math.Max(12, (int)((width - 20) / 10));
            label = string.Join("\n", label.Chunk(columns).Select(row => new string(row)));
            float height = 18 * (1 + label.Count(c => c == '\n')) + 14;
            GUI.Box(new Rect(14, y, width, height), "");
            GUI.Label(new Rect(24, y + 5, width - 20, height - 8), label, GUI.skin.label);
            y += height - 25;
        }
    }
}
