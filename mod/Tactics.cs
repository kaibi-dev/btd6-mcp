using Il2CppAssets.Scripts.Simulation.Corvus.TowerManager;
using SimPoint = Il2CppAssets.Scripts.Simulation.SMath.Vector2;
using AbilityInput = Il2CppAssets.Scripts.Simulation.Towers.Behaviors.Abilities.CustomInputData;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace BloonsAgent;

public sealed partial class Agent
{
    private static ObjectId[]? Targets(Il2CppSystem.Object? raw)
    {
        if (raw == null) return null;
        var ids = raw.TryCast<OverclockCIData>()?.validTowerIds ??
            raw.TryCast<BloodSacrificeCIData>()?.validTowerIds ??
            raw.TryCast<DoorGunnerCIData>()?.validTowerIds ??
            raw.TryCast<RedeployCIData>()?.validTowerIds;
        return ids?.ToArray();
    }

    private static object DescribeAbility(AbilityToSimulation a, bool details)
    {
        var input = a.GetCustomInputClass();
        var raw = details && !string.IsNullOrEmpty(input) ? a.GetCustomInputData() : null;
        var target = raw?.TryCast<SelectTargetCIData>();
        var deploy = raw?.TryCast<DeployCIData>();
        return new {
            id = a.ability.Id.Raw, tower = a.TowerId.Raw, name = a.model.displayName, ready = a.IsReady,
            a.model.addedViaUpgrade, a.model.canActivateBetweenRounds, a.model.livesCost,
            enabled = a.IsEnabled, active = a.IsActive, passive = a.IsPassive,
            usable = activeAgent?.phase == "playing" && !B.Simulation.GameOver && a.IsEnabled && !a.IsPassive && a.IsReady && a.CanUseAbility() &&
                (a.model.canActivateBetweenRounds || Active()) && (a.model.livesCost <= 0 || B.GetHealth() > a.model.livesCost),
            remaining = a.CooldownRemaining, cooldown = a.CooldownTotal, charges = a.CurrentAdditionalCharges,
            input, validTowers = Targets(raw)?.Select(t => t.Raw).ToArray(),
            points = target?.numberOfPoints ?? raw?.TryCast<AmbushTechCIData>()?.numberOfPoints ??
                (deploy != null || raw?.TryCast<RedeployCIData>() != null || raw?.TryCast<RepositionTowerCIData>() != null ? 1 : (int?)null),
            range = target?.withinRange ?? deploy?.withinRange, pathRange = target?.pathSegmentRange,
            deployment = deploy?.towerModelToDeploy?.name, redeploy = raw?.TryCast<RedeployCIData>() != null
        };
    }

    private static AbilityToSimulation AbilityById(uint id) =>
        B.GetAllAbilities(PlayerId, false).ToList().FirstOrDefault(a => a.ability.Id.Raw == id) ??
            throw new ArgumentException("Ability ID no longer available");

    private static SimPoint[] Points(JsonElement j)
    {
        Vector2[] points;
        if (j.TryGetProperty("points", out var values))
        {
            Require(values.GetArrayLength() is > 0 and <= 8, "Expected 1–8 points");
            points = values.EnumerateArray().Select(Point).ToArray();
        }
        else points = j.TryGetProperty("x", out _) ? new[] { Point(j) } : Array.Empty<Vector2>();
        return points.Select(p => new SimPoint(p.x, p.y)).ToArray();
    }

    private static void CheckPoints(SelectTargetCIData? info, ObjectId owner, SimPoint[] points)
    {
        if (info == null) return;
        if (info.numberOfPoints > 0) Require(points.Length == info.numberOfPoints, $"Supply {info.numberOfPoints} points");
        foreach (var point in points)
        {
            if (info.pathSegmentRange > 0)
                Require(B.IsPathSegmentIsInRange(point.x, point.y, info.pathSegmentRange), "Choose a point closer to a path");
            if (info.withinRange > 0 && string.IsNullOrEmpty(info.withinBaseTowerId))
            {
                var origin = Towers().First(t => t.Id.Raw == owner.Raw).tower.Position;
                var delta = new Vector2(point.x - origin.X, point.y - origin.Y);
                Require(delta.magnitude <= info.withinRange, "Point outside targeting range");
            }
        }
    }

