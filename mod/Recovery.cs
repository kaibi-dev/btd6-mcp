using HarmonyLib;
using Il2CppAssets.Scripts.Unity.Menu;
using Il2CppAssets.Scripts.Unity.UI_New.Coop;
using Il2CppAssets.Scripts.Unity.UI_New.GameOver;
using Il2CppAssets.Scripts.Unity.UI_New.LevelUp;
using Il2CppAssets.Scripts.Unity.UI_New.Pause;
using Il2CppAssets.Scripts.Unity.UI_New.Popups;
using UnityEngine.UI;

namespace BloonsAgent;

public sealed partial class Agent
{
    private RecoveryGuard? pendingMenu;
    private readonly NoticeGuard notices = new();
    private sealed record PopupTrace(string kind, string type, bool payment, bool choice, bool enabled);
    private PopupTrace? lastPopup;
    private long nextRecoveryCheck, restoredSince, lastMenuPress;
    private int recoveries;
    [ThreadStatic] private static RecoveryGuard? pressing;

    [HarmonyPatch(typeof(PopupScreen), nameof(PopupScreen.ShowPopup))]
    private static class CaptureConfirmation
    {
        [HarmonyPrefix]
        private static void Prefix(PopupScreen.ReturnCallback __3)
        {
            if (pressing != null && __3 != null) pressing.Callback = __3.Pointer.ToInt64();
        }
    }

    // The host can get OnDefeat without a matching OnRestart after a co-op
    // checkpoint restore. Sample the actual simulation on both clients.
    private void ObserveRecovery()
    {
        long now = Environment.TickCount64;
        if (match == "" || now < nextRecoveryCheck) return;
        nextRecoveryCheck = now + 100;
        try
        {
            if (!Ready) { restoredSince = 0; return; }
            if (Popup) _ = ControlSnapshot(default);
            else
            {
                notices.Bind(null);
                TracePopup(null);
                if (pendingMenu?.Bound == true) pendingMenu = null;
            }
            bool over = B.Simulation.GameOver;
            if (phase == "playing")
            {
                if (over && B.GetHealth() <= 0) Finish("defeat");
                else if ((over || B.GetHealth() <= 0 || I.ClockStopped()) &&
                    CurrentMenu?.TryCast<SummaryScreen>() is { } screen)
                    Finish(screen.IsVictoryScreen ? "victory" : "defeat");
                return;
            }
            if (!RecoveryGuard.Restored(phase, over, B.GetHealth(), I.IsFreePlay,
                CurrentMenu?.TryCast<SummaryScreen>() != null))
            {
                restoredSince = 0;
                return;
            }
            if (restoredSince == 0) { restoredSince = now; return; }
            if (now - restoredSince < 300) return;
            var previous = phase;
            phase = "playing";
            restoredSince = 0;
            pendingMenu = null;
            pausedHere = false;
            if (!Active()) rounds.Reset();
            if (previous == "defeat")
            {
                lastRequest = lastTransfer = null;
                ledger.Invalidate();
                foreach (var item in delivery.Queue.Where(i => i.Packet.kind is "cash" or "fulfilled" or "cancelled").ToArray())
                    delivery.Cancel(item.Packet.nonce, item.Packet.to);
            }
            var data = new { previous, round = B.GetCurrentRound() + 1, recoveries = ++recoveries, popup = Popup };
            Emit("play_resumed", data);
            Log("play_resumed", data);
        }
        catch (Exception e)
        {
            restoredSince = 0;
            nextRecoveryCheck = now + 1000;
            Log("recovery_observation_error", new { error = e.GetType().Name });
        }
    }

    private static bool MenuBusy => MenuManager.instance == null || MenuManager.instance.IsTransitioning ||
        MenuManager.instance.IsClosingOrOpeningMenu;
    private static bool Visible(GameObject? obj) => obj != null && obj.activeInHierarchy;
    private static Button? PopupButton(GameObject? obj) => !Visible(obj) ? null :
        obj!.GetComponent<Button>() ?? obj.GetComponentInChildren<Button>() ?? obj.GetComponentInParent<Button>();

