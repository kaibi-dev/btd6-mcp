global using System.Text.Json;
global using BTD_Mod_Helper.Extensions;
global using Il2CppAssets.Scripts;
global using Il2CppAssets.Scripts.Unity;
global using Il2CppAssets.Scripts.Unity.Bridge;
global using Il2CppAssets.Scripts.Unity.UI_New.InGame;
global using Il2CppAssets.Scripts.Models.Towers;
global using UnityEngine;
global using Clock = Il2CppAssets.Scripts.Simulation.TimeManager;
using BTD_Mod_Helper;
using Il2CppAssets.Scripts.Unity.UI_New.Popups;
using Il2CppAssets.Scripts.Data;
using Il2CppAssets.Scripts.Unity.Menu;
using Il2CppAssets.Scripts.Unity.Scenes;
using Il2CppAssets.Scripts.Unity.UI_New;
using MelonLoader;

[assembly: MelonInfo(typeof(BloonsAgent.Agent), "Bloons Agent", BloonsAgent.Agent.ModVersion, "BloonsAgent")]
[assembly: MelonGame("Ninja Kiwi", "BloonsTD6")]

namespace BloonsAgent;

public sealed partial class Agent : BloonsTD6Mod
{
    internal const string ModVersion = "1.4.1";
    private readonly RoundState rounds = new();
    private PipeHost? host;
    private string match = "";
    private string phase = "loading";
    private bool pausedHere;
    private long seq;
    private readonly Queue<object> history = new();
    private static InGame I => InGame.instance;
    private static UnityToSimulation B => I.bridge;
    private static int PlayerId => B.GetInputId();
    private static bool Ready => I != null && I.bridge != null && I.bridge.Simulation != null;
    private static bool Popup => PopupScreen.instance != null && PopupScreen.instance.IsPopupActiveOrLoading();
    private static string Menu => MenuManager.instance == null ? "" : MenuManager.instance.GetCurrentMenuName() ?? "";
    private static string Arg(JsonElement j, string key) => j.GetProperty(key).GetString() ?? throw new ArgumentException(key);
    private static int Int(JsonElement j, string key, int fallback, int min, int max)
    {
        int v = j.TryGetProperty(key, out var field) ? field.GetInt32() : fallback;
        Require(v >= min && v <= max, $"{key} must be in [{min}, {max}]");
        return v;
    }
    private static void Require(bool valid, string reason)
    {
        if (!valid) throw new InvalidOperationException(reason);
    }
    private void Emit(string kind, object? data = null)
    {
        history.Enqueue(new { seq = ++seq, match, kind, data });
        if (history.Count > 256) history.Dequeue();
    }
    private void Reset(string next)
    {
        mapDownload = null;
        mapLoad = null;
        plan = null;
        pendingMenu = null;
        notices.Bind(null);
        towerXpToken.Bind(null, Environment.TickCount64);
        towerXpContext = "";
        lastPopup = null;
        nextRecoveryCheck = restoredSince = lastMenuPress = 0;
        recoveries = 0;
        rounds.Reset();
        lastRequest = lastTransfer = null;
        lobbyPointer = IntPtr.Zero;
        match = next == "playing" ? Guid.NewGuid().ToString("N")[..12] : "";
        phase = next;
        pausedHere = false;
        ClearChat();
        Emit(next);
    }

