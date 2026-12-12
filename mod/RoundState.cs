namespace BloonsAgent;

// The game model uses display numbers, while bridge round indices start at zero.
internal sealed class RoundState
{
    internal static int Start(int configured) => Math.Max(1, configured);
    internal static bool Terminal(string phase, bool gameOver) =>
        gameOver || phase is "defeat" or "victory" or "ended";

    private int? origin;
    internal void Begin(int roundTime) => origin = roundTime;
    internal void Reset() => origin = null;

    // roundTime accumulates across rounds. Capture the origin on the game callback,
    // never on the first MCP poll, which may arrive much later.
    internal int Frame(bool active, int roundTime)
    {
        if (!active) return 0;
        if (!origin.HasValue || origin > roundTime) origin = roundTime;
        return roundTime - origin.Value;
    }
}
