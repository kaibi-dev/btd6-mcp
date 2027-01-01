using Il2CppAssets.Scripts.Unity.Menu;
using Il2CppAssets.Scripts.Unity.UI_New.Upgrade;
using Il2CppAssets.Scripts.Unity.UI_New.InGame.RightMenu;
using UnityEngine.UI;
using UnityEngine.EventSystems;

namespace BloonsAgent;

public sealed partial class Agent
{
    private readonly TowerXpGuard towerXpToken = new();
    private string towerXpContext = "";
    // An uncertain permanent learning request is not repeated after closing or reopening a screen.
    // Only actual native evidence of learning clears it for this process.
    private sealed record PendingTowerXp(string tower, string id, float xp);
    private PendingTowerXp? pendingTowerXp;
    private sealed record XpRoute(EventTrigger? trigger, EventTriggerType kind, long callback);

    private static long XpPtr(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase? value) => value?.Pointer.ToInt64() ?? 0;
    private static bool XpVisible(Component? value) => value != null && value.gameObject.activeInHierarchy;
    private static bool XpLearned(UpgradeDetails u) => u.upgrade != null &&
        (Game.Player.HasUpgrade(u.upgrade.name) || u.hasUpgrade || u.HasUpgradeUnlocked);
    private static int XpRank(UpgradeDetails u, UpgradeDetails[] peers) =>
        TowerXpGuard.TierRank(u.upgrade.tier, peers.Where(x => x.upgrade.path == u.upgrade.path &&
            x.baseTowerID == u.baseTowerID).Select(x => x.upgrade.tier));
    private static bool XpRestricted(UpgradeDetails u) => u.restrictedIcon != null &&
        u.restrictedIcon.isActiveAndEnabled && u.restrictedIcon.color.a > .01f;

    private bool XpScope()
    {
        var menu = CurrentMenu;
        return TowerXpGuard.SoloScope(Ready, Ready && (I.IsCoop || Game.instance.IsInPublicCoop()),
            phase == "playing", Ready && B.Simulation.GameOver, Popup,
            MenuBusy || menu?.isStillLoading == true || menu?.isAnimatingWithCallback == true);
    }

    private void ObserveTowerXp()
    {
        if (!towerXpToken.HasBinding) return;
        string context = "";
        try { if (XpScope()) context = $"{match}:{Menu}:{XpPtr(CurrentMenu)}"; } catch { }
        if (context != towerXpContext || context == "")
        {
            towerXpToken.Bind(null, Environment.TickCount64);
            towerXpContext = context;
        }
    }

    private static XpRoute? FindXpRoute(UpgradeScreen screen, Button button)
    {
        if (EventSystem.current == null) return null;
        var candidates = new List<XpRoute>();
        foreach (var trigger in button.GetComponentsInChildren<EventTrigger>(false).ToList())
        {
            if (trigger == null || !trigger.isActiveAndEnabled || trigger.triggers == null) continue;
            var entries = trigger.triggers.ToList().Where(e => e != null && e.callback != null).ToArray();
            foreach (var entry in entries)
            {
                int count = entry.callback.GetPersistentEventCount();
                if (count == 1 && TowerXpGuard.NativeEvent(entry.eventID.ToString(),
                    entry.callback.GetPersistentMethodName(0), XpPtr(entry.callback.GetPersistentTarget(0)),
                    XpPtr(screen), count, entries.Count(e => e.eventID == entry.eventID)))
                    candidates.Add(new XpRoute(trigger, entry.eventID, XpPtr(entry.callback)));
            }
        }
        // The installed UI can bind the native AcquireUpgradeAsync handler dynamically.
        // Use that exact handler only on the verified current genuine XP button.
        return candidates.Count == 1 ? candidates[0] : candidates.Count == 0
            ? new XpRoute(null, EventTriggerType.PointerClick, XpPtr(screen)) : null;
    }

