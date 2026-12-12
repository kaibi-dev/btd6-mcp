"""Planning helpers built entirely on the public game bridge."""
import math
import time

from bridge import call, GameError


def segments(points):
    for (ax, ay), (bx, by) in zip(points, points[1:]):
        length = math.hypot(bx - ax, by - ay)
        if length:
            yield ax, ay, (bx - ax) / length, (by - ay) / length, length


def coverage(track, x, y, radius):
    """Intersect each straight track segment with the tower's range circle."""
    total = 0
    for ax, ay, ux, uy, length in track:
        dx, dy = x - ax, y - ay
        distance = abs(dx * uy - dy * ux)
        if distance >= radius:
            continue
        center = dx * ux + dy * uy
        half = math.sqrt(radius**2 - distance**2)
        total += max(0, min(length, center + half) - max(0, center - half))
    return round(total, 2)


def rank_sites(points, paths, radius, limit, spacing=18):
    tracks = {}
    for i, path in enumerate(paths):
        tracks.setdefault(str(path.get("pathId", i)), []).extend(segments(path["points"]))
    options = []
    for point in points:
        if not point["valid"]:
            continue
        x, y = point["x"], point["y"]
        lengths = {lane: coverage(track, x, y, radius) for lane, track in tracks.items()}
        options.append(dict(x=x, y=y, track_in_range=round(sum(lengths.values()), 2), lanes=lengths))
    best = []
    for point in sorted(options, key=lambda a: -a["track_in_range"]):
        if all(math.hypot(p["x"]-point["x"], p["y"]-point["y"]) >= spacing for p in best):
            best.append(point)
        if len(best) >= limit:
            break
    return best


def find_sites(match, tower, limit, step, near=None, path=None):
    if not 1 <= limit <= 20 or not (.25 <= step <= 8 if near else 8 <= step <= 32):
        raise GameError("Limit 1–20. Step 8–32 globally or 0.25–8 near a point.")
    item = next((t for t in call("shop", match=match) if t["tower"] == tower), None)
    if item is None:
        raise GameError("Tower absent from shop")
    paths = call("map", match=match, stride=1)["paths"]
    if path is not None:
        paths = [p for p in paths if str(p.get("pathId")) == path]
        if not paths:
            raise GameError("Unknown path ID")
    if near:
        grid = [dict(x=near["x"]+i*step, y=near["y"]+j*step)
                for i in range(-10, 11) for j in range(-10, 11)]
        grid = [p for p in grid if abs(p["x"]) <= 220 and abs(p["y"]) <= 160]
        grid.sort(key=lambda p: math.hypot(p["x"]-near["x"], p["y"]-near["y"]))
    else:
        grid = [dict(x=i*step, y=j*step) for i in range(-int(144/step), int(144/step)+1)
                for j in range(-int(96/step), int(96/step)+1)]
    legal = []
    for i in range(0, len(grid), 128):
        batch = call("placements", match=match, tower=tower, points=grid[i:i+128])
        legal.extend(batch["points"])
    return {"tower": item, "sites": rank_sites(legal, paths, item["range"], limit, step if near else 18)}


def stop_reason(state, match):
    if state.get("match") != match:
        return "match_changed"
    if state["phase"] in ("victory", "defeat"):
        return state["phase"]
    if state.get("terminal"):
        return "game_over"
    if state["phase"] != "playing":
        return "match_changed"
    return None


def play(match, through, seconds, cash_goal, stop_on_leak):
    if not 1 <= seconds <= 60 or not 1 <= through <= 10000:
        raise GameError("Seconds must be 1–60 and through must be a positive round up to 10000.")
    deadline = time.monotonic() + seconds
    baseline = None
    issued = None
    while True:
        s = call("state", compact=True)
        reason = stop_reason(s, match)
        if reason:
            break
        if s["coop"] or s["autoStart"]:
            raise GameError("Use solo play with auto-start off so the agent controls round boundaries.")
        if baseline is None:
            baseline = s
        if s["paused"]:
            reason = "paused"
            break
        if s["round"] > through:
            reason = "round_goal"
            break
        if cash_goal is not None and s["availableCash"] >= cash_goal:
            reason = "cash_goal"
            break
        if stop_on_leak and s["lives"] + s["shield"] < baseline["lives"] + baseline["shield"]:
            reason = "life_loss"
            break
        now = time.monotonic()
        if now >= deadline:
            reason = "timeout"
            break
        if not s["active"]:
            if issued != s["round"]:
                call("start", match=match)
                issued, sent = s["round"], now
            elif now - sent > 3:
                reason = "start_not_confirmed"
                break
        time.sleep(.2)
    return {"reason": reason, "state": s}
