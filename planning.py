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



def finish_result(rpc, match, action, seconds=15, *, clock=time.monotonic, sleep=time.sleep):
    """One requested result action. A lost response never justifies pressing again."""
    if action not in ("next", "home", "freeplay", "restart") or not match:
        raise GameError("Explicit result action and current match token required")
    if not 1 <= seconds <= 30:
        raise GameError("Choose 1-30 seconds")
    steps = []
    deadline = clock() + seconds

    def stop(reason, **extra):
        return dict(reason=reason, steps=steps, **extra)

    def submit(op, **args):
        result = rpc(op, **args)
        steps.append({"op": op, "result": result})
        return result

    state = rpc("state", compact=True)
    pause_restart = (action == "restart" and state.get("phase") == "playing" and
                     state.get("menu") == "PauseScreenUI" and not state.get("terminal") and not state.get("gameOver"))
    if (not state.get("inMatch") or state.get("match") != match or state.get("coop") or
            (state.get("phase") not in ("victory", "defeat") and not pause_restart)):
        return stop("not_current_solo_result", state=state)
    if ((action in ("next", "freeplay") and state.get("phase") != "victory") or
            (action == "restart" and not pause_restart and state.get("phase") != "defeat")):
        return stop("action_wrong_result", state=state)
    original = state
    if action == "restart" and (not all(isinstance(original.get(k), str) and original[k]
            for k in ("map", "difficulty", "mode", "hero")) or type(original.get("startRound")) is not int):
        return stop("restart_state_unverified", state=state)
    view = rpc("game_controls", match=match)
    valid_menu = view.get("menu") in (("PauseScreenUI",) if pause_restart
                                    else ("DefeatUI",) if action == "restart"
                                    else ("VictoryUI", "RewardsUI") if action == "next"
                                    else (("VictoryUI",) if state.get("phase") == "victory" else ("DefeatUI",)) if action == "home"
                                    else ("VictoryUI",))
    if (not valid_menu or view.get("phase") != state.get("phase") or view.get("popup") or
            view.get("blocked") or view.get("busy") or action not in view.get("actions", [])):
        return stop("result_action_unavailable", controls=view)
    if clock() >= deadline:
        return stop("deadline_before_submission", controls=view)

    prior_menu = view["menu"]
    try:
        requested = submit(action, match=match).get("request")
        confirmed = False
        new_match = None
        while clock() < deadline:
            state = rpc("state", compact=True)
            if not state.get("inMatch"):
                if action == "restart":
                    # A full native reload may briefly have no active match.
                    sleep(.2)
                    continue
                if action not in ("home", "next"):
                    return stop("match_exited", state=state)
                menu = rpc("menu_state")
                if menu.get("popup"):
                    return stop("review_result_popup", state=state, menuState=menu)
                if menu.get("mainReady") and not menu.get("busy"):
                    return stop("returned_to_menu", state=state, menuState=menu)
                sleep(.2)
                continue
            if action == "restart" and new_match and state.get("match") != new_match:
                return stop("unexpected_match_change", state=state)
            if state.get("match") != match or state.get("coop"):
                if action == "restart" and isinstance(state.get("match"), str) and state["match"] and state["match"] != match and not state.get("coop"):
                    new_match = state["match"]
                    identity = ("map", "difficulty", "mode", "hero", "startRound")
                    if any(state.get(k) is not None and state[k] != original[k] for k in identity):
                        return stop("unexpected_match_change", state=state)
                    if any(state.get(k) is None for k in (*identity, "phase", "terminal", "round", "lives", "active")):
                        # Missing observations are not success. Read only until the deadline.
                        sleep(.2)
                        continue
                    if (state.get("phase") == "playing" and not state.get("terminal") and not state.get("gameOver") and
                            type(state.get("round")) is int and state["round"] == original["startRound"] and
                            type(state.get("lives")) in (int, float) and state["lives"] > 0 and
                            state.get("active") is False and not state.get("popup") and state.get("menu") == ""):
                        return stop("restarted", state=state)
                    return stop("restart_state_unverified", state=state)
                return stop("unexpected_match_change", state=state)
            if state.get("popup"):
                controls = rpc("game_controls", match=match)
                dialog = controls.get("dialog") or {}
                if (not confirmed and not controls.get("busy") and not controls.get("blocked") and
                        requested and requested == controls.get("confirmation") and
                        controls.get("pending") == action and dialog.get("kind") == "confirmation" and
                        dialog.get("action") == action and dialog.get("payment") is False and
                        "confirm" in controls.get("actions", [])):
                    confirmed = True
                    submit("confirm", match=match, confirmation=requested)
                    sleep(.2)
                    continue
                if controls.get("busy"):
                    sleep(.2)
                    continue
                return stop("review_result_popup", controls=controls, state=state)
            if action == "freeplay" and state.get("phase") == "playing" and state.get("freeplay") and not state.get("terminal"):
                return stop("freeplay_resumed", state=state)
            if action == "next":
                controls = state.get("controls") or {}
                menu = state.get("menu")
                if menu in ("VictoryUI", "RewardsUI") and controls and not controls.get("busy") and not controls.get("blocked"):
                    if menu != prior_menu:
                        return stop("next_screen", state=state)
                    # Next can reveal Home/Freeplay on the same VictoryUI instance.
                    actions = set(controls.get("actions", []))
                    if menu == "VictoryUI" and state.get("phase") == "victory" and "next" not in actions and {"home", "freeplay"} <= actions:
                        return stop("next_screen", state=state)
                elif menu and menu != prior_menu and menu not in ("VictoryUI", "RewardsUI") and not controls.get("busy"):
                    return stop("review_result_screen", state=state)
            sleep(.2)
        return stop("submitted_unverified", state=state)
    except GameError as exc:
        return stop("submitted_unverified", followupError=str(exc))