    private static void PressXp(UpgradeScreen screen, Button button, XpRoute route)
    {
        Require(Usable(button) && EventSystem.current != null, "XP button no longer available");
        var data = new PointerEventData(EventSystem.current) {
            button = PointerEventData.InputButton.Left, clickCount = 1, pointerPress = button.gameObject,
            rawPointerPress = button.gameObject, eligibleForClick = true
        };
        if (route.trigger == null)
        {
            Require(XpPtr(screen) == route.callback, "XP screen changed");
            screen.AcquireUpgradeAsync(data);
            return;
        }
        Require(route.trigger.isActiveAndEnabled, "XP trigger no longer available");
        switch (route.kind)
        {
            case EventTriggerType.PointerClick: route.trigger.OnPointerClick(data); break;
            case EventTriggerType.PointerDown: route.trigger.OnPointerDown(data); break;
            case EventTriggerType.PointerUp: route.trigger.OnPointerUp(data); break;
            case EventTriggerType.Submit: route.trigger.OnSubmit(data); break;
            default: throw new InvalidOperationException("Unknown XP trigger route");
        }
    }

    private object TowerXp(JsonElement j, bool submit)
    {
        Require(Arg(j, "match") == match, "Missing or stale match");
        long now = Environment.TickCount64;
        var menu = CurrentMenu;
        string menuName = Menu;
        bool blocked = !XpScope(), busy = now - lastMenuPress < 350;
        var actions = new Dictionary<string, Action>(StringComparer.Ordinal);
        var choices = new List<object>();
        var identities = new List<string>();
        string? tower = null, selected = null;
        float? xp = null;
        if (pendingTowerXp != null && Game.Player.HasUpgrade(pendingTowerXp.id)) pendingTowerXp = null;

        void Add(string id, Button? button)
        {
            if (!Usable(button)) return;
            identities.Add(id + ":" + XpPtr(button));
            actions[id] = () => Press(button);
        }