    public override void OnInitialize()
    {
        activeAgent = this;
        host = new PipeHost();
        LoggerInstance.Msg("Local pipe BloonsAgent.v1 ready");
    }
    public override void OnDeinitializeMelon() { activeAgent = null; ClearChat(); host?.Dispose(); }
    public override void OnUpdate()
    {
        PollMapDownload();
        ObserveRecovery();
        ObserveTowerXp();
        DrainChat();
        RunMicro();
        host?.Pump(j => {
            try { return Dispatch(j); }
            catch (Exception e) when (e is not (ArgumentException or InvalidOperationException))
            {
                LoggerInstance.Warning(e.ToString());
                throw;
            }
        });
    }
    public override void OnMainMenu() => Reset("menu");
    public override void OnMatchStart() => Reset("playing");
    public override void OnRestart() => Reset("playing");
    public override void OnMatchEnd() => Reset("ended");
    public override void OnRoundStart()
    {
        rounds.Begin(B.Simulation.roundTime.elapsed);
        Emit("round_started", B.GetCurrentRound() + 1);
    }
    public override void OnRoundEnd()
    {
        rounds.Reset();
        Emit("round_ended", B.GetCurrentRound() + 1);
    }
    public override void OnVictory() => Finish("victory");
    public override void OnDefeat() => Finish("defeat");
    private void Finish(string result)
    {
        if (phase == result) return;
        pendingMenu = null;
        restoredSince = 0;
        phase = result;
        if (plan?.Running == true)
        {
            plan.Stop(result);
            Emit("micro_done", new { plan.Id, plan.State, plan.Index, plan.Error });
        }
        Emit(result);
        Log(result);
    }
    public override void OnTowerPlaced(Il2CppAssets.Scripts.Simulation.Towers.Tower t) =>
        Emit("placed", new { id = t.Id.Raw, model = t.towerModel.name });
    public override void OnTowerUpgraded(Il2CppAssets.Scripts.Simulation.Towers.Tower t, string upgrade, TowerModel model) =>
        Emit("upgraded", new { id = t.Id.Raw, upgrade });
    public override void OnTowerSold(Il2CppAssets.Scripts.Simulation.Towers.Tower t, float amount) =>
        Emit("sold", new { id = t.Id.Raw, amount });

    private object Dispatch(JsonElement j)
    {
        var op = Arg(j, "op");
        if (op == "heroes") return HeroMenu(j);
        if (op is "lobby_state" or "lobby_action" or "lobby_ready" or "lobby_start_checked") return Lobby(j, op);
        if (op is "chat_read" or "chat_send" or "chat_pair" or "chat_status" or "chat_probe") return Chat(op, j);
        if (op == "events")
        {
            long after = j.TryGetProperty("after", out var cursor) ? cursor.GetInt64() : 0;
            return new { seq, gap = after < seq - history.Count || after > seq,
                events = history.Skip((int)Math.Clamp(after - seq + history.Count, 0, history.Count)).ToArray() };
        }
        if (op == "state" && (!Ready || match.Length == 0))
            return new { version = ModVersion, phase, menu = Menu, popup = Popup, seq, inMatch = false, mapLoad, title = UnityEngine.Object.FindObjectOfType<TitleScreen>() != null };
        if (op == "maplist_play") return StartMapDownload(Arg(j, "code"));
        if (op == "title")
        {
            var title = UnityEngine.Object.FindObjectOfType<TitleScreen>();
            Require(!Ready && title != null && title.startButton.isActiveAndEnabled && title.startButton.interactable && !title.playButtonClicked, "Start button unavailable");
            title!.OnPlayButtonClicked();
            return new { submitted = op };
        }
        if (op is "new_game" or "resume_save") Require(mapDownload == null, "A custom map is loading");
        if (op is "maps" or "new_game" or "resume_save") return MenuAction(op, j);
        Require(Ready && match.Length != 0, "No active match. Read state.");
        if (j.TryGetProperty("match", out var expected)) Require(expected.GetString() == match, "Stale match. Read state.");
        switch (op)
        {
            case "state": return State(j);
            case "game_controls": return Controls(j);
            case "tower_xp_state": return TowerXp(j, false);
            case "shop": return Shop();
            case "map": return MapData(j);
            case "rounds": return Rounds(j);
            case "bloons": case "threats": return Bloons(j, op == "threats");
            case "projectiles": return Projectiles(j);
            case "tower_detail": return TowerDetail(j);
            case "placements": return Placements(j);
            case "micro_status": return MicroStatus();
            case "abilities": return B.GetAllAbilities(PlayerId, false).ToList().Select(a => DescribeAbility(a, true)).ToArray();
            case "hero": return HeroInfo();
            case "emotes": return Emotes(j, false);
        }
        Require(Arg(j, "match") == match, "Missing or stale match");
        Require(!Game.instance.IsInPublicCoop(), "Public co-op controls disabled");
        if (op == "tower_xp_action") return TowerXp(j, true);
        if (op is "retry_last_round" or "confirm" or "cancel" or "acknowledge" or "next" or "resume" or "rejoin")
            return Controls(j, op);
        if (op is "restart" or "home" or "freeplay")
        {
            if (I.IsCoop || phase != "playing" || B.Simulation.GameOver || Menu != "" || Popup || op == "freeplay")
                return Controls(j, op);
            if (plan?.Running == true) plan.Stop("transition");
            if (pausedHere) { I.ResumeClock(); pausedHere = false; }
            if (op == "home") I.QuitToMainMenu();
            if (op == "restart") B.Restart();
            return new { submitted = op };
        }
        Require(phase == "playing" && !B.Simulation.GameOver, "Match ended");
        if (op == "emote") return Emotes(j, true);
        if (op is "micro" or "micro_cancel") return Micro(op, j);
        return Act(op, j);
    }

