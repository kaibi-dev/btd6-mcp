using Il2CppAssets.Scripts.Simulation.Track;

namespace BloonsAgent;

public sealed partial class Agent
{
    private static IEnumerable<TowerToSimulation> Towers() =>
        I.GetAllTowerToSim().Where(t => t != null && !t.destroyed);

    private static bool Active()
    {
        B.GetRoundDisplayInfo(out _, out bool active, out _);
        return active && !RoundState.Terminal(activeAgent?.phase ?? "", B.Simulation.GameOver);
    }

    private object State(JsonElement j)
    {
        bool compact = j.TryGetProperty("compact", out var c) && c.GetBoolean();
        int p = PlayerId;
        bool terminal = RoundState.Terminal(phase, B.Simulation.GameOver);
        bool active = !terminal && Active();
        var rawLives = B.GetHealth();
        var summary = new Dictionary<string, int>();
        if (!compact)
        {
            foreach (var b in I.GetBloons())
            {
                string name = b.bloonModel.name;
                summary[name] = summary.GetValueOrDefault(name) + 1;
            }
        }
        return new {
            version = ModVersion, inMatch = true, match, seq, phase, menu = Menu, popup = Popup,
            recoveries, gameOver = B.Simulation.GameOver,
            controls = terminal || Popup || Menu != "" ? ControlSnapshot(j) : null,
            map = B.GetMapName(), difficulty = B.GetDifficultyName(), mode = B.Model.gameMode,
            customMapCode = InGameData.CurrentGame?.playerContentInfo?.contentType == Il2CppNinjaKiwi.GUTS.Models.ContentBrowser.ContentType.Map
                ? InGameData.CurrentGame.playerContentInfo.id : null,
            round = B.GetCurrentRound() + 1, endRound = B.GetEndRound() + 1, active, terminal,
            paused = I.ClockStopped(), pausedHere, fast = Clock.FastForwardActive,
            autoStart = B.Simulation.autoPlay, freeplay = I.IsFreePlay,
            lives = phase == "defeat" ? 0 : Math.Max(0, rawLives), rawLives,
            shield = B.GetShield(), cash = B.GetCash(p), availableCash = B.GetAvailableCash(p),
            player = p, coop = I.IsCoop, players = B.GetPlayerCount(), hero = I.SelectedHero,
            coopCash = I.IsCoop && !Game.instance.IsInPublicCoop() ? CashStatus() : null,
            team = I.IsCoop && I.coopGame != null ? I.coopGame.AllPlayers.ToList().Select(x => new {
                player = x.PlayerNumber, hero = x.Info?.hero, disconnected = x.IsDisconnected,
                cash = B.IsCashManagerSetupForPlayer(x.PlayerNumber) ? B.GetCash(x.PlayerNumber) : (double?)null
            }).ToArray() : null,
            towers = compact ? null : Towers().Select(TowerInfo).ToArray(),
            abilities = compact ? null : B.GetAllAbilities(p, false).ToList().Select(a => DescribeAbility(a, false)).ToArray(),
            micro = plan?.State, tick = B.Simulation.time.elapsed, frame = rounds.Frame(active, B.Simulation.roundTime.elapsed),
            chimps = B.Model.gameMode == "Clicks", startRound = RoundState.Start(B.Model.startRound),
            bloons = compact ? null : summary, chatSeq
        };
    }

    private static object TowerInfo(TowerToSimulation t)
    {
        var d = t.Def;
        var h = t.hero;
        return new {
            id = t.Id.Raw, tower = d.BaseId, model = d.name, t.owner, x = t.tower.Position.X, y = t.tower.Position.Y,
            d.range, tiers = d.tiers?.ToArray(), target = t.TargetType?.id,
            targets = d.targetTypes?.Select(x => x.id).ToArray(),
            t.worth, t.sellFor, t.damageDealt, t.pops, t.cashEarned,
            bank = d.BaseId == "BananaFarm" ? t.GetBankAmount() : 0,
            camo = t.tower.CanTargetCamo(), d.ignoreBlockers, d.isGlobalRange, canAim = t.TargetType?.isActionable,
            canSell = B.Model.gameMode != "Clicks" && !t.IsSellingBlocked && !d.blockSelling && t.IsSelectable, stunned = t.IsStunned,
            hero = h == null ? null : new { h.level, h.maxLevel, h.relativeXp, h.relativeXpForNextLevel, h.costToLevelUp },
            upgrades = Offers(t).ToArray()
        };
    }

