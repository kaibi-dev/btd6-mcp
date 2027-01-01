using Il2CppAssets.Scripts.Data;

namespace BloonsAgent;

public sealed partial class Agent
{
    private sealed record MedalEvidence(bool? player, bool? manager, int? times);
    private sealed record MedalReading(string difficulty, string mode, bool? unlocked, bool? completed,
        string status, bool legacyOnly, bool? completedWithoutLoadingSave);

    private static MedalEvidence MedalEvidenceFor(string map, string difficulty, string mode)
    {
        bool? player = null, manager = null;
        int? times = null;
        var info = Game.Player?.Data?.mapInfo;
        try { player = Game.Player!.HasCompletedMode(map, difficulty, mode, false, false); } catch { }
        try { if (info != null) manager = info.HasCompletedMode(map, difficulty, mode, false, false); } catch { }
        // Read only exact per-map, difficulty and solo mode records. Do not use
        // GetOrCreateMode/GetOrCreateDifficulty or touch saves.
        try
        {
            if (info?.maps != null && info.maps.TryGetValue(map, out var entry) && entry?.difficult != null &&
                entry.difficult.TryGetValue(difficulty, out var diff) && diff?.modes != null &&
                diff.modes.TryGetValue(mode, out var record) && record != null)
                times = record.timesCompleted;
        }
        catch { times = null; }
        return new(player, manager, times);
    }

    private static MedalReading ReadMedal(string map, string difficulty, string mode, bool mapUnlocked)
    {
        bool? unlocked = null, completed = null, noLoad = null;
        bool legacyOnly = false;
        try { unlocked = mapUnlocked && Game.Player.IsModeUnlocked(map, difficulty, mode, false); } catch { }
        if (mode != "Sandbox")
        {
            var canonical = MedalEvidenceFor(map, difficulty, mode);
            completed = SoloMapMedals.Completed(canonical.player, canonical.manager, canonical.times);
            if (mode == "Standard" && completed != true)
            {
                var legacy = MedalEvidenceFor(map, difficulty, difficulty);
                legacyOnly = SoloMapMedals.LegacyEvidence(legacy.player, legacy.manager, legacy.times);
            }
            if (mode == "Clicks" && completed == true)
                try { noLoad = Game.Player.HasCompletedMode(map, difficulty, mode, false, true); } catch { }
        }
        return new(difficulty, mode, unlocked, completed,
            mode == "Sandbox" ? "not_medal_mode" : SoloMapMedals.Status(completed, unlocked), legacyOnly, noLoad);
    }

    private object ReadMapProgress(string op, JsonElement j)
    {
        Require(!Ready && phase == "menu" && !Popup && !MenuBusy &&
            (Menu is "MainMenu" or "MainMenuUi" or "MapSelectUI"),
            "Open a clear main or map menu first");
        string? wanted = j.TryGetProperty("map", out var id) && id.ValueKind != JsonValueKind.Null
            ? id.GetString() : null;
        Require(op != "map_options" || !string.IsNullOrWhiteSpace(wanted), "Choose a map ID from maps");
        var result = new List<object>();
        int total = 0, earnedTotal = 0, unlockedTotal = 0, lockedTotal = 0, unknownTotal = 0,
            mapsWithMedal = 0, fullMaps = 0, legacyTotal = 0;
        foreach (var map in GameData.Instance.mapSet.StandardMaps.ToList())
        {
            if (wanted != null && map.id != wanted) continue;
            bool unlocked = Game.Player.IsMapUnlocked(map.id), saved = Game.Player.Data.HasSavedMap(map.id);
            var modes = new[] { "Easy", "Medium", "Hard" }.SelectMany(d => SoloMapMedals.Modes(d)
                .Select(m => ReadMedal(map.id, d, m, unlocked))).ToArray();
            var medals = modes.Where(m => m.mode != "Sandbox").ToArray();
            int earned = medals.Count(m => m.status == "completed"), playable = medals.Count(m => m.status == "uncleared"),
                inaccessible = medals.Count(m => m.status == "locked"), unknown = medals.Count(m => m.status == "unknown"),
                legacy = medals.Count(m => m.legacyOnly);
            int? nativeCount = null;
            try
            {
                var info = Game.Player.Data.mapInfo;
                if (info?.maps != null)
                    nativeCount = info.maps.TryGetValue(map.id, out var entry) && entry != null
                        ? entry.GetMedalCount(false) : 0;
            }
            catch { nativeCount = null; }
            // Preserve native count independently of canonical per-mode results.
            bool? conflict = SoloMapMedals.CountConflict(nativeCount, earned, unknown);
            if (op == "map_options")
            {
                object? saveInfo = null;
                if (saved && Game.Player.Data.GetSavedMap(map.id, out var found))
                    saveInfo = new { compatible = found.IsCompatible() &&
                        found.gameType == Il2CppAssets.Scripts.Models.GameType.Standard && found.mapName == map.id,
                        difficulty = found.mapDifficulty, mode = found.modeName };
                return new { map.id, category = map.difficulty.ToString(), unlocked, saved, saveInfo,
                    nativeMedalCount = nativeCount, medalCountConflict = conflict, modes };
            }
            result.Add(new { map.id, category = map.difficulty.ToString(), unlocked, saved,
                nativeMedalCount = nativeCount, medalCountConflict = conflict, legacyOnlyModes = legacy,
                completedModes = earned, totalMedalModes = medals.Length, unclearedUnlocked = playable,
                lockedModes = inaccessible, unknownModes = unknown, fullyCompleted = earned == medals.Length,
                modes = medals });
            total += medals.Length; earnedTotal += earned; unlockedTotal += playable; lockedTotal += inaccessible;
            unknownTotal += unknown; legacyTotal += legacy;
            if (earned > 0) mapsWithMedal++;
            if (earned == medals.Length) fullMaps++;
        }
        Require(wanted == null || result.Count == 1, "Unknown standard map ID. Read maps.");
        return new { scope = "standard_solo_medals", maps = result, totalMaps = result.Count,
            mapsWithAnyCompletion = mapsWithMedal, fullyCompletedMaps = fullMaps, totalMedalModes = total,
            completedModes = earnedTotal, unclearedUnlocked = unlockedTotal, lockedModes = lockedTotal,
            unknownModes = unknownTotal, legacyOnlyModes = legacyTotal };
    }
}