    private object MenuAction(string op, JsonElement j)
    {
        Require(!Ready && (op == "maps" || phase == "menu" && (Menu is "MainMenu" or "MainMenuUi")), "Return to the main menu first");
        var player = Game.Player;
        var maps = GameData.Instance.mapSet.StandardMaps.ToList();
        var choices = new List<object>();
        foreach (var map in maps)
        {
            bool unlocked = player.IsMapUnlocked(map.id);
            bool saved = player.Data.HasSavedMap(map.id);
            if (op == "maps")
            {
                choices.Add(new { map.id, difficulty = map.difficulty.ToString(), unlocked, saved, map.hasWater });
                continue;
            }
            if (map.id != Arg(j, "map")) continue;
            if (op == "resume_save")
            {
                Require(saved, "No save on this map");
                if (!player.Data.GetSavedMap(map.id, out var save) || !save.IsCompatible() ||
                    save.gameType != Il2CppAssets.Scripts.Models.GameType.Standard || save.mapName != map.id)
                    throw new InvalidOperationException("Not a compatible standard solo save");
                InGameData.CreateNewInstance();
                var settings = InGameData.Editable;
                settings.SetupNormalGame(map.id);
                settings.selectedDifficulty = save.mapDifficulty;
                settings.selectedMode = save.modeName;
                UI.instance.LoadGame(mapSaveData: save);
                phase = "loading";
                return new { submitted = op, map.id };
            }
            var difficulty = Arg(j, "difficulty");
            Require(difficulty is "Easy" or "Medium" or "Hard", "Invalid difficulty");
            string mode = j.TryGetProperty("mode", out var m) ? Mode(m.GetString()!) : difficulty;
            Require(mode == difficulty || mode == "Sandbox" || difficulty switch {
                "Easy" => mode is "PrimaryOnly" or "Deflation",
                "Medium" => mode is "MilitaryOnly" or "Reverse" or "Apopalypse",
                "Hard" => mode is "MagicOnly" or "DoubleMoabHealth" or "HalfCash"
                    or "AlternateBloonsRounds" or "Impoppable" or "Clicks",
                _ => false
            }, "Mode not available at that difficulty");
            Require(unlocked && player.IsModeUnlocked(map.id, difficulty, mode, false), "Map or mode locked");
            Require(!saved, "Map has a save. Use resume_save or choose a different map.");
            InGameData.CreateNewInstance();
            var data = InGameData.Editable;
            data.SetupNormalGame(map.id);
            data.selectedDifficulty = difficulty;
            data.selectedMode = mode;
            UI.instance.LoadGame();
            phase = "loading";
            return new { submitted = op, map.id, difficulty, mode };
        }
        Require(op == "maps", "Unknown map");
        return choices;
    }
}
