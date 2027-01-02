using Il2CppAssets.Scripts.Data;
using Il2CppAssets.Scripts.Unity.Menu;
using Il2CppAssets.Scripts.Unity.UI_New.Coop;
using Il2CppAssets.Scripts.Unity.UI_New.Main;
using Il2CppAssets.Scripts.Unity.UI_New.Main.HeroSelect;
using Il2CppAssets.Scripts.Unity.UI_New.InGame.EmotesMenu;
using UnityEngine.UI;

namespace BloonsAgent;

public sealed partial class Agent
{
    private string lobbyToken = "";
    private IntPtr lobbyPointer;
    private long lastLobbyAction, lastEmote;

    private static bool Usable(UnityEngine.UI.Selectable? control) =>
        control != null && control.isActiveAndEnabled && control.IsInteractable();

    private static void Press(Button? button)
    {
        Require(Usable(button), "Control unavailable. Refresh lobby_state.");
        button!.onClick.Invoke();
    }

    private static GameMenu? CurrentMenu => MenuManager.instance == null ? null : MenuManager.instance.GetCurrentMenu();
    private static object HeroMenu(JsonElement j)
    {
        Require(!Ready && !Popup && MenuManager.instance != null && !MenuManager.instance.IsTransitioning &&
            !MenuManager.instance.IsClosingOrOpeningMenu, "Wait for a clear menu");
        var menu = CurrentMenu;
        var action = Arg(j, "action");
        var main = menu?.TryCast<MainMenu>();
        if (action == "open" && main != null)
        {
            Require(MainReady(), "Return to the clear main menu");
            Press(main.heroesBtn);
            return new { submitted = action };
        }
        var screen = menu?.TryCast<HeroUpgradeDetails>() ?? throw new InvalidOperationException("Open Heroes from the main menu first");
        Require(Menu == "HeroDetailsUI" && SoloMenuGuard.Clear(MenuVisible(screen), SoloMenuBusy, Popup, Ready),
            "Wait for the ordinary Hero details screen");
        if (action == "back") { MenuManager.instance!.Back(); return new { submitted = action }; }
        var choices = screen.heroButtons.ToList().Where(b => b != null && b.gameObject.activeInHierarchy)
            .Select(b => new { id = b.HeroId, owned = Game.Player.HasUnlockedHero(b.HeroId, true) }).ToArray();
        if (action == "list") return new { choices, displayed = screen.DisplayedHeroId,
            canSelect = Usable(screen.selectButton), selected = choices.Any(h => h.id == screen.DisplayedHeroId && h.owned) &&
                MenuVisible(screen.selectedText) && !Usable(screen.selectButton) };
        var id = Arg(j, "id");
        Require(choices.Any(h => h.id == id && h.owned), "Choose an unlocked hero from list");
        if (action == "preview") screen.HeroButtonClicked(id);
        else
        {
            Require(action == "select" && screen.DisplayedHeroId == id, "Preview that hero first");
            Press(screen.selectButton);
        }
        return new { submitted = action, id };
    }

    private static bool IsPrivate(CoopLobbyScreen screen) =>
        !screen.isPublic && screen.coopLobbyData?.quickMatch != true && !Game.instance.IsInPublicCoop();

    private string TokenFor(CoopLobbyScreen screen)
    {
        var connection = CoopLobbyScreen.lobbyConnection;
        if (connection == null || connection.IsDisposed || !IsPrivate(screen)) return "";
        if (lobbyPointer != connection.Pointer)
        {
            lobbyPointer = connection.Pointer;
            lobbyToken = Guid.NewGuid().ToString("N")[..12];
            ClearChat();
        }
        return lobbyToken;
    }

    private Readiness readiness = new();
    private IntPtr lobbyNetwork;