        if (!blocked && !busy && menuName == "TowerUpgradesUI" &&
            menu?.TryCast<UpgradeScreen>() is { } screen && XpVisible(screen))
        {
            string rawTower = screen.currTowerId;
            if (screen.initialized && screen.hasTower && !string.IsNullOrWhiteSpace(rawTower) &&
                Game.Player.HasUnlockedTower(rawTower))
            {
                tower = rawTower;
                float currentXp = Game.Player.GetTowerXP(tower);
                if (float.IsFinite(currentXp) && currentXp >= 0) xp = currentXp;
                var peers = new[] { screen.path1Upgrades, screen.path2Upgrades, screen.path3Upgrades }
                    .Where(a => a != null).SelectMany(a => a.ToList())
                    .Where(u => u != null && u.upgrade != null && !u.upgrade.IsParagon && XpVisible(u)).ToArray();
                selected = screen.selectedDetails?.upgrade?.name;
                foreach (var u in peers)
                {
                    var model = u.upgrade;
                    string id = model.name;
                    if (u.baseTowerID != tower || string.IsNullOrWhiteSpace(id) ||
                        peers.Count(x => x.upgrade.name == id) != 1) continue;
                    int rank = XpRank(u, peers);
                    bool learned = XpLearned(u);
                    bool prerequisite = rank > 1 && peers.Any(x => x.upgrade.path == model.path &&
                        x.baseTowerID == tower && XpRank(x, peers) == rank - 1 && Game.Player.HasUpgrade(x.upgrade.name));
                    bool eligible = xp != null && TowerXpGuard.Eligible(true, learned, model.IsParagon, XpRestricted(u),
                        XpVisible(u), xp.Value, model.xpCost, rank, prerequisite);
                    var sel = screen.selectedUpgrade;
                    bool exact = id == selected && sel != null && !sel.isParagon &&
                        XpPtr(screen.selectedDetails) == XpPtr(u) && XpPtr(sel.selectedDetails) == XpPtr(u);
                    bool price = exact && XpVisible(sel!.xpUnlockCost) &&
                        TowerXpGuard.DisplayedPriceMatches(sel.xpUnlockCost.text, model.xpCost);
                    bool acquire = exact && Usable(sel!.aquireButton);
                    XpRoute? route = acquire ? FindXpRoute(screen, sel!.aquireButton) : null;
                    bool learn = TowerXpGuard.CanLearn(eligible, exact, price, acquire, route != null, pendingTowerXp != null);
                    bool canSelect = id != selected && Usable(u.GetButton());
                    choices.Add(new { id, path = model.path, tier = rank, nativeTier = model.tier, xpCost = model.xpCost,
                        learned, selected = id == selected, eligible, canSelect, canLearn = learn });
                    if (canSelect) Add("select_upgrade:" + id, u.GetButton());
                    if (learn)
                    {
                        actions["learn_upgrade:" + id] = () => {
                            pendingTowerXp = new PendingTowerXp(tower, id, xp!.Value);
                            PressXp(screen, sel!.aquireButton, route!);
                        };
                        identities.Add("learn_upgrade:" + id + ":" + XpPtr(sel!.aquireButton) + ":" + route!.callback + ":" + route.kind);
                    }
                }
            }
            // A normal XP page may have no usable tower: native Back still exits it.
            actions["close_upgrades"] = () => MenuManager.instance.Back();
            identities.Add("close_upgrades:" + XpPtr(screen));
        }
        else if (!blocked && !busy && menuName == "")
        {
            var shop = UnityEngine.Object.FindObjectOfType<ShopMenu>();
            if (shop != null && XpVisible(shop) && shop.IsInitialised() && !shop.lockToTower &&
                !shop.disallowSelectingDifferentTowers && Usable(shop.upgradesButton))
            {
                var current = shop.GetSelected();
                selected = current?.GetBaseId();
                var available = shop.ActiveTowerButtons.ToList().Where(b => b != null && b.GameObject != null &&
                    b.GameObject.activeInHierarchy && !b.IsHero && b.TowerModel != null &&
                    !string.IsNullOrWhiteSpace(b.GetBaseId()) && Game.Player.HasUnlockedTower(b.GetBaseId())).ToArray();
                foreach (var item in available)
                {
                    string id = item.GetBaseId();
                    if (available.Count(b => b.GetBaseId() == id) != 1) continue;
                    bool routed = current != null && TowerXpGuard.RouteMatches(id, selected, current.IsHero, XpPtr(item), XpPtr(current));
                    choices.Add(new { id, selected = routed });
                    if (routed) Add("open_upgrades:" + id, shop.upgradesButton);
                    else
                    {
                        actions["select_upgrade_tower:" + id] = () => shop.SetSelectedButton(id);
                        identities.Add("select_upgrade_tower:" + id + ":" + XpPtr(item) + ":" + XpPtr(shop) + ":" + XpPtr(current));
                    }
                }
            }
        }
        object View(string? confirmation) => new { match, menu = menuName, busy, blocked, tower, xp, selected,
            choices, actions = confirmation != null ? actions.Keys.ToArray() : Array.Empty<string>(),
            confirmation, pendingXp = pendingTowerXp == null ? null : new { pendingTowerXp.tower, pendingTowerXp.id, pendingTowerXp.xp } };
        if (blocked || busy || actions.Count == 0)
        {
            towerXpToken.Bind(null, now);
            Require(!submit, "XP screen unavailable, busy or covered");
            return View(null);
        }
        towerXpContext = $"{match}:{menuName}:{XpPtr(menu)}";
        string signature = JsonSerializer.Serialize(new { towerXpContext, tower, xp, selected, choices,
            actions = identities.OrderBy(x => x).ToArray() });
        if (!submit) return View(towerXpToken.Bind(signature, now));
        string action = Arg(j, "action");
        Require(actions.TryGetValue(action, out var press), "Unavailable XP action. Refresh tower_xp_state.");
        Require(towerXpToken.Consume(Arg(j, "confirmation"), signature, now), "Stale XP token. Refresh tower_xp_state.");
        lastMenuPress = now;
        press!();
        Emit("tower_xp_submitted", new { action, tower, selected });
        return new { submitted = action, match, tower, selected };
    }
}
