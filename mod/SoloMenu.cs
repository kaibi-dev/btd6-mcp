using Il2CppAssets.Scripts.Unity.Menu;
using Il2CppAssets.Scripts.Unity.Scenes;
using Il2CppAssets.Scripts.Unity.UI_New.Main;
using Il2CppAssets.Scripts.Unity.UI_New.Main.HeroSelect;
using Il2CppAssets.Scripts.Unity.UI_New.Main.MapSelect;
using Il2CppAssets.Scripts.Unity.UI_New.Main.DifficultySelect;
using Il2CppAssets.Scripts.Unity.UI_New.Main.ModeSelect;

namespace BloonsAgent;

public sealed partial class Agent
{
    private static bool MenuVisible(Component? value) => value != null && value.gameObject.activeInHierarchy;
    private static bool Transitioning => MenuManager.instance != null &&
        (MenuManager.instance.IsTransitioning || MenuManager.instance.IsClosingOrOpeningMenu);
    private static bool SoloMenuBusy => Transitioning ||
        CurrentMenu?.isStillLoading == true || CurrentMenu?.isAnimatingWithCallback == true;
    private static bool TitleReady(TitleScreen? title) => title != null &&
        SoloMenuGuard.Clear(MenuVisible(title), SoloMenuBusy, Popup, Ready) &&
        Usable(title.startButton) && !title.playButtonClicked;
    private static bool MainReady() => CurrentMenu?.TryCast<MainMenu>() is { } main &&
        SoloMenuGuard.IsMainReady(Menu, SoloMenuGuard.Clear(MenuVisible(main), SoloMenuBusy, Popup, Ready),
            Usable(main.playBtn), main.isUnderMaintenance, main.hasPendingSaveWarning, main.isShowingPopups);

    private object SoloMenuState(bool back)
    {
        var current = CurrentMenu;
        var title = UnityEngine.Object.FindObjectOfType<TitleScreen>();
        string screen = Menu, type = current?.GetIl2CppType().Name ?? "";
        bool clear = SoloMenuGuard.Clear(MenuVisible(current), SoloMenuBusy, Popup, Ready);
        bool typedBack = current?.TryCast<MapSelectScreen>() != null && screen == "MapSelectUI" ||
            current?.TryCast<DifficultySelectScreen>() != null && screen == "DifficultySelectUI" ||
            current?.TryCast<ModeScreen>() != null && screen == "ModeSelectUI" ||
            current?.TryCast<HeroUpgradeDetails>() != null && screen == "HeroDetailsUI";
        bool coop = (screen is "MapSelectUI" or "DifficultySelectUI" or "ModeSelectUI" or "HeroDetailsUI") &&
            InGameData.Editable != null && InGameData.Editable.selectedCoopMode;
        bool canBack = typedBack && SoloMenuGuard.SafeBack(screen, type, clear, coop);
        bool titleReady = TitleReady(title), mainReady = phase == "menu" && MainReady();
        if (back)
        {
            Require(canBack, "Current screen is not an ordinary solo menu to return from");
            MenuManager.instance!.Back();
            return new { submitted = "menu_back", screen, type };
        }
        return new { version = ModVersion, inMatch = Ready && match.Length > 0, phase, menu = screen,
            menuType = type, popup = Popup, busy = SoloMenuBusy, titleReady, mainReady, canBack,
            actions = new[] { titleReady ? "title" : null, mainReady ? "new_game" : null,
                canBack ? "menu_back" : null }.Where(a => a != null).ToArray() };
    }
}