    private void SyncLobby(CoopLobbyScreen lobby, Room r)
    {
        var settings = InGameData.Editable;
        var network = r.net?.Pointer ?? IntPtr.Zero;
        if (lobbyNetwork != network)
        {
            readiness = new();
            lobbyNetwork = network;
        }
        var panels = lobby.playerPanels?.Where(x => x != null && x.SlotStatus == SlotStatus.Occupied)
            .Select(x => new { player = (int)x.PlayerNumber, hero = x.HeroSet }).OrderBy(x => x.player).ToArray();
        bool stable = !lobby.isUpdatingGameSettings && !lobby.gameCountdownStarted && panels != null &&
            panels.Select(x => x.player).SequenceEqual(r.peers.Append(r.self).OrderBy(x => x));
        var scope = stable ? ChatPacket.Room("settings", JsonSerializer.Serialize(new {
            settings.selectedMap, settings.selectedDifficulty, settings.selectedMode, settings.coopDivisionType,
            lobby.currCoopGameType, lobby.maxPlayers, panels
        })) : "";
        if (readiness.Sync(scope)) Log("ready_reset", new { stable, r.peers });
    }

    private void PollReady(Room r, long now) =>
        readiness.Poll(r.self, r.peers, r.key, now, (p, n) => SendAttempt(r, p, n));

    private object ReadyStatus(Room r, long now) => new {
        allReady = readiness.All(r.self, r.peers, now), stable = readiness.Scope != "",
        freshMs = Readiness.FreshMs, leaseMs = Readiness.LeaseMs, mismatches = readiness.Mismatches,
        waitingFor = r.peers.Append(r.self).Where(p => readiness.Status(r.self, p, now)?.ready != true).ToArray(),
        players = r.peers.Append(r.self).OrderBy(n => n).Select(player => {
            var s = readiness.Status(r.self, player, now);
            return new { player, local = player == r.self, agentReady = s?.ready, ageMs = now - s?.at,
                declaredReady = readiness.Declared(r.self, player, now) };
        }).ToArray()
    };

    private object Lobby(JsonElement j, string op)
    {
        bool read = op == "lobby_state";
        if (Ready) {
            Require(read, "Already in a match");
            return new { screen = "match", match, coop = I.IsCoop };
        }
        var manager = MenuManager.instance;
        var menu = CurrentMenu;
        var main = menu?.TryCast<MainMenu>();
        var social = menu?.TryCast<PlaySocialScreen>();
        var join = menu?.TryCast<CoopJoinMatchScreen>();
        var lobby = menu?.TryCast<CoopLobbyScreen>();
        bool busy = manager == null || manager.IsTransitioning || manager.IsClosingOrOpeningMenu || Popup;
        string screen = main != null ? "main" : social != null ? "social" : join != null ? "join" :
            lobby != null ? "lobby" : "other";
        var token = lobby != null ? TokenFor(lobby) : "";
        var room = token == "" ? null : CurrentRoom();
        long now = Environment.TickCount64;
        if (room != null) { EnsureBoard(room); SyncLobby(lobby!, room); }
        if (read)
        {
            if (lobby == null || token.Length == 0)
                return new { screen, menu = Menu, busy, popup = Popup, canOpen = Usable(main?.coopBtn),
                    canCreate = Usable(social?.createGameBtn), canJoin = Usable(social?.joinGameBtn),
                    canEnterCode = Usable(join?.inputField), privateLobby = false };
            var conn = CoopLobbyScreen.lobbyConnection;
            var settings = InGameData.Editable;
            var show = j.TryGetProperty("include_code", out var reveal) && reveal.GetBoolean();
            return new {
                screen, menu = Menu, busy = busy || lobby.isUpdatingGameSettings, privateLobby = true,
                lobby = token, code = show ? conn.ID : null, host = conn.IsAuthority, player = conn.OwnPlayerNumber,
                countdown = lobby.gameCountdownStarted, canStart = lobby.CanStartGame,
                payloadsReady = lobby.payloadsReady, readiness = room == null ? null : ReadyStatus(room, now),
                canReady = Usable(lobby.readyBtn), capacity = lobby.maxPlayers, chatSeq,
                type = lobby.currCoopGameType.ToString(), map = settings.selectedMap,
                difficulty = settings.selectedDifficulty, mode = settings.selectedMode,
                division = settings.coopDivisionType.ToString(), modes = lobby.currDiffGameModes?.ToArray(),
                difficulties = lobby.difficultyDD?.options?.ToList().Select(x => x.text).ToArray(),
                slots = lobby.playerPanels?.Where(x => x != null).Select(x => new {
                    slot = x.slotNumber, status = x.SlotStatus.ToString(), player = x.PlayerNumber,
                    agentReady = room != null && x.SlotStatus == SlotStatus.Occupied ?
                        readiness.Status(room.self, x.PlayerNumber, now)?.ready : null,
                    hero = x.HeroSet, host = x.hostIndicator != null && x.hostIndicator.activeInHierarchy,
                    canOpen = Usable(x.openSlotBtn), canClose = Usable(x.closeSlotBtn)
                }).ToArray()
            };
        }

