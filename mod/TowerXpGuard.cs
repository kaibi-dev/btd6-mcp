namespace BloonsAgent;

internal sealed class TowerXpGuard
{
    internal static bool SoloScope(bool ready, bool coop, bool playing, bool gameOver, bool popup, bool busy) =>
        ready && !coop && playing && !gameOver && !popup && !busy;
    internal static bool RouteMatches(string? id, string? selected, bool hero, long candidate, long current) =>
        !hero && !string.IsNullOrWhiteSpace(id) && id == selected && candidate != 0 && candidate == current;
    internal static int TierRank(int native, IEnumerable<int> pathTiers)
    {
        var tiers = pathTiers.OrderBy(x => x).ToArray();
        if (tiers.Length != 5 || tiers[0] is not (0 or 1) || !tiers.SequenceEqual(Enumerable.Range(tiers[0], 5))) return 0;
        return Array.IndexOf(tiers, native) + 1;
    }
    internal static bool Eligible(bool owned, bool learned, bool paragon, bool restricted, bool visible,
        float xp, int cost, int rank, bool prerequisite) =>
        owned && !learned && !paragon && !restricted && visible && cost > 0 && float.IsFinite(xp) &&
        xp >= cost && (rank == 1 || rank > 1 && prerequisite);
    internal static bool CanLearn(bool eligible, bool selected, bool price, bool button, bool route, bool pending) =>
        eligible && selected && price && button && route && !pending;
    internal static bool DisplayedPriceMatches(string? label, int cost)
    {
        if (cost <= 0 || string.IsNullOrWhiteSpace(label)) return false;
        string text = System.Text.RegularExpressions.Regex.Replace(label, "<[^>]*>", "");
        string digits = string.Concat(text.Where(char.IsDigit));
        return int.TryParse(digits, out int actual) && actual == cost;
    }
    internal static bool NativeEvent(string eventId, string method, long target, long screen, int listeners, int entries) =>
        eventId is "PointerClick" or "PointerDown" or "PointerUp" or "Submit" &&
        method == "AcquireUpgradeAsync" && screen != 0 && target == screen && listeners == 1 && entries == 1;

    private string? bound, token;
    private long expires;
    internal bool HasBinding => bound != null;
    internal string? Bind(string? signature, long now)
    {
        if (signature != bound || token != null && now >= expires)
        {
            bound = signature;
            token = signature == null ? null : Guid.NewGuid().ToString("N");
            expires = now + 15000;
        }
        return token;
    }
    internal bool Consume(string expected, string signature, long now)
    {
        if (bound != signature || token == null || token != expected || now >= expires) return false;
        token = null;
        return true;
    }
}
