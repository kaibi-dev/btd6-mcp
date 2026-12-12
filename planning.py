"""Planning helpers built entirely on the public game bridge."""
import math
import time

from bridge import call, GameError


def samples(paths):
    """Approximately uniform arc-length samples keep long straight segments competitive."""
    for path in paths:
        points = path["points"]
        for (ax, ay), (bx, by) in zip(points, points[1:]):
            length = math.hypot(bx - ax, by - ay)
            if length == 0:
                continue
            count = math.ceil(length / 4)
            for i in range(count):
                t = (i + .5) / count
                yield ax + (bx - ax) * t, ay + (by - ay) * t, length / count


def rank_sites(points, paths, radius, limit):
    track = list(samples(paths))
    options = []
    for point in points:
        if not point["valid"]:
            continue
        x, y = point["x"], point["y"]
        length = sum(ds for a, b, ds in track if (a-x)**2 + (b-y)**2 <= radius**2)
        options.append(dict(x=x, y=y, track_in_range=round(length, 1)))
    best = []
    for point in sorted(options, key=lambda a: -a["track_in_range"]):
        if all(math.hypot(p["x"]-point["x"], p["y"]-point["y"]) >= 18 for p in best):
            best.append(point)
        if len(best) >= limit:
            break
    return best


def find_sites(match, tower, limit, step):
    if not 1 <= limit <= 20 or not 8 <= step <= 32:
        raise GameError("Limit must be 1–20 and step must be 8–32.")
    item = next((t for t in call("shop", match=match) if t["tower"] == tower), None)
    if item is None:
        raise GameError("Tower absent from shop")
    paths = call("map", match=match, stride=1)["paths"]
    grid = [dict(x=x, y=y) for x in range(-144, 145, step) for y in range(-96, 97, step)]
    legal = []
    for i in range(0, len(grid), 128):
        batch = call("placements", match=match, tower=tower, points=grid[i:i+128])
        legal.extend(batch["points"])
    return {"tower": item, "sites": rank_sites(legal, paths, item["range"], limit)}


def play(match, through, seconds, cash_goal, stop_on_leak):
    if not 1 <= seconds <= 60 or not 1 <= through <= 10000:
        raise GameError("Seconds must be 1–60 and through must be a positive round up to 10000.")
    deadline = time.monotonic() + seconds
    baseline = None
    issued = None
    while True:
        s = call("state", compact=True)
        if s.get("match") != match or s["phase"] != "playing":
            reason = "match_changed"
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