        if (op is "lobby_ready" or "lobby_start_checked")
        {
            if (lobby == null || room == null || Arg(j, "lobby") != token || readiness.Scope == "")
                throw new InvalidOperationException("Stale or changing private lobby. Refresh lobby_state.");
            if (op == "lobby_ready")
            {
                bool value = j.GetProperty("ready").GetBoolean();
                Require(!value || !busy, "Wait for a clear lobby");
                readiness.Declare(value, now);
                ReadyEvent(room.self, value);
                PollReady(room, now);
                return new { lobby = token, readiness = ReadyStatus(room, now) };
            }
            Require(readiness.All(room.self, room.peers, now), "Missing fresh agent readiness. Refresh lobby_state.");
        }
        string action = op == "lobby_start_checked" ? "ready" : Arg(j, "action");
        Require(!busy && Environment.TickCount64 - lastLobbyAction > 350, "Menu transitioning, covered or busy. Refresh lobby_state.");
        if (lobby != null)
        {
            Require(token.Length != 0 && Arg(j, "lobby") == token, "Missing or stale private lobby token");
            Require(!lobby.gameCountdownStarted && !lobby.isUpdatingGameSettings, "Lobby changing or counting down");
        }
        switch (action)
        {
            case "open" when main != null: Press(main.coopBtn); break;
            case "create" when social != null: Press(social.createGameBtn); break;
            case "open_join" when social != null: Press(social.joinGameBtn); break;
            case "join" when join != null:
                var code = Arg(j, "value").Trim().ToUpperInvariant();
                Require(code.Length is >= 4 and <= 12 && code.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9'), "Invalid lobby code");
                Require(Usable(join.inputField), "Join screen is not ready");
                join.inputField.text = code;
                Press(join.btnOk);
                break;
            case "back" when social != null || join != null || lobby != null:
                manager!.Back(); break;
            case "ready" when lobby != null: Press(lobby.readyBtn); break;
            default:
                if (lobby == null) throw new InvalidOperationException($"Action unavailable on {screen}");
                Require(CoopLobbyScreen.lobbyConnection.IsAuthority, "Host only");
                ConfigureLobby(lobby, action, j);
                break;
        }
        lastLobbyAction = Environment.TickCount64;
        return new { submitted = action, screen };
    }

    private void ReadyEvent(int player, bool? agentReady)
    {
        var data = new { player, agentReady };
        Emit("agent_ready", data);
        Log("agent_ready", data);
    }

