namespace BloonsAgent;

internal static class SoloMenuGuard
{
    internal static bool Clear(bool visible, bool busy, bool popup, bool inMatch) =>
        visible && !busy && !popup && !inMatch;

    internal static bool SafeBack(string menu, string type, bool clear, bool coop) =>
        clear && !coop && ((menu == "MapSelectUI" && type == "MapSelectScreen") ||
            (menu == "DifficultySelectUI" && type == "DifficultySelectScreen") ||
            (menu == "ModeSelectUI" && type == "ModeScreen") ||
            (menu == "HeroDetailsUI" && type == "HeroUpgradeDetails"));

    internal static bool IsMainReady(string menu, bool clear, bool playEnabled, bool maintenance, bool saveWarning, bool showingPopups) =>
        (menu is "MainMenu" or "MainMenuUi") && clear && playEnabled && !maintenance && !saveWarning && !showingPopups;
}