    private void TracePopup(PopupTrace? trace)
    {
        if (lastPopup == trace) return;
        var name = trace == null ? "popup_closed" : lastPopup == null ? "popup_opened" : "popup_changed";
        var data = new { player = PlayerId, dialog = trace ?? lastPopup };
        lastPopup = trace;
        Emit(name, data);
        Log(name, data);
    }

    private static string? SafeLabel(string value, int limit)
    {
        if (value.Length > limit || System.Text.RegularExpressions.Regex.IsMatch(value,
            @"(?i)account|sign[ -]?in|log[ -]?in|password|privacy|email|passcode|linking|https?://|@|\d{9}")) return null;
        return value;
    }

    private object ControlSnapshot(JsonElement j)
    {
        try { return Controls(j); }
        catch (Exception e) { return new { unavailable = e.GetType().Name }; }
    }

    private object Controls(JsonElement j, string? action = null)
    {
        var menu = CurrentMenu;
        var summary = menu?.TryCast<SummaryScreen>();
        var solo = menu?.TryCast<DefeatScreen>();
        var team = menu?.TryCast<CoopDefeatScreen>();
        var victory = menu?.TryCast<VictoryScreen>();
        var coopVictory = menu?.TryCast<CoopVictoryScreen>();
        var pause = menu?.TryCast<PauseScreen>();
        long now = Environment.TickCount64;
        long pointer = menu?.Pointer.ToInt64() ?? 0;
        bool busy = MenuBusy || now - lastMenuPress < 350;
        bool blocked = Game.instance.IsInPublicCoop();
        bool payment = Visible(solo?.retryLastRoundMMCostPanel) || Visible(team?.retryLastRoundMMCostPanel);
        if (pendingMenu?.Current(match, pointer, now) != true || pendingMenu.Bound && !Popup) pendingMenu = null;
        var commands = new Dictionary<string, Action>();
        void Add(string name, Button? button, bool allowed = true)
        {
            if (allowed && Usable(button)) commands[name] = () => Press(button);
        }
        object? dialog = null;
        string? confirmation = null;
        string? notice = null;
        bool boundNotice = false;
        if (Popup)
        {
            if (PopupScreen.instance.TryGetActivePopup(out var pop) && pop != null && pop.IsActive)
            {
                var reconnect = pop.TryCast<CoopDisconnectedPopup>();
                if (reconnect != null) Add("rejoin", reconnect.rejoinButton, I.IsCoop);
                bool paid = Visible(pop.cashObj) || Visible(pop.currentCashInfo);
                bool choice = Visible(pop.cancelObj);
                var title = pop.title?.text ?? "";
                var body = pop.body?.text ?? "";
                var label = pop.okText?.text ?? "";
                long callback = pop.confirmCallback?.Pointer.ToInt64() ?? pop.AsyncConfirmCallback?.Pointer.ToInt64() ?? 0;
                var ok = PopupButton(pop.okObj);
                var type = pop.GetIl2CppType().Name;
                var view = new NoticeGuard.View(match, pop.Pointer.ToInt64(), ok?.Pointer.ToInt64() ?? 0,
                    callback, type, title, body, label, paid, choice, Visible(pop.spinnerObj));
                bool soloPlaying = !I.IsCoop && phase == "playing" && pendingMenu == null;
                int activePopups = soloPlaying ? PopupScreen.instance.AllActivePopups().ToList().Count : 0;
                notice = NoticeGuard.Identify(view, I.IsCoop, B.Model.gameMode,
                    key => PopupScreen.Locs?.GetText(key) ?? "", soloPlaying, activePopups);
                if (notice != null && !blocked)
                {
                    boundNotice = true;
                    confirmation = notices.Bind(view);
                    if (confirmation != null) Add("acknowledge", ok);
                }
                else if (pendingMenu?.Matches(match, pointer, now, view.popup, callback,
                    string.Join(" ", title, body, label), paid) == true)
                {
                    confirmation = pendingMenu.Id;
                    Add("confirm", ok);
                    Add("cancel", PopupButton(pop.cancelObj));
                }
                string kind = notice ?? (reconnect != null ? "rejoin" : paid ? "payment" :
                    confirmation != null ? "confirmation" : view.spinner ? "waiting" : "review");
                bool readable = !paid && type == "Popup" && SafeLabel(title + " " + body, 2301) != null;
                dialog = new { kind, type, title = readable ? SafeLabel(title, 300) : null,
                    body = readable ? SafeLabel(body, 2000) : null, label = readable ? SafeLabel(label, 80) : null,
                    cancel = readable && choice ? SafeLabel(pop.cancelText?.text ?? "", 80) : null,
                    payment = paid, choice, okEnabled = Usable(ok), action = notice != null ? "acknowledge" :
                        confirmation != null ? pendingMenu?.Action : null };
                TracePopup(new(kind, type, paid, choice, Usable(ok)));
            }
            else
            {
                dialog = new { kind = "loading" };
                TracePopup(new("loading", "", false, false, false));
            }
        }
        else if (team != null || solo != null)
        {
            Add("retry_last_round", team?.retryLastRoundButton ?? solo?.retryLastRoundButton,
                !payment && (team == null || team.canRetryLastRound && !team.disableButtons));
            Add("restart", team?.restartButton ?? solo?.restartButton, team == null || !team.disableButtons);
            Add("home", summary?.homeBtn);
        }
        else if (victory != null || coopVictory != null)
        {
            Add("next", coopVictory?.nextButton ?? victory?.nextButtonContainer?.GetComponentInChildren<Button>());
            Add("freeplay", coopVictory?.freeplayButton ?? victory?.freePlayBtn,
                coopVictory == null || !coopVictory.disableFreeplayButton);
            Add("home", summary?.homeBtn);
        }
        else if (pause != null)
        {
            Add("resume", pause.continueButton);
            Add("home", pause.homeButton);
            Add("restart", pause.restartButton, B.Model.gameMode == "Clicks");
        }
        else if (menu?.TryCast<LevelUpScreen>() is { } level) commands["next"] = level.OpenNextUnlockScreen;
        else if (menu?.TryCast<LevelUpKnowledgeScreen>() is { } knowledge) commands["next"] = knowledge.OnClick;
        else if (menu?.TryCast<LevelUpMonkeyMoneyScreen>() is { } money) commands["next"] = money.OnClick;
        if (!boundNotice) notices.Bind(null);
        if (busy || blocked) commands.Clear();
        if (action == null)
            return new { match, phase, menu = Menu, popup = Popup, busy, blocked, recoveries, gameOver = B.Simulation.GameOver,
                actions = commands.Keys.ToArray(), confirmation, dialog, pending = pendingMenu?.Action,
                retryCostPanel = payment, canRetryLastRound = commands.ContainsKey("retry_last_round"),
                continueCost = Usable(solo?.continueButton ?? team?.continueButton) ?
                    summary?.summaryScreenData?.continuePrice?.ValueInt : null,
                finalRound = summary?.summaryScreenData?.finalRound + 1 };

        if (!commands.TryGetValue(action, out var submit))
            throw new InvalidOperationException("Control unavailable, covered, priced or still animating. Refresh game_controls.");
        string? requested = null;
        if (action == "acknowledge")
        {
            Require(notice != null && notices.Consume(Arg(j, "confirmation")), "Stale notice. Refresh game_controls.");
            requested = notice;
        }
        else if (action is "confirm" or "cancel")
        {
            Require(confirmation != null && Arg(j, "confirmation") == confirmation, "Stale confirmation");
            requested = pendingMenu!.Action;
            pendingMenu = null;
        }
        else pendingMenu = action is "retry_last_round" or "restart" or "freeplay" or "home" ?
            new RecoveryGuard(match, pointer, action, now) : null;
        var record = new { action, requested, round = B.GetCurrentRound() + 1, player = PlayerId };
        var token = match;
        string? request = pendingMenu?.Id;
        lastMenuPress = now;
        pressing = pendingMenu;
        try { submit(); }
        catch { pendingMenu = null; throw; }
        finally { pressing = null; }
        Emit("control_submitted", record);
        Log("control_submitted", record);
        return new { submitted = action, match = token, request, requested };
    }
}
