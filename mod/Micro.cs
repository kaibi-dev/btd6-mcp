namespace BloonsAgent;

public sealed partial class Agent
{
    private Timeline? plan;
    private int lastCheck = -1;
    private object MicroStatus() => new {
        match, tick = B.Simulation.time.elapsed, frame = rounds.Frame(Active(), B.Simulation.roundTime.elapsed),
        id = plan?.Id, status = plan?.State ?? "idle", index = plan?.Index,
        total = plan?.Steps.Length, next = plan?.Next?.args, error = plan?.Error
    };

    private object Micro(string op, JsonElement j)
    {
        if (op == "micro_cancel")
        {
            Require(plan != null && Arg(j, "id") == plan.Id, "Stale plan ID");
            if (plan!.Running) { plan.Stop("cancelled"); Emit("micro_cancelled", plan.Id); }
        }
        else
        {
            Require(plan?.Running != true, "Cancel the armed plan first");
            plan = new(j.GetProperty("steps"), B.Simulation.time.elapsed, B.GetCurrentRound()+1);
            lastCheck = -1;
            Emit("micro_armed", new { plan.Id, count = plan.Steps.Length });
        }
        return MicroStatus();
    }

    private bool Condition(Timeline.Step step)
    {
        if (step.cash > 0 && B.GetAvailableCash(PlayerId) < step.cash) return false;
        if (step.bloon != null && !I.GetBloons().Any(b => b.bloonModel.name == step.bloon ||
            b.bloonModel.baseId == step.bloon)) return false;
        if (!step.ready) return true;
        var a = AbilityById(step.args.GetProperty("id").GetUInt32());
        return a.IsEnabled && a.IsReady && !a.IsPassive && a.CanUseAbility() &&
            (a.model.livesCost <= 0 || B.GetHealth() > a.model.livesCost) &&
            (a.model.canActivateBetweenRounds || Active());
    }

    private void RunMicro()
    {
        var current = plan;
        if (current?.Running != true) return;
        try
        {
            if (!Ready || phase != "playing" || B.Simulation.GameOver || Game.instance.IsInPublicCoop())
                current.Stop("match_ended");
            else if (!I.ClockStopped())
            {
                int tick = B.Simulation.time.elapsed;
                // At idle the simulation clock can be stationary. Still allow setup and start actions.
                bool active = Active();
                if (active && tick == lastCheck) return;
                lastCheck = tick;
                current.Tick(tick, B.GetCurrentRound()+1, rounds.Frame(active, B.Simulation.roundTime.elapsed), active,
                    Condition, step => {
                        Act(step.op, step.args);
                        Emit("micro_step", new { current.Id, index = current.Index, step.op, tick });
                    });
            }
        }
        catch (Exception e) { current.Stop("error", e.Message); }
        if (!current.Running) Emit("micro_done", new { current.Id, current.State, current.Index, current.Error });
    }
}