    private static void Activate(JsonElement j)
    {
        var a = AbilityById(j.GetProperty("id").GetUInt32());
        Require(a.IsReady && a.IsEnabled && !a.IsPassive && a.CanUseAbility(), "Ability not usable now");
        Require(Active() || a.model.canActivateBetweenRounds, "Ability requires an active round");
        Require(a.model.livesCost <= 0 || B.GetHealth() > a.model.livesCost, "Not enough lives");
        var input = a.GetCustomInputClass();
        var points = Points(j);
        bool hasTower = j.TryGetProperty("target", out var tower);
        if (string.IsNullOrEmpty(input))
        {
            Require(!hasTower && points.Length == 0, "This ability takes no target");
            a.Activate(PlayerId);
            return;
        }
        var raw = a.GetCustomInputData();
        var allowed = Targets(raw);
        var pointInfo = raw?.TryCast<SelectTargetCIData>();
        var data = new AbilityInput { objectIdValue = ObjectId.Invalid };
        if (allowed != null)
        {
            Require(hasTower, "Choose a target from abilities.validTowers");
            uint id = tower.GetUInt32();
            Require(allowed.Any(x => x.Raw == id), "Target no longer valid");
            data.objectIdValue = allowed.First(x => x.Raw == id);
            Require(points.Length == (raw!.TryCast<RedeployCIData>() != null ? 1 : 0),
                "Redeploy needs a destination. Other tower abilities take only target.");
            if (points.Length == 1)
            {
                var selected = Towers().First(t => t.Id.Raw == id);
                Require(B.CanPlaceTowerAt(new Vector2(points[0].x, points[0].y), selected.Def, PlayerId, selected.Id),
                    "Invalid redeploy destination");
            }
        }
        else
        {
            var count = pointInfo?.numberOfPoints ?? raw?.TryCast<AmbushTechCIData>()?.numberOfPoints ?? 1;
            Require(!hasTower && points.Length == Math.Max(1, count),
                "Provide the required map point(s) for " + input);
            var pos = new Vector2(points[0].x, points[0].y);
            if (raw?.TryCast<DeployCIData>() is { } deploy)
            {
                Require(deploy.towerModelToDeploy != null &&
                    B.CanPlaceTowerAt(pos, deploy.towerModelToDeploy, PlayerId, ObjectId.Invalid), "Invalid deployment");
                if (deploy.withinRange > 0 && string.IsNullOrEmpty(deploy.withinBaseTowerId))
                    Require((pos - new Vector2(deploy.towerPos.x, deploy.towerPos.y)).magnitude <= deploy.withinRange,
                        "Deployment out of range");
            }
            if (raw?.TryCast<RepositionTowerCIData>() is { } move)
            {
                var selected = Towers().First(t => t.Id.Raw == move.towerId.Raw);
                var origin = selected.tower.Position;
                Require(move.restrictPlacementRadius <= 0 ||
                    (pos - new Vector2(origin.X, origin.Y)).magnitude <= move.restrictPlacementRadius,
                    "Destination out of range");
                Require(B.CanPlaceTowerAt(pos, selected.Def, PlayerId, selected.Id), "Invalid destination");
            }
        }
        if (points.Length > 0)
        {
            CheckPoints(pointInfo, a.TowerId, points);
            data.vector2Value = points[0];
            if (points.Length > 1) data.vector2ValueArr = new Il2CppStructArray<SimPoint>(points);
        }
        a.ApplyCustomInputData(PlayerId, data);
    }

    private static void Aim(JsonElement j)
    {
        var tower = Own(j);
        var points = Points(j);
        Require(tower.TargetType.isActionable && points.Length > 0, "Current priority cannot accept points");
        var info = B.GetTargetTypeCustomInputData(tower.Id, tower.TargetType)?.TryCast<SelectTargetCIData>();
        CheckPoints(info, tower.Id, points);
        if (points.Length == 1) B.ApplyTargetTypeData(PlayerId, tower.Id, tower.TargetType, points[0]);
        else B.ApplyTargetTypeData(PlayerId, tower.Id, tower.TargetType, new Il2CppStructArray<SimPoint>(points));
    }

