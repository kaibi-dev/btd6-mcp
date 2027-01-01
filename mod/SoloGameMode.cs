namespace BloonsAgent;

// Standard is the native mode ID, independently of the selected difficulty.
// Keep earlier clients' matching difficulty aliases, but never load those IDs.
internal static class SoloGameMode
{
    internal static string? Resolve(string difficulty, string? requested)
    {
        if (difficulty is not ("Easy" or "Medium" or "Hard")) return null;
        string mode = requested == null || requested == difficulty ||
            requested.Equals("Standard", StringComparison.OrdinalIgnoreCase)
            ? "Standard" : requested.Equals("CHIMPS", StringComparison.OrdinalIgnoreCase)
                ? "Clicks" : requested;
        return (mode is "Standard" or "Sandbox" || difficulty switch {
            "Easy" => mode is "PrimaryOnly" or "Deflation",
            "Medium" => mode is "MilitaryOnly" or "Reverse" or "Apopalypse",
            "Hard" => mode is "MagicOnly" or "DoubleMoabHealth" or "HalfCash"
                or "AlternateBloonsRounds" or "Impoppable" or "Clicks",
            _ => false
        }) ? mode : null;
    }
}