    private sealed record Offer(int path, int tier, string name, float cost, bool unlocked, bool blocked, string reason);
    private static IEnumerable<Offer> Offers(TowerToSimulation t)
    {
        if (t.Def.IsHero() || t.IsNotUpgradeable || t.Def.upgrades == null) yield break;
        foreach (var next in t.Def.upgrades)
        {
            var u = B.Model.GetUpgrade(next.upgrade);
            if (u == null || u.path is < 0 or > 2) continue;
            int path = u.path;
            int level = t.Def.tiers[path] + 1;
            bool blocked = t.IsUpgradeBlocked(path, level, out string reason);
            yield return new(path, level, next.upgrade, t.GetUpgradeCost(path, level, -1, false),
                Game.Player.HasUpgrade(next.upgrade), blocked, reason);
        }
    }

    private static IEnumerable<TowerModel> Store()
    {
        foreach (var item in B.Model.towerSet)
        {
            var d = B.Model.GetTowerFromId(item.towerId);
            if (d != null && !d.IsHero() && !d.isSubTower && d.tier == 0) yield return d;
        }
        if (!string.IsNullOrEmpty(I.SelectedHero))
        {
            var h = B.Model.GetHeroWithNameAndLevel(I.SelectedHero, 1);
            if (h != null) yield return h;
        }
    }
    private static bool Available(TowerModel d) =>
        (d.IsHero() || Game.Player.HasUnlockedTower(d.BaseId)) && B.HasTowerInventory(d, PlayerId);

    private static object Shop() => Store().Select(d => new {
        tower = d.BaseId, model = d.name, hero = d.IsHero(), available = Available(d),
        remaining = B.GetTowerInventoryRemaining(d, PlayerId) >= int.MaxValue ? (float?)null : B.GetTowerInventoryRemaining(d, PlayerId),
        price = B.GetTowerCost(d, PlayerId),
        free = B.GetFreeTowerCount(d, PlayerId), d.range, radius = d.radius,
        areas = d.areaTypes?.Select(a => a.ToString()).ToArray()
    }).ToArray();

    private static object TowerDetail(JsonElement j)
    {
        uint id = j.GetProperty("id").GetUInt32();
        var t = Towers().FirstOrDefault(t => t.Id.Raw == id) ?? throw new ArgumentException("Unknown tower");
        return new {
            stats = TowerInfo(t),
            buffs = t.GetTowerBuffsFromSim().ToList().Select(b => new {
                name = b.buffIndicator?.buffName, b.canCurrentlyBuff, b.availableBuffCount, b.unavailableBuffCount
            }).ToArray(),
            attacks = t.tower.towerModel.GetAttackModels().Select(a => new {
                a.name, a.range, weapons = a.weapons?.Select(w => new {
                    w.name, w.rate, projectile = w.projectile?.name, pierce = w.projectile?.pierce,
                    damage = w.projectile?.GetDamageModel()?.damage
                }).ToArray()
            }).ToArray()
        };
    }

    private static object Projectiles(JsonElement j)
    {
        int offset = Int(j, "offset", 0, 0, 1000000);
        int limit = Int(j, "limit", 100, 1, 500);
        var live = I.GetProjectiles();
        var items = live.Skip(offset).Take(limit).Select(p => new {
            id = p.Id.Raw, tower = p.EmittedByTowerId.Raw, p.projectileModel.name, p.pierce,
            x = p.Position.X, y = p.Position.Y
        }).ToArray();
        return new { offset, total = live.Count, items };
    }

