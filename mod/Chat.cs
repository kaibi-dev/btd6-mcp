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
    private sealed record Room(string token, string key, int self, int[] peers, NKMultiGameInterface? net)
    {
        public string? RelayKey => string.IsNullOrWhiteSpace(net?.MatchID) ? null :
            ChatPacket.Room(Ready ? "game-relay" : "lobby-relay", net.MatchID);
    }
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
    private CloudChat? cloud;
    private string? cloudState;
    private bool probeRetry;
    private static readonly bool UseCloud = Environment.GetEnvironmentVariable("BLOONS_AGENT_RELAY") != "off";
    private readonly Dictionary<int, (ChatPacket hello, long next, int count)> handshakes = new();
    private Delivery delivery = new();
    private NativeChat native = new();
    private int wrongRoom, malformed, wrongPeer, otherRecipient, decoded, targeted, unreadableTarget;
    private readonly Dictionary<int, (string kind, string route, long at)> lastSeen = new();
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
        CloseCloud();
        foreach (var item in delivery.Queue) Log("cancelled", new { item.Packet.nonce, item.Packet.to });
        Log("closed", new { targeted, unreadableTarget, decoded, otherRecipient, wrongRoom, wrongPeer, malformed });
        board = "";
        boardError = null;
        delivery = new Delivery();
        native = new NativeChat();
        probeRetry = false;
        readiness = new Readiness();
        ledger = new CashLedger();
        lastFunding = 0;
        otherRecipient = decoded = targeted = unreadableTarget = 0;
        wrongRoom = malformed = wrongPeer = 0;
        handshakes.Clear();
        lastSeen.Clear();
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
            return new(match, ChatPacket.Room("match", game.LobbyID.Trim().ToUpperInvariant()), self,
                game.AllPlayers.ToList().Where(p => p.PlayerNumber != self && !p.IsDisconnected)
                    .Select(p => (int)p.PlayerNumber).Distinct().ToArray(),
                game.Connection?.Connection?.NKGI ?? Game.instance.GetNkGI());
        }
        var lobby = CurrentMenu?.TryCast<CoopLobbyScreen>();
        if (lobby == null) return null;
        var token = TokenFor(lobby);
        var c = CoopLobbyScreen.lobbyConnection;
        if (token == "" || string.IsNullOrEmpty(c.ID)) return null;
        return new(token, ChatPacket.Room("lobby", c.ID.Trim().ToUpperInvariant()), c.OwnPlayerNumber,
            Enumerable.Range(1, 4).Where(n => n != c.OwnPlayerNumber && c.AllPlayers.ContainsKey((byte)n)).ToArray(),
            c.Connection?.NKGI ?? Game.instance.GetNkGI());
    }

    private void CloseCloud()
    {
        if (cloud == null) return;
        Log("cloud_closed", cloud.Status);
        cloud.Dispose();
        cloud = null;
        cloudState = null;
    }

    private void SyncCloud(Room r)
    {
        if (!UseCloud || r.peers.Length == 0 || r.self is < 1 or > 4)
        {
            CloseCloud();
            return;
        }
        cloud ??= new CloudChat(r.key);
        var current = cloud.Connected ? "connected" : cloud.Error ?? "connecting";
        if (current == cloudState) return;
        cloudState = current;
        Log("cloud_status", cloud.Status);
    }

    private void EnsureBoard(Room r)
    {
        if (board == r.token) { SyncCloud(r); return; }
        if (board.Length > 0) ClearChat();
        board = r.token;
        Log("opened", new { version = ModVersion, stage = Ready ? "match" : "lobby", player = r.self, r.peers,
            map = Ready ? B.GetMapName() : InGameData.Editable.selectedMap,
            mode = Ready ? B.Model.gameMode : InGameData.Editable.selectedMode,
            difficulty = Ready ? B.GetDifficultyName() : InGameData.Editable.selectedDifficulty });
        SyncCloud(r);
    }

    public override bool ActOnMessage(Message message)
    {
        if (message.code == PeerTargetedMessage.CODE)
        {
            Interlocked.Increment(ref targeted);
            Message? inner;
            try
            {
                // Mod Helper can supply a base Message even for a peer envelope.
                var envelope = message.TryCast<PeerTargetedMessage>();
                if (envelope == null && message.bytes is { Length: > 4 and <= ChatPacket.MaxBytes + 128 } raw)
                    envelope = new PeerTargetedMessage(raw);
                inner = envelope?.Message;
            }
            catch { Interlocked.Increment(ref unreadableTarget); return false; }
            if (inner == null) { Interlocked.Increment(ref unreadableTarget); return false; }
            message = inner;
        }
        bool shared = message.code == NativeChat.HelperCode;
        if (!shared && message.code != Channel) return false;
        var bytes = message.bytes;
        var packet = bytes == null || bytes.Length > ChatPacket.MaxBytes ? null :
            shared ? NativeChat.Unwrap((byte[])bytes) : ChatPacket.Decode((byte[])bytes);
        if (packet == null && shared) return false;
        if (packet != null && packet.route != "cloud" && incoming.Count < 128)
        {
            Interlocked.Increment(ref decoded);
            incoming.Enqueue(packet);
        }
        else Interlocked.Increment(ref malformed);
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

    private void SendAttempt(Room r, ChatPacket p, int n)
    {
        // Give the independent relay first chance. Retry on the native path
        // for older mod versions. One nonce deduplicates all routes.
        bool viaCloud = cloud != null && n != 2 && (cloud.Connected || n == 1 && cloud.Error == null);
        if (viaCloud) Transmit(r, p with { route = "cloud" }, n, false);
        else Transmit(r, p with { route = native.Route(p.to, n) }, n,
            steam.Ready(p.to) && (n != 2 || cloud?.Connected == true));
    }

    private void Transmit(Room r, ChatPacket p, int attempt, bool direct)
    {
        string route = direct ? "steam" : p.route;
        string? error = null;
        try
        {
            Require(r.peers.Contains(p.to), "Peer disconnected");
            if (direct) steam.Send(p);
            else if (route == "cloud")
                (cloud ?? throw new InvalidOperationException("Relay unavailable")).Send(p);
            else
            {
                Require(r.net != null && r.net.IsConnected, "Game relay offline");
                p = p with { relay = r.RelayKey };
                if (route == "peer") r.net!.SendToPeer(p.to, new Message(Channel, p.Encode()));
                else if (route == "team") r.net!.SendMessage(new Message(Channel, p.Encode()));
                else r.net!.SendMessage(new Message(NativeChat.HelperCode, NativeChat.Wrap(p)));
            }
        }
        catch (Exception e) { error = e is InvalidOperationException ? e.Message : e.GetType().Name; }
        Log("transmit", new { p.nonce, p.to, p.kind, route, attempt, error });
    }

    private void Receive(Room r, ChatPacket p, bool direct)
    {
        if (p.to != r.self) { otherRecipient++; return; }
        if (!r.peers.Contains(p.player)) { wrongPeer++; return; }
        if (!NativeChat.SameRoom(p, r.key, direct ? null : r.RelayKey))
        {
            wrongRoom++;
            Log("wrong_room", new { p.player, p.route, p.kind });
            return;
        }
        string route = direct ? "steam" : p.route;
        lastSeen[p.player] = (p.kind, route, Environment.TickCount64);
        Log("receive", new { p.nonce, p.player, p.kind, route });
        if (p.kind is "ready" or "ready_ack")
        {
            if (Ready) return;
            var now = Environment.TickCount64;
            var before = readiness.Status(r.self, p.player, now);
            var declared = readiness.Declared(r.self, p.player, now);
            if (readiness.Receive(p, r.self, now, reply => Transmit(r, reply, 1, direct)) && !direct)
                native.Confirm(p, now);
            var after = readiness.Status(r.self, p.player, now);
            if (before?.ready != after?.ready) ReadyEvent(p.player, after?.ready);
            if (p.kind == "ready" && readiness.Declared(r.self, p.player, now) != declared)
                Log("ready_declaration", new { p.player, declaredReady = readiness.Declared(r.self, p.player, now) });
            return;
        }
        if (!direct && p.kind == "probe")
        {
            Transmit(r, new(p.nonce, r.self, "", p.room, p.player, "pong", route), 1, false);
            return;
        }
        if (!direct && p.kind == "pong")
        {
            if (native.Confirm(p, Environment.TickCount64))
                Log("route_verified", new { p.nonce, p.player, route, probeMs = native.ProbeTimes(p.player)[route] });
            return;
        }
        if (p.kind is "cash" or "fulfilled" or "cancelled")
        {
            if (!Ready || phase != "playing" || B.Simulation.GameOver) return;
            if (delivery.First(p) && ledger.Apply(p, false, Environment.TickCount64) is { } request)
                CashEvent("cash_notice", request);
            Transmit(r, new(p.nonce, r.self, "", p.room, p.player, "ack", p.route), 1, direct);
            return;
        }
        if (p.kind == "ack")
        {
            if (delivery.Acknowledge(p with { room = r.key }))
            {
                if (!direct) native.Confirm(p, Environment.TickCount64);
                if (ledger.Receipt(p.nonce, p.player, "delivered") is { } request)
                {
                    CashEvent("cash_notice_receipt", request);
                    return;
                }
                transcript.FirstOrDefault(x => x.local && x.message.nonce == p.nonce)?.confirmed.Add(p.player);
                Log("delivered", new { p.nonce, p.player, route });
                Emit("chat_delivered", new { p.nonce, p.player, route });
            }
            return;
        }
        if (p.kind == "message" && delivery.First(p)) Append(p, false, new[] { r.self });
        if (p.kind == "message" || direct && p.kind == "hello")
            Transmit(r, new(p.nonce, r.self, "", p.room, p.player, p.kind == "hello" ? "welcome" : "ack", p.route), 1, direct);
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
                CloseCloud();
                if (board != "" && match == "" && CurrentMenu?.TryCast<CoopLobbyScreen>() == null)
                {
                    ClearChat();
                    lobbyPointer = IntPtr.Zero;
                }
                return;
            }
            EnsureBoard(r);
            native.Prune(r.peers);
            if (Ready) ledger.Disconnect(r.self, r.peers);
            foreach (var departed in lastSeen.Keys.Except(r.peers).ToArray()) lastSeen.Remove(departed);
            if (!Ready && CurrentMenu?.TryCast<CoopLobbyScreen>() is { } screen)
                SyncLobby(screen, r);
            for (int i = 0; i < 16 && incoming.TryDequeue(out var packet); i++) Receive(r, packet, false);
            for (int i = 0; i < 16 && cloud != null && cloud.Read(out var remote); i++)
                Receive(r, remote!, false);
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
            if (probeRetry && now - native.Started >= 2000)
            {
                probeRetry = false;
                if (cloud?.Connected == true && now - native.Started < 5000)
                    foreach (int peer in r.peers.Where(n => !native.ProbeTimes(n).ContainsKey("cloud")))
                        Transmit(r, new(native.ProbeId!, r.self, "", r.key, peer, "probe", "cloud"), 2, false);
            }
            TickDelivery(r, now);
            if (!Ready) PollReady(r, now);
        }
        catch (Exception e)
        {
            nextChatPoll = now + 2000;
            Log("poll_error", new { error = e.GetType().Name });
        }
    }

    private void TickDelivery(Room r, long now) => delivery.Tick(now, (p, n) => SendAttempt(r, p, n), p => {
            if (ledger.Receipt(p.nonce, p.to, "unconfirmed") is { } request)
            {
                CashEvent("cash_notice_receipt", request);
                return;
            }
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
            match = r.token, version = ModVersion, player = r.self, r.peers, gameRelay = r.net?.IsConnected == true,
            relayPeer = r.net?.PeerID, probeId = native.ProbeId, wrongRoom, wrongPeer, malformed,
            targeted, unreadableTarget, decoded, otherRecipient, settingsMismatches = readiness.Mismatches,
            cloudEnabled = UseCloud, cloudRelay = cloud?.Status, steamSendErrors = steam.SendErrors,
            cloudVerified = r.peers.Where(native.CloudVerified).ToArray(),
            nativeRoutes = r.peers.Select(player => new { player, verified = native.Verified(player),
                probeMs = native.ProbeTimes(player), lastReceived = lastSeen.TryGetValue(player, out var seen) ?
                    new { seen.kind, seen.route, ageMs = Environment.TickCount64 - seen.at } : null }).ToArray(),
            steamPaired = steam.Paired, steamConnected = steam.Connected, steamError = steam.Error,
            steamId = j.TryGetProperty("include_steam_id", out var show) && show.GetBoolean() ? SteamChat.LocalId() : null,
            chatSeq, board, boardError, pending = delivery.Queue.Select(p => new { p.Packet.nonce, p.Packet.to, p.Attempt }).ToArray()
        };
        Require(Arg(j, "match") == r.token, "Stale match or lobby");
        if (op == "chat_probe")
        {
            Require(r.peers.Length > 0 && (cloud != null || r.net?.IsConnected == true), "No connected game peers");
            long started = Environment.TickCount64;
            Require(native.ProbeId == null || started - native.Started >= 6000, "Wait for the previous probe");
            native.Begin(r.peers, started);
            probeRetry = cloud != null;
            foreach (var peer in r.peers)
            {
                if (cloud != null)
                    Transmit(r, new(native.ProbeId!, r.self, "", r.key, peer, "probe", "cloud"), 1, false);
                if (r.net?.IsConnected == true)
                    foreach (var route in NativeChat.Routes)
                        Transmit(r, new(native.ProbeId!, r.self, "", r.key, peer, "probe", route), 1, false);
            }
            return new { match = r.token, probeId = native.ProbeId, r.peers };
        }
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
            return new { paired = steam.Paired, connected = steam.Connected, steamError = steam.Error };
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