    private static void ConfigureLobby(CoopLobbyScreen lobby, string action, JsonElement j)
    {
        Require(lobby.currCoopGameType == CoopGameType.Standard, "Standard private lobbies only");
        switch (action)
        {
            case "map":
                var id = Arg(j, "value");
                Require(Usable(lobby.mapSelectBtn) && GameData.Instance.mapSet.StandardMaps.ToList().Any(m => m.id == id)
                    && Game.Player.IsMapUnlocked(id), "Map locked or unavailable");
                lobby.OnMapChanged(id);
                break;
            case "difficulty":
                var level = Arg(j, "value");
                int index = Array.IndexOf(new[] { "Easy", "Medium", "Hard" }, level);
                Require(Usable(lobby.difficultyDD) && index >= 0 && index < lobby.difficultyDD.options.Count, "Difficulty unavailable");
                lobby.difficultyDD.value = index;
                break;
            case "mode":
                string mode = Mode(Arg(j, "value"));
                int n = Array.IndexOf(lobby.currDiffGameModes.ToArray(), mode);
                Require(Usable(lobby.gameModeDD) && n >= 0 && n < lobby.gameModeDD.options.Count, "Use an available mode from lobby_state");
                lobby.gameModeDD.value = n;
                break;
            case "division_next": Press(lobby.coopDivisionRightBtn); break;
            case "division_previous": Press(lobby.coopDivisionLeftBtn); break;
            case "open_slot": case "close_slot":
                int slot = Int(j, "slot", -1, 0, 4);
                var panel = lobby.playerPanels.FirstOrDefault(x => x != null && x.slotNumber == slot);
                Require(panel != null && panel.SlotStatus != SlotStatus.Occupied, "Only unoccupied slots may be changed");
                Press(action == "open_slot" ? panel!.openSlotBtn : panel!.closeSlotBtn);
                break;
            default: throw new ArgumentException("Unknown lobby action");
        }
    }

    private static string Mode(string name) => name.Equals("CHIMPS", StringComparison.OrdinalIgnoreCase) ? "Clicks" : name;

    private object Emotes(JsonElement j, bool send)
    {
        Require(I.IsCoop && I.IsCoOpReady() && !Game.instance.IsInPublicCoop(), "Private co-op required");
        var manager = UnityEngine.Object.FindObjectOfType<EmotesManager>();
        if (manager == null) throw new InvalidOperationException("Emote UI has not loaded");
        // Mod Helper's IL2CPP enumerator can throw MoveNextRare on this live list.
        // Copy by index before touching the emote catalog or the UI.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? warning = null;
        try
        {
            var owned = manager.GetAllPurchasedEmotes(true);
            if (owned != null) ids.UnionWith(EmoteSnapshot.Read(() => owned.Count, i => owned[i]));
        }
        catch (Exception ex)
        {
            warning = ex.GetType().Name;
            Log("emote_catalog_warning", new { method = "GetAllPurchasedEmotes", error = warning });
        }
        var data = GameData.Instance.emoteData;
        var catalog = data.emotes;
        var entries = EmoteSnapshot.Read(() => catalog.Count, i => catalog[i]);
        var hero = data.StandardHeroEmote;
        if (hero != null) { ids.Add(hero.id); entries.Add(hero); }
        foreach (var e in entries)
            if (e != null && !string.IsNullOrWhiteSpace(e.id) &&
                (e.standardEmote || manager.emoteGODict?.ContainsKey(e.id) == true)) ids.Add(e.id);
        ids.RemoveWhere(string.IsNullOrWhiteSpace);
        if (!send) return new { match, purchasedListWarning = warning, emotes = ids.OrderBy(x => x).Select(id => {
            var e = entries.FirstOrDefault(entry => entry != null && entry.id == id);
            return new { id, text = e?.textLocString, standard = e?.standardEmote, duration = e?.displayDuration };
        }).ToArray() };
        var selected = Arg(j, "id");
        Require(ids.Contains(selected), "Emote unavailable. Use emotes first.");
        long now = Environment.TickCount64;
        Require(now - lastEmote >= 1200, "Wait before sending another emote");
        if (board == "" && CurrentRoom() is { } room) EnsureBoard(room);
        try { manager.EmoteClicked(selected); }
        catch (Exception e)
        {
            Log("emote_error", new { id = selected, error = e.GetType().Name });
            throw;
        }
        lastEmote = now;
        Emit("emote_submitted", selected);
        Log("emote_submitted", new { player = PlayerId, id = selected });
        return new { submitted = "emote", id = selected };
    }
}
