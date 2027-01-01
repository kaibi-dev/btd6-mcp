namespace BloonsAgent;

// Native solo medals use Standard independently of difficulty. Sandbox is
// playable but never a medal. Legacy difficulty-keyed records are diagnostic only.
internal static class SoloMapMedals
{
    internal static string[] Modes(string difficulty) => difficulty switch {
        "Easy" => new[] { "Standard", "PrimaryOnly", "Deflation", "Sandbox" },
        "Medium" => new[] { "Standard", "MilitaryOnly", "Reverse", "Apopalypse", "Sandbox" },
        "Hard" => new[] { "Standard", "MagicOnly", "DoubleMoabHealth", "HalfCash",
            "AlternateBloonsRounds", "Impoppable", "Clicks", "Sandbox" },
        _ => Array.Empty<string>()
    };

    internal static bool? Completed(bool? player, bool? manager, int? times)
    {
        if (player == true || manager == true)
            return player == false || manager == false ? null : true;
        if ((times ?? 0) > 0) return null; // stored/native disagreement
        return player == false || manager == false ? false : null;
    }

    internal static bool LegacyEvidence(bool? player, bool? manager, int? times) =>
        player == true || manager == true || (times ?? 0) > 0;

    internal static string Status(bool? completed, bool? unlocked) =>
        completed == true ? "completed" : completed == null ? "unknown" :
        unlocked == true ? "uncleared" : unlocked == false ? "locked" : "unknown";

    internal static bool? CountConflict(int? native, int earned, int unknown) =>
        native == null || unknown != 0 ? null : native.Value != earned;
}
