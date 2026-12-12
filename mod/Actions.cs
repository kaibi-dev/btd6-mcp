using Il2CppAssets.Scripts.Simulation.Track;

namespace BloonsAgent;

public sealed partial class Agent
{
    private static Vector2 Point(JsonElement j)
    {
        float x = j.GetProperty("x").GetSingle(), y = j.GetProperty("y").GetSingle();
        Require(Math.Abs(x) <= 220 && Math.Abs(y) <= 160, "Outside map bounds");
        return new Vector2(x, y);
    }

    private static TowerModel Lookup(JsonElement j)
    {
        var id = Arg(j, "tower");
        return Store().FirstOrDefault(d => d.BaseId == id)
            ?? throw new ArgumentException("Not in shop. Read shop for valid tower IDs.");
    }

    private static object Placements(JsonElement j)
    {
        var d = Lookup(j);
        var points = j.GetProperty("points");
        Require(points.GetArrayLength() is >= 1 and <= 256, "Supply 1 to 256 points");
        int p = PlayerId;
        return new { d.BaseId, available = Available(d), cost = B.GetTowerCost(d, p),
            points = points.EnumerateArray().Select(Point).Select(pos =>
                new { pos.x, pos.y, valid = B.CanPlaceTowerAt(pos, d, p, ObjectId.Invalid) }).ToArray() };
    }

    private static TowerToSimulation Own(JsonElement j)
    {
        var id = j.GetProperty("id").GetUInt32();
        var t = Towers().FirstOrDefault(x => x.Id.Raw == id) ?? throw new ArgumentException("Tower no longer present");
        Require(t.owner == PlayerId && t.IsSelectable && !t.IsInputBlocked(), "Tower not controllable by this player");
        return t;
    }

    private object Act(string op, JsonElement j)
    {
        int p = PlayerId;
        double cash = B.GetAvailableCash(p);
        bool Enabled() => j.GetProperty("enabled").GetBoolean();
        if (op is not ("pause" or "speed" or "auto_start"))
            Require(!I.ClockStopped(), "Resume game before acting");
        switch (op)
        {
            case "start":
                Require(!Active(), "Round already active");
                B.StartRound();
                break;
            case "speed": B.SetFastForward(Enabled()); break;
            case "auto_start": B.SetAutoPlay(Enabled()); break;
            case "pause":
                Require(!I.IsCoop, "Solo only");
                if (Enabled() && !I.ClockStopped()) { I.StopClock(); pausedHere = true; }
                else if (!Enabled() && pausedHere) { I.ResumeClock(); pausedHere = false; }
                else Require(Enabled() == I.ClockStopped(), "Dismiss the in-game menu first");
                break;
            case "place":
            {
                var d = Lookup(j);
                var pos = Point(j);
                Require(Available(d), "Tower locked or out of inventory");
                Require(B.GetTowerCost(d, p) <= cash || B.GetFreeTowerCount(d, p) > 0, "Insufficient cash");
                Require(B.CanPlaceTowerAt(pos, d, p, ObjectId.Invalid), "Invalid placement");
                B.CreateTowerAt(p, pos, d, ObjectId.Invalid, false, null);
                break;
            }
            case "upgrade":
            {
                var t = Own(j);
                int path = Int(j, "path", -1, 0, 2);
                var offer = Offers(t).FirstOrDefault(x => x.path == path) ?? throw new ArgumentException("Path unavailable");
                Require(offer.unlocked && !offer.blocked, "Upgrade locked or blocked " + offer.reason);
                Require(offer.cost <= cash, "Insufficient cash");
                B.UpgradeTower(p, t.Id, path, 0, null);
                break;
            }
            case "level":
            {
                var t = Own(j);
                Require(t.hero != null && t.hero.level < t.hero.maxLevel && t.hero.costToLevelUp <= cash, "Level unavailable");
                B.PurchaseHeroLevelUp(p, t.Id, null);
                break;
            }
            case "sell":
            {
                var t = Own(j);
                Require(B.Model.gameMode != "Clicks" && !t.IsSellingBlocked && !t.Def.blockSelling, "Selling disabled");
                B.SellTower(p, t.Id);
                break;
            }
            case "target":
            {
                var t = Own(j);
                Require(!t.IsTargetTypeSwitchingLocked && t.Def.targetTypes.Length > 1, "No alternative target");
                B.SetNextTowerTargetType(p, t.Id, j.TryGetProperty("previous", out var back) && back.GetBoolean());
                break;
            }
            case "aim": Aim(j); break;
            case "ability": Activate(j); break;
            case "gizmo": ClickMapObject(j); break;
            case "item": BuyItem(j); break;
            case "spell": CastSpell(j); break;
            case "cursor": B.SetCursor(p, Point(j), true, false); break;
            case "collect":
                if (j.TryGetProperty("id", out _))
                {
                    var t = Own(j);
                    Require(t.GetBankAmount() > 0, "Bank empty");
                    B.CollectFromBank(p, t.Id);
                }
                else B.CollectFromAllBanks(p);
                break;
            case "remove":
            {
                var id = j.GetProperty("id").GetUInt32();
                var r = I.GetAllObjectsOfType<Removeable>().FirstOrDefault(x => x.Id.Raw == id && x.isActive)
                    ?? throw new ArgumentException("Unknown obstacle");
                Require(r.GetCost(B.Simulation) <= cash && !B.CheckForStackedTowers(r), "Insufficient cash or stacked towers");
                B.SellRemoveable(p, r);
                break;
            }
            case "request_cash_tracked": case "resolve_cash":
                return FundingAction(op, j, p);
            case "request_cash":
                Require(I.IsCoop && I.IsCoOpReady() && I.coopGame.AllPlayers.ToList().Any(
                    x => x.PlayerNumber != p && !x.IsDisconnected), "No connected teammate");
                B.RequestCash(p);
                return CashSubmitted(op, p);
            case "send_cash": case "send_cash_tracked":
                Require(I.IsCoop && I.IsCoOpReady(), "Co-op is not ready");
                int to = Int(j, "player", -1, 1, 4);
                int amount = Int(j, "amount", -1, 1, 100000000);
                Require(to != p && amount <= cash && I.coopGame.AllPlayers.ToList().Any(x => x.PlayerNumber == to && !x.IsDisconnected), "Invalid recipient or amount");
                string? requestId = op == "send_cash_tracked" ? Arg(j, "request_id") : null;
                if (requestId != null) ledger.Reserve(requestId, p, to, amount, Environment.TickCount64);
                B.SendCash(p, to, amount);
                return CashSubmitted("send_cash", p, to, amount, requestId);
            default: throw new ArgumentException("Unknown operation");
        }
        return new { submitted = op, match, seq };
    }
}
