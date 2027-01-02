using System.Text.RegularExpressions;

namespace BloonsAgent;

// A confirmation belongs to one specific button press on one screen.
// Bind the first dialog promptly, then keep it usable while the exact
// screen, popup, button callback and text stay unchanged.
internal sealed class RecoveryGuard
{
    public string Action { get; }
    public string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly string match;
    private readonly long screen, started;
    private long popup;
    private string? signature;
    internal long Callback;
    public bool Bound => popup != 0;

    public RecoveryGuard(string token, long menu, string action, long now)
    {
        match = token;
        screen = menu;
        Action = action;
        started = now;
    }

    public bool Current(string token, long menu, long now) =>
        token == match && screen == menu && now >= started && (Bound || now - started < 15000);

    public bool Matches(string token, long menu, long now, long pointer, long callback,
        string text, bool payment)
    {
        if (!Current(token, menu, now) || pointer == 0 || payment || callback == 0) return false;
        if (popup != 0) return pointer == popup && signature == text && Callback == callback;
        var label = Regex.Replace(text.ToLowerInvariant(), @"<[^>]*>|\s+", " ");
        if (Regex.IsMatch(label, @"\b(buy|pay|spend|purchase|money|store|price|cost|account|login|delete)\b|[$€£]"))
            return false;
        // Prefer the exact callback captured during the native button press.
        // Some game versions create the confirmation on a later frame.
        if (Callback != 0 ? Callback != callback : !Recognized(Action, label)) return false;
        popup = pointer;
        Callback = callback;
        signature = text;
        return true;
    }

    private static bool Recognized(string action, string label) => action switch {
        "retry_last_round" => Regex.IsMatch(label, @"\b(retry|replay|restart|retrying)\b.{0,42}\bround\b"),
        "restart" => label.Contains("restart") && !label.Contains("last round"),
        "home" => label.Contains("home") || label.Contains("main menu") || label.Contains("quit game"),
        "freeplay" => label.Contains("freeplay") || label.Contains("free play"),
        _ => false
    };

    // A live solo pause screen may expose the native restart button in any mode.
    // The caller separately checks whether that button is visible and interactable.
    public static bool CanRestartFromPause(string menu, string phase, bool coop, bool gameOver) =>
        menu == "PauseScreenUI" && phase == "playing" && !coop && !gameOver;

    // A notice on one machine may remain open while the other player
    // completes more rounds. Only the result screen represents a terminal UI.
    public static bool Restored(string phase, bool gameOver, double health, bool freeplay, bool resultScreen) =>
        !gameOver && !resultScreen && health > 0 && (phase == "defeat" || phase == "victory" && freeplay);
}
