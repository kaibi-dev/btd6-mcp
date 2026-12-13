using Il2CppAssets.Scripts.Models.ContentBrowser;
using Il2CppAssets.Scripts.Models.ServerEvents;
using Il2CppAssets.Scripts.Unity.UI_New;
using Il2CppAssets.Scripts.Unity.UI_New.ChallengeEditor;
using Il2CppNinjaKiwi.GUTS.Models.ContentBrowser;
using ContentType = Il2CppNinjaKiwi.GUTS.Models.ContentBrowser.ContentType;
using InfoTask = Il2CppSystem.Threading.Tasks.Task<Il2CppSystem.Collections.Generic.List<Il2CppNinjaKiwi.GUTS.Models.ContentBrowser.PlayerContentInfo>>;

namespace BloonsAgent;

public sealed partial class Agent
{
    // Keep native tasks alive and only read completed results on Unity's main thread.
    private sealed class MapDownload(string code, InfoTask lookup)
    {
        public readonly string Code = code;
        public readonly InfoTask Lookup = lookup;
        public readonly long Deadline = Environment.TickCount64 + 45000;
        public PlayerContentInfo? Info;
        public Il2CppSystem.Threading.Tasks.Task<IContentBrowserData>? Data;
    }

    private MapDownload? mapDownload;
    private object? mapLoad;

    private void CheckMapMenu()
    {
        Require(!Ready && phase == "menu" && Menu is "MainMenu" or "MainMenuUi",
            "Custom maps require the main menu");
        Require(!Popup, "Dismiss the game popup first");
    }

    private static void CheckMapSave(string code)
    {
        Require(PlayerContentManager.GetPlayerContentSaveData(code, ContentType.Map) == null,
            "This custom map already has a save. Resume it in the game.");
        Require(PlayerContentManager.HasFreePlayerContentMapSaveSlots(ContentType.Map),
            "No free custom map save slot. Manage saves in the game.");
    }

    private object StartMapDownload(string code)
    {
        Require(code.Length == 7 && code.All(c => c is >= 'A' and <= 'Z'), "Expected a seven-letter map code");
        CheckMapMenu();
        Require(mapDownload == null, "A custom map is already loading. Check state.");
        CheckMapSave(code);
        var ids = new Il2CppSystem.Collections.Generic.List<string>();
        ids.Add(code);
        var query = ContentBrowserQueries.GetContentByIds(ContentType.Map,
            ids.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<string>>());
        mapDownload = new MapDownload(code, query);
        mapLoad = new { code, status = "lookup" };
        return new { submitted = "maplist_play", code };
    }

    private void PollMapDownload()
    {
        if (mapDownload is not { } job) return;
        var code = job.Code;
        try
        {
            CheckMapMenu();
            Require(Environment.TickCount64 < job.Deadline, "Custom map download timed out");
            if (job.Data == null)
            {
                if (!job.Lookup.IsCompleted) return;
                Require(!job.Lookup.IsFaulted && !job.Lookup.IsCanceled, "Map lookup failed");
                var results = job.Lookup.Result;
                Require(results != null && results.Count == 1, "Map not found in the game browser");
                var info = results![0];
                Require(info != null && info.id == code && info.contentType == ContentType.Map &&
                        !info.isDeleted && !info.isPending, "Map is unavailable");
                job.Info = info;
                job.Data = ContentDownloads.DownloadAsync(code, ContentType.Map);
                mapLoad = new { code, status = "downloading" };
                return;
            }
            if (!job.Data.IsCompleted) return;
            Require(!job.Data.IsFaulted && !job.Data.IsCanceled, "Map download failed");
            var map = job.Data.Result?.TryCast<MapEditorModel>()?.customMapModel;
            Require(map != null && map.GetValidationResults().IsValid, "Invalid custom map");
            CheckMapSave(code);
            mapDownload = null;
            InGameData.CreateNewInstance();
            InGameData.Editable.SetupMapEditorPlayMode(map, "Clicks", "Hard", ChallengeType.CustomMapPlay, job.Info);
            mapLoad = new { code, status = "loading" };
            phase = "loading";
            UI.instance.LoadGame();
        }
        catch (Exception e)
        {
            mapDownload = null;
            if (!Ready && phase == "loading") phase = "menu";
            var reason = e is InvalidOperationException ? e.Message : "Game could not load the custom map";
            mapLoad = new { code, status = "failed", reason };
            Emit("map_load_failed", mapLoad);
            LoggerInstance.Warning($"Custom map {code}: {e.Message}");
        }
    }
}
