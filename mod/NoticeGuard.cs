using System.Text.RegularExpressions;

namespace BloonsAgent;

// Only a single, free informational button can be acknowledged. Compare
// against the current game's own translations, never player-supplied phrases.
internal sealed class NoticeGuard
{
    internal sealed record View(string match, long popup, long button, long callback, string type,
        string title, string body, string label, bool payment, bool choice, bool spinner);
    private View? bound;
    private string? token;

    private static string Plain(string value) =>
        Regex.Replace(Regex.Replace(value, "<[^>]*>", ""), @"\s+", " ").Trim();

    internal static string? Identify(View v, bool coop, string mode, Func<string, string> lookup,
        bool soloPlaying = false, int activePopups = 0)
    {
        if (v.type != "Popup" || v.payment || v.choice || v.spinner || v.button == 0 ||
            v.title.Length > 300 || v.body.Length > 2000 || v.label.Length > 80) return null;
        bool Same(string value, string key)
        {
            string expected = lookup(key);
            return !string.IsNullOrWhiteSpace(expected) && expected != key && Plain(value) == Plain(expected);
        }
        if (Plain(v.label).ToUpperInvariant() is not ("OK" or "OKAY" or "GOT IT" or "GOT IT!") &&
            !Same(v.label, "OK")) return null;
        if (coop)
        {
            foreach (string key in new[] { "GameContinued", "GameRestarted" })
                if (Same(v.body, key + "Description") &&
                    (string.IsNullOrWhiteSpace(v.title) || Same(v.title, key + "Title"))) return key;
        }
        var id = mode.ToLowerInvariant();
        if ((id is "clicks" or "impoppable" or "halfcash" or "deflation" or "apopalypse") &&
            Same(v.title, "et_" + id + "title") && Same(v.body, "et_" + id + "description"))
            return "mode_rules";

        // Only first-time bloon/mechanics introductions during ordinary solo play.
        // No generic OK fallback, account prompts, progression choices or purchases.
        if (!coop && soloPlaying && activePopups == 1)
        {
            if (Same(v.title, "ChangeTargeting") && Same(v.body, "TargetingOptionFirstTimePopup"))
                return "bloon_tip_targeting";
            foreach (string key in new[] {
                "blackbloons", "camobloons", "camoreminder", "ceramicbloons", "fortifiedbloons",
                "leadbloons", "moabclassbloons", "purplebloons", "regrowbloons", "whitebloons", "bad", "zomg",
                "activatedabilities", "autostart", "aurabloon", "diamondbloon", "dynamitebloon",
                "glassbloon", "golden", "retributionbloon", "ringleaderbloon"
            })
                if (Same(v.title, "ft_" + key + "title") && Same(v.body, "ft_" + key + "description"))
                    return "bloon_tip_" + key;
        }
        return null;
    }

    public string? Bind(View? current)
    {
        if (current != bound)
        {
            bound = current;
            token = current == null ? null : Guid.NewGuid().ToString("N");
        }
        return token;
    }

    public bool Consume(string id)
    {
        if (token == null || id != token) return false;
        token = null;
        return true;
    }
}