    private static void ClickMapObject(JsonElement j)
    {
        var id = j.GetProperty("id").GetUInt32();
        var gizmo = B.Simulation.Map.gizmos.ToList().FirstOrDefault(g => g.Id.Raw == id)
            ?? throw new ArgumentException("Unknown map object");
        Require(gizmo.IsInteractable() && gizmo.GetActivateCost() <= B.GetAvailableCash(PlayerId), "Unavailable or unaffordable");
        B.OnInteractWithGizmo(PlayerId, gizmo);
    }

    private static TowerToSimulation Hero() => Towers().FirstOrDefault(t => t.owner == PlayerId && t.Def.IsHero())
        ?? throw new InvalidOperationException("Place the selected hero first");

    private static object HeroInfo()
    {
        var h = Hero();
        int p = PlayerId;
        if (h.Def.BaseId == "Geraldo")
        {
            var shop = B.GetGeraldoShopInventory(p);
            return new { hero = h.Def.BaseId, items = shop.StockItems.ToList().Select(item => {
                var d = B.Model.GetGeraldoItemWithName(item.name);
                return new { item.name, item.remaining, item.used, item.replenishingFromRound, item.roundUnlockedAt,
                    cost = shop.GetModifiedCost(item.name, true), level = d?.levelUnlockedAt, betweenRounds = d?.canBeActivatedBetweenRounds };
            }).ToArray() };
        }
        if (h.Def.BaseId == "Corvus" && B.Simulation.GetCorvusManagerExists(p))
        {
            var manager = B.Simulation.GetCorvusManager(p);
            return new { hero = h.Def.BaseId, mana = B.GetCorvusAvailableManaString(p), draining = B.IsCorvusManaDraining(p),
                stunned = B.IsCorvusStunned(p), spells = Enum.GetValues<CorvusSpellType>()
                    .Where(type => type != CorvusSpellType.None).Select(type => {
                        var d = manager.LookupSpellByType(type)?.corvusSpellModel;
                        var s = B.GetCorvusSpellStatus(type, p);
                        return new { spell = type.ToString(), cost = d?.initialManaCost, level = d?.unlocksAtLevel,
                            s.canSpellBeCast, s.isActive, s.cooldownPercent, s.activeDurationRemainingPercent };
                    }).ToArray() };
        }
        return new { hero = h.Def.BaseId, stats = TowerInfo(h) };
    }

    private static void BuyItem(JsonElement j)
    {
        int p = PlayerId;
        var h = Hero();
        Require(h.Def.BaseId == "Geraldo", "Requires Geraldo");
        string name = Arg(j, "item");
        var shop = B.GetGeraldoShopInventory(p);
        var item = shop.StockItems.ToList().FirstOrDefault(x => x.name == name);
        Require(item != null && item.remaining > 0 && !shop.HasHitMaxPurchaseLimit(name), "Out of stock");
        var d = B.Model.GetGeraldoItemWithName(name);
        Require(d != null && h.hero.level >= d.levelUnlockedAt && (Active() || d.canBeActivatedBetweenRounds), "Item unavailable");
        Require(shop.GetModifiedCost(name, true) <= B.GetAvailableCash(p), "Insufficient cash");
        var point = Point(j);
        Require(B.CheckGeraldoPurchaseLocation(point, p, d!), "Invalid item location");
        B.PurchaseGeraldoItem(p, point, d!);
    }

    private static void CastSpell(JsonElement j)
    {
        int p = PlayerId;
        Require(Hero().Def.BaseId == "Corvus" && B.Simulation.GetCorvusManagerExists(p), "Requires Corvus");
        string name = Arg(j, "spell");
        if (!Enum.TryParse<CorvusSpellType>(name, out var type) || type.ToString() != name ||
            !Enum.IsDefined(type) || type == CorvusSpellType.None) throw new ArgumentException("Unknown spell");
        var model = B.Simulation.GetCorvusManager(p).LookupSpellByType(type)?.corvusSpellModel;
        var status = B.GetCorvusSpellStatus(type, p);
        Require(model != null && !B.IsCorvusStunned(p) && (status.canSpellBeCast || status.isActive), "Spell unavailable");
        B.ActivateCorvusSpell(p, model!);
    }
}