    private static object Bloons(JsonElement j, bool threats)
    {
        int offset = Int(j, "offset", 0, 0, 1000000);
        int limit = Int(j, "limit", 100, 1, 500);
        var live = I.GetBloons();
        var items = live.Skip(offset).Take(threats ? live.Count : limit).Select(b => {
            var m = b.bloonModel;
            var v = b.Position.data;
            return new { id = b.Id.Raw, m.name, hp = b.Health, v.x, v.y, distance = b.DistanceTraveled,
                path = b.path?.def?.pathId, pathLength = b.path?.Length, leakDamage = b.GetModifiedTotalLeakDamage(), m.speed, m.isCamo, m.isGrow, m.isFortified, m.isMoab, m.isBoss };
        }).ToArray();
        if (threats)
        {
            limit = Int(j, "limit", 12, 1, 50);
            return new { tick = B.Simulation.time.elapsed, total = live.Count,
                lanes = items.GroupBy(b => b.path).Select(group => new {
                    path = group.Key, count = group.Count(), hp = group.Sum(x => (double)x.hp),
                    leakDamage = group.Sum(x => (double)x.leakDamage),
                    camo = group.Count(x => x.isCamo), moabs = group.Count(x => x.isMoab),
                    leaders = group.OrderBy(x => (x.pathLength ?? float.MaxValue) - x.distance).Take(limit).ToArray()
                }).ToArray() };
        }
        return new { offset, total = live.Count, items };
    }

    private static object Rounds(JsonElement j)
    {
        var rounds = B.Model.roundSet.rounds;
        int start = Int(j, "start", B.GetCurrentRound() + 1, 1, rounds.Length);
        int count = Int(j, "count", 3, 1, 20);
        return Enumerable.Range(start, Math.Min(count, rounds.Length - start + 1))
            .Select(n => new { round = n, groups = rounds[n-1].groups.Select(g =>
                new { g.bloon, g.count, g.start, g.end }).ToArray() }).ToArray();
    }

    private static object MapData(JsonElement j)
    {
        int stride = Int(j, "stride", 1, 1, 100);
        var map = B.Model.map;
        var live = B.Simulation.Map;
        var paths = live.pathManager.paths.ToList().Select(lane => {
            var path = lane.def;
            return new { path.name, path.pathId, lane.isActive, lane.isHidden, length = lane.Length,
            lane.hasBloons, lane.hasMoabs, lane.onlyHasCamo,
            spawn = new[] { path.spawnPoint.x, path.spawnPoint.y }, leak = new[] { path.leakPoint.x, path.leakPoint.y },
            points = path.points.Where((_, i) => i % stride == 0 || i == path.points.Length - 1)
                .Select(pt => new [] {pt.point.x, pt.point.y}).ToArray() }; }).ToArray();
        var areas = j.TryGetProperty("areas", out var a) && a.GetBoolean() ?
            map.areas.Select(area => new { area.name, type = area.type.ToString(), area.isBlocker, area.isDisabled,
                points = area.polygon?.points.Select(pt => new [] {pt.x, pt.y}).ToArray(),
                holes = area.holes?.Select(h => h.points.Select(pt => new [] {pt.x, pt.y}).ToArray()).ToArray()
            }).ToArray() : null;
        var obstacles = I.GetAllObjectsOfType<Removeable>().Where(r => r.isActive).Select(r => new {
            id = r.Id.Raw, r.removeableModel.name, price = r.GetCost(B.Simulation),
            x = r.removeableModel.position.x, y = r.removeableModel.position.y
        }).ToArray();
        var gizmos = live.gizmos?.ToList().Where(g => g?.gizmoModel != null).Select(g => new {
            id = g.Id.Raw, g.gizmoModel.name, g.gizmoModel.areaName, canUse = g.IsInteractable(), price = g.GetActivateCost(),
            x = g.gizmoModel.position.x, y = g.gizmoModel.position.y
        }).ToArray();
        var blockers = map.blockers?.Where(b => b != null && !b.isDisabled).Select(b => new {
            x = b.circle.position.x, y = b.circle.position.y, b.circle.radius
        }).ToArray();
        var coop = I.IsCoop ? live.GetSelectedCoopLayoutModel() : null;
        var zones = coop?.areaModels?.Select(zone => new {
            zone.areaIndex, x = zone.marker.x, y = zone.marker.y,
            points = zone.polygon?.points.Select(pt => new[] {pt.x, pt.y}).ToArray(),
            holes = zone.holes?.Select(h => h.points.Select(pt => new[] {pt.x, pt.y}).ToArray()).ToArray()
        }).ToArray();
        var validZones = I.IsCoop ? B.Simulation.GetInputManager(PlayerId)?.validCoopAreas?.ToArray() : null;
        var restrictions = B.Model.towerTierRestrictions?.Select(t => new { t.towerBaseId, t.path, t.tier, t.maxCountModifier }).ToArray();
        return new { map = B.GetMapName(), paths, areas, obstacles, gizmos, blockers, zones, validZones, restrictions };
    }
}
