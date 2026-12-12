using HarmonyLib;
using Il2CppAssets.Scripts.Unity.UI_New.Coop;

namespace BloonsAgent;

public sealed partial class Agent
{
    private object? lastRequest, lastTransfer;

    private object CashStatus()
    {
        var bridge = B.TryCast<NetworkedUnityToSimulation>();
        return new {
            sent = bridge?.sumOfCashSent, received = bridge?.sumOfCashReceieved,
            timesSent = bridge?.totalTimesCashSent, timesReceived = bridge?.totalTimesCashReceived,
            lastRequest, lastTransfer
        };
    }

    private void CashEvent(string kind, object data)
    {
        Emit(kind, data);
        Log(kind, data);
    }

    private object CashSubmitted(string op, int from, int? to = null, int? amount = null)
    {
        CashEvent(op + "_submitted", new { from, to, amount });
        return new { submitted = op, match, seq, from, to, amount, status = "submitted" };
    }

    // Observe the game's receiving UI independently from the chat transports.
    [HarmonyPatch(typeof(CoopPlayerSliderPanel), nameof(CoopPlayerSliderPanel.ReceivedNotification))]
    private static class CashRequestReceived
    {
        [HarmonyPostfix]
        private static void Postfix(int __0) => ObserveCash(__0, null);
    }

    [HarmonyPatch(typeof(CoopPlayerSliderPanel), nameof(CoopPlayerSliderPanel.ReceivedCash))]
    private static class CashReceived
    {
        [HarmonyPostfix]
        private static void Postfix(int __0, double __1) => ObserveCash(__0, __1);
    }

    private static void ObserveCash(int player, double? amount)
    {
        var a = activeAgent;
        if (a == null || a.match.Length == 0) return;
        try
        {
            if (!Ready || !I.IsCoop || Game.instance.IsInPublicCoop()) return;
            if (a.board == "" && a.CurrentRoom() is { } room) a.EnsureBoard(room);
            var data = new { player, amount, round = B.GetCurrentRound() + 1, tick = B.Simulation.time.elapsed };
            if (amount.HasValue) a.lastTransfer = data;
            else a.lastRequest = data;
            a.CashEvent(amount.HasValue ? "cash_received" : "cash_request_received", data);
        }
        catch (Exception ex) { a.Log("cash_observation_error", new { error = ex.GetType().Name }); }
    }
}
