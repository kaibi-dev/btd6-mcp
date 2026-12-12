using System.Text.Json;

namespace BloonsAgent;

// Ordered, simulation-clock scheduling. Never repeat a submitted action.
internal sealed class Timeline
{
    public sealed record Step(string op, int round, int frame, int delay, int timeout, int cash,
        string? bloon, bool ready, JsonElement args);
    public readonly Step[] Steps;
    public int Index { get; private set; }
    public readonly string Id = Guid.NewGuid().ToString("N")[..12];
    public string State { get; private set; } = "armed";
    public string? Error { get; private set; }
    private int previous, eligible = -1;
    public bool Running => State == "armed";
    public Step? Next => Running ? Steps[Index] : null;

    private static int Value(JsonElement j, string key, int max, int fallback = 0)
    {
        if (!j.TryGetProperty(key, out var entry)) return fallback;
        var n = entry.GetInt32();
        return n >= 0 && n <= max ? n : throw new ArgumentException($"Invalid {key}");
    }

    public Timeline(JsonElement values, int tick, int currentRound)
    {
        if (values.GetArrayLength() is < 1 or > 128) throw new ArgumentException("Supply 1–128 micro steps");
        previous = tick;
        int lastRound = currentRound;
        Steps = values.EnumerateArray().Select(j => {
            var op = j.GetProperty("op").GetString();
            if (op is not ("ability" or "target" or "aim" or "cursor" or "place" or "upgrade"
                or "sell" or "level" or "collect" or "remove" or "gizmo" or "spell" or "item" or "start"))
                throw new ArgumentException("Unsupported micro action");
            int round = Value(j, "round", 10000);
            if (round != 0 && round < lastRound) throw new ArgumentException("Round has passed or is out of order");
            if (round != 0) lastRound = round;
            int frame = Value(j, "frame", 360000);
            if (frame > 0 && (round == 0 || op == "start")) throw new ArgumentException("Frame requires a specified active round");
            if (op is "ability" or "target" or "aim" or "upgrade" or "sell" or "level" or "remove" or "gizmo")
                _ = j.GetProperty("id").GetUInt32();
            if (op == "upgrade" && Value(j, "path", 2, -1) < 0) throw new ArgumentException("Missing path");
            if (j.TryGetProperty("target", out var target)) _ = target.GetUInt32();
            if (j.TryGetProperty("previous", out var back)) _ = back.GetBoolean();
            if (j.TryGetProperty("points", out var points))
            {
                if (op is not ("aim" or "ability") || points.GetArrayLength() is < 1 or > 8 ||
                    j.TryGetProperty("x", out _) || j.TryGetProperty("y", out _))
                    throw new ArgumentException("Supply 1–8 points for aim or ability without x/y");
                foreach (var point in points.EnumerateArray()) CheckPoint(point);
            }
            else if (op is "place" or "cursor" or "item" or "aim" ||
                     j.TryGetProperty("x", out _) || j.TryGetProperty("y", out _)) CheckPoint(j);
            if (op is "place" or "spell" or "item")
            {
                if (string.IsNullOrWhiteSpace(j.GetProperty(op == "place" ? "tower" : op).GetString()))
                    throw new ArgumentException("Missing name");
            }
            return new Step(op, round, frame, Value(j,"delay",360000), Value(j,"timeout",360000,600),
                Value(j,"cash",100000000), j.TryGetProperty("bloon",out var b) ? b.GetString() : null,
                op == "ability" && (!j.TryGetProperty("wait_ready",out var w) || w.GetBoolean()), j.Clone());
        }).ToArray();
    }

    private static void CheckPoint(JsonElement j)
    {
        float x = j.GetProperty("x").GetSingle(), y = j.GetProperty("y").GetSingle();
        if (!(Math.Abs(x) <= 220 && Math.Abs(y) <= 160)) throw new ArgumentException("Invalid map point");
    }

    public void Stop(string reason, string? error = null) { State = reason; Error = error; }

    public void Tick(int tick, int round, int frame, bool active, Func<Step,bool> condition, Action<Step> execute)
    {
        var s = Next;
        if (s == null) return;
        if (s.round != 0 && round > s.round) { Stop("missed_round"); return; }
        if (round < s.round || tick - previous < s.delay || s.frame > 0 && (!active || frame < s.frame)) return;
        if (eligible < 0) eligible = tick;
        if (tick - eligible > s.timeout) { Stop("timeout"); return; }
        if (!condition(s)) return;
        execute(s);
        previous = tick;
        eligible = -1;
        if (++Index == Steps.Length) Stop("submitted");
    }
}
