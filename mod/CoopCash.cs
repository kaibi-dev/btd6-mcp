using HarmonyLib;
using Il2CppAssets.Scripts.Unity.UI_New.Coop;

namespace BloonsAgent;

public sealed partial class Agent
{
    private object? lastRequest, lastTransfer;
    private CashLedger ledger = new();
    private long lastFunding;

    private object CashStatus()
    {
        var bridge = B.TryCast<NetworkedUnityToSimulation>();
        return new {
            sent = bridge?.sumOfCashSent, received = bridge?.sumOfCashReceieved,
            timesSent = bridge?.totalTimesCashSent, timesReceived = bridge?.totalTimesCashReceived,
            lastRequest, lastTransfer, requests = ledger.Snapshot(Environment.TickCount64)
        };
    }

    private void CashEvent(string kind, object data)
    {
        if (data is CashLedger.Entry e) data = e with { };
        Emit(kind, data);
        Log(kind, data);
    }

    private object CashSubmitted(string op, int from, int? to = null, int? amount = null, string? requestId = null)
    {
        CashEvent(op + "_submitted", new { from, to, amount, requestId });
        return new { submitted = op, match, seq, from, to, amount, requestId, status = "submitted" };
    }

    private object FundingAction(string op, JsonElement j, int self)
    {
        Require(I.IsCoop && I.IsCoOpReady(), "Private co-op required");
        var r = CurrentRoom() ?? throw new InvalidOperationException("No private room");
        EnsureBoard(r);
        Require(r.self == self, "Waiting for player assignment");
        long now = Environment.TickCount64;
        string nonce = Guid.NewGuid().ToString("N");
        ChatPacket packet;
        if (op == "request_cash_tracked")
        {
            int donor = Int(j, "donor", r.peers.Length == 1 ? r.peers[0] : -1, 1, 4);
            Require(r.peers.Contains(donor), "Choose a connected donor");
            int amount = Int(j, "requested_amount", -1, 1, 100000000);
            string purpose = j.TryGetProperty("purpose", out _) ? Arg(j, "purpose").Trim() : "";
            Require(purpose == "" || purpose.Length <= 100 && ChatPacket.Valid(purpose), "Use up to 100 printable characters");
            Require(now - lastFunding >= 3000, "Wait before requesting again");
            packet = new(nonce, self, purpose, r.key, donor, "cash", funds: new(amount, B.GetCurrentRound() + 1));
            lastFunding = now;
            B.RequestCash(self);
            CashSubmitted("request_cash", self, donor, amount, nonce);
        }
        else
        {
            var id = Arg(j, "request_id");
            var result = Arg(j, "result");
            Require(result is "fulfilled" or "cancelled", "Invalid resolution");
            var previous = ledger.Snapshot(now).FirstOrDefault(i => i.requestId == id && i.from == self && i.status == "open")
                ?? throw new InvalidOperationException("No open request by this player");
            delivery.Cancel(id, previous.donor);
            packet = new(nonce, self, id, r.key, previous.donor, result);
        }
        var request = ledger.Apply(packet, true, now)!;
        CashEvent("cash_notice", request);
        delivery.Start(packet, now);
        TickDelivery(r, now);
        return new { submitted = op, match, request, seq };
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
