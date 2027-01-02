import unittest
from unittest.mock import patch
import agent_mcp
import planning
from bridge import GameError


class Fake:
    def __init__(self, steps):
        self.steps = list(steps)
        self.calls = []
        self.now = 0

    def call(self, op, **args):
        self.calls.append((op, args))
        assert self.steps, ("unexpected call", op, args)
        expected, result = self.steps.pop(0)
        assert op == expected, (op, expected)
        if isinstance(result, Exception):
            raise result
        return result

    def clock(self):
        return self.now

    def sleep(self, seconds):
        self.now += seconds


MATCH = {"inMatch": True, "match": "example", "coop": False, "phase": "victory",
         "menu": "VictoryUI", "terminal": True, "popup": False}
DEFEAT = {**MATCH, "phase": "defeat", "menu": "DefeatUI"}
MAIN = {"mainReady": True, "busy": False, "popup": False}


def control(*actions, menu="VictoryUI", phase="victory", **extra):
    return {"menu": menu, "phase": phase, "actions": list(actions),
            "busy": False, "blocked": False, "popup": False, **extra}


class FinishTests(unittest.TestCase):
    def run_result(self, script, action, seconds=5):
        fake = Fake(script)
        result = planning.finish_result(fake.call, "example", action, seconds,
                                        clock=fake.clock, sleep=fake.sleep)
        self.assertFalse(fake.steps)
        return result, fake.calls

    @patch("agent_mcp.planning.finish_result")
    def test_tool_delegates_once(self, finish):
        agent_mcp.finish_game("example", "next", 3)
        finish.assert_called_once_with(agent_mcp.call, "example", "next", 3)

    def test_same_victory_screen_next(self):
        final = {**MATCH, "controls": control("home", "freeplay")}
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("next")),
            ("next", {}), ("state", final)], "next")
        self.assertEqual(result["reason"], "next_screen")
        self.assertEqual(sum(op == "next" for op, _ in calls), 1)

    def test_home_waits_for_actual_main(self):
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("home")),
            ("home", {}), ("state", {"inMatch": False}), ("menu_state", {"mainReady": False, "busy": True}),
            ("state", {"inMatch": False}), ("menu_state", MAIN)], "home")
        self.assertEqual(result["reason"], "returned_to_menu")
        self.assertEqual(sum(op == "home" for op, _ in calls), 1)

    def test_freeplay(self):
        result, _ = self.run_result([("state", MATCH), ("game_controls", control("freeplay")),
            ("freeplay", {}), ("state", {**MATCH, "phase": "playing", "terminal": False, "freeplay": True})],
            "freeplay")
        self.assertEqual(result["reason"], "freeplay_resumed")

    def test_unknown_result_screen(self):
        result, _ = self.run_result([("state", MATCH), ("game_controls", control("next")),
            ("next", {}), ("state", {**MATCH, "menu": "UnknownUI"})], "next")
        self.assertEqual(result["reason"], "review_result_screen")

    def test_next_to_known_rewards(self):
        result, _ = self.run_result([("state", MATCH), ("game_controls", control("next")),
            ("next", {}), ("state", {**MATCH, "menu": "RewardsUI", "controls": control(menu="RewardsUI")})], "next")
        self.assertEqual(result["reason"], "next_screen")

    def test_stale_or_coop_no_action(self):
        for state in ({**MATCH, "match": "other"}, {**MATCH, "coop": True}, {**MATCH, "phase": "playing"}):
            result, calls = self.run_result([("state", state)], "home")
            self.assertEqual(result["reason"], "not_current_solo_result")
            self.assertEqual(len(calls), 1)

    def test_unsafe_menu_no_action(self):
        for view in (control("next", menu="StoreUI"), {**control("next"), "busy": True},
                     {**control("next"), "popup": True}, {**control("next"), "blocked": True}):
            result, calls = self.run_result([("state", MATCH), ("game_controls", view)], "next")
            self.assertEqual(result["reason"], "result_action_unavailable")
            self.assertEqual(len(calls), 2)

    def test_defeat_cannot_freeplay(self):
        result, _ = self.run_result([("state", DEFEAT)], "freeplay")
        self.assertEqual(result["reason"], "action_wrong_result")

    def test_confirm_only_bound_free_prompt(self):
        confirmation = {**control("confirm"), "popup": True, "confirmation": "example-token", "pending": "home",
                        "dialog": {"kind": "confirmation", "action": "home", "payment": False}}
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("home")),
            ("home", {"request": "example-token"}), ("state", {**MATCH, "popup": True}),
            ("game_controls", confirmation), ("confirm", {}), ("state", {"inMatch": False}),
            ("menu_state", MAIN)], "home")
        self.assertEqual(result["reason"], "returned_to_menu")
        self.assertEqual(sum(op == "confirm" for op, _ in calls), 1)

    def test_unknown_or_paid_confirmation_not_clicked(self):
        base = {**control("confirm"), "popup": True, "confirmation": "example-token", "pending": "home",
                "dialog": {"kind": "confirmation", "action": "home", "payment": False}}
        for view in ({**base, "confirmation": "other"},
                     {**base, "dialog": {**base["dialog"], "payment": True}},
                     {**base, "pending": "other"},
                     {**base, "dialog": {**base["dialog"], "kind": "review"}}):
            result, calls = self.run_result([("state", MATCH), ("game_controls", control("home")),
                ("home", {"request": "example-token"}), ("state", {**MATCH, "popup": True}),
                ("game_controls", view)], "home")
            self.assertEqual(result["reason"], "review_result_popup")
            self.assertNotIn("confirm", [op for op, _ in calls])

    def test_lost_submission_never_retries(self):
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("home")),
            ("home", GameError("Unknown outcome"))], "home")
        self.assertEqual(result["reason"], "submitted_unverified")
        self.assertEqual(sum(op == "home" for op, _ in calls), 1)

    def test_unexpected_match_change(self):
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("next")),
            ("next", {}), ("state", {**MATCH, "match": "other"})], "next")
        self.assertEqual(result["reason"], "unexpected_match_change")
        self.assertNotIn("new_game", [op for op, _ in calls])

    def test_unchanged_screen_no_repeated_button(self):
        unchanged = {**MATCH, "controls": control("next")}
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("next")),
            ("next", {}), ("state", unchanged), ("state", unchanged), ("state", unchanged),
            ("state", unchanged), ("state", unchanged)], "next", seconds=1)
        self.assertEqual(result["reason"], "submitted_unverified")
        self.assertEqual(sum(op == "next" for op, _ in calls), 1)

    def test_same_confirmation_not_repeated(self):
        prompt = {**control("confirm"), "popup": True, "confirmation": "example-token", "pending": "home",
                  "dialog": {"kind": "confirmation", "action": "home", "payment": False}}
        result, calls = self.run_result([("state", MATCH), ("game_controls", control("home")),
            ("home", {"request": "example-token"}), ("state", {**MATCH, "popup": True}),
            ("game_controls", prompt), ("confirm", {}), ("state", {**MATCH, "popup": True}),
            ("game_controls", prompt)], "home")
        self.assertEqual(result["reason"], "review_result_popup")
        self.assertEqual(sum(op == "confirm" for op, _ in calls), 1)

    def test_native_pause_restart_tool_verifies_new_match(self):
        start = {**MATCH, "phase": "playing", "terminal": False, "menu": "PauseScreenUI",
                 "map": "TestMap", "difficulty": "Hard", "mode": "Standard", "hero": "Quincy",
                 "round": 20, "startRound": 3, "active": False, "lives": 75}
        fresh = {**start, "match": "fresh", "menu": "", "round": 3, "lives": 100}
        prompt = {**control("confirm", menu="PauseScreenUI", phase="playing"), "popup": True,
                  "confirmation": "token", "pending": "restart",
                  "dialog": {"kind": "confirmation", "action": "restart", "payment": False}}
        fake = Fake([("state", start), ("game_controls", control("restart", menu="PauseScreenUI", phase="playing")),
                     ("restart", {"request": "token"}), ("state", {**start, "popup": True}),
                     ("game_controls", prompt), ("confirm", {}), ("state", {"inMatch": False}), ("state", {"inMatch": True, "match": "fresh"}),
                     ("state", fresh)])
        with patch("agent_mcp.call", fake.call), patch("planning.time.sleep", fake.sleep):
            result = agent_mcp.finish_game("example", "restart", 5)
        self.assertEqual(result["reason"], "restarted")
        self.assertEqual(result["state"]["match"], "fresh")
        self.assertFalse(fake.steps)
        self.assertEqual(sum(op == "restart" for op, _ in fake.calls), 1)
        self.assertEqual(sum(op == "confirm" for op, _ in fake.calls), 1)

    def test_restart_rejects_wrong_screen_or_missing_initial_state(self):
        start = {**MATCH, "phase": "playing", "terminal": False, "menu": "PauseScreenUI",
                 "map": "TestMap", "difficulty": "Hard", "mode": "Standard", "hero": "Quincy",
                 "round": 20, "startRound": 3, "active": False, "lives": 75}
        for state in ({**start, "menu": ""}, {**start, "coop": True}, {**start, "gameOver": True},
                      {**start, "terminal": True}, {**start, "hero": None}):
            result, calls = self.run_result([("state", state)], "restart")
            self.assertIn(result["reason"], ("not_current_solo_result", "restart_state_unverified"))
            self.assertEqual(len(calls), 1)
        for view in (control("restart", menu="StoreUI", phase="playing"),
                     control(menu="PauseScreenUI", phase="playing"),
                     {**control("restart", menu="PauseScreenUI", phase="playing"), "busy": True}):
            result, calls = self.run_result([("state", start), ("game_controls", view)], "restart")
            self.assertEqual(result["reason"], "result_action_unavailable")
            self.assertEqual(len(calls), 2)

    def test_restart_same_match_never_reports_success(self):
        start = {**MATCH, "phase": "playing", "terminal": False, "menu": "PauseScreenUI",
                 "map": "TestMap", "difficulty": "Hard", "mode": "Standard", "hero": "Quincy",
                 "round": 20, "startRound": 3, "active": False, "lives": 75}
        unchanged = {**start, "menu": "", "round": 3, "lives": 100}
        result, calls = self.run_result([("state", start), ("game_controls", control("restart", menu="PauseScreenUI", phase="playing")),
            ("restart", {}), *(("state", unchanged),) * 5], "restart", seconds=1)
        self.assertEqual(result["reason"], "submitted_unverified")
        self.assertEqual(sum(op == "restart" for op, _ in calls), 1)

    def test_restart_rejects_wrong_new_match(self):
        start = {**MATCH, "phase": "playing", "terminal": False, "menu": "PauseScreenUI",
                 "map": "TestMap", "difficulty": "Hard", "mode": "Standard", "hero": "Quincy",
                 "round": 20, "startRound": 3, "active": False, "lives": 75}
        fresh = {**start, "match": "fresh", "menu": "", "round": 3, "lives": 100}
        for changed in ({"hero": "Other"}, {"map": "Other"}, {"mode": "Other"}, {"difficulty": "Easy"},
                        {"startRound": 4}, {"round": 4}, {"active": True}, {"lives": 0},
                        {"gameOver": True}, {"phase": "victory"}, {"popup": True}, {"coop": True}):
            result, calls = self.run_result([("state", start), ("game_controls", control("restart", menu="PauseScreenUI", phase="playing")),
                ("restart", {}), ("state", {**fresh, **changed})], "restart")
            self.assertIn(result["reason"], ("unexpected_match_change", "restart_state_unverified"))
            self.assertEqual(sum(op == "restart" for op, _ in calls), 1)

    def test_defeat_restart_checks_new_initial_match(self):
        start = {**DEFEAT, "map": "TestMap", "difficulty": "Hard", "mode": "Standard", "hero": "Quincy",
                 "round": 20, "startRound": 3, "active": False, "lives": 0}
        fresh = {**start, "match": "fresh", "menu": "", "phase": "playing", "terminal": False,
                 "round": 3, "lives": 100}
        result, calls = self.run_result([("state", start), ("game_controls", control("restart", menu="DefeatUI", phase="defeat")),
            ("restart", {}), ("state", fresh)], "restart")
        self.assertEqual(result["reason"], "restarted")
        self.assertEqual(sum(op == "restart" for op, _ in calls), 1)
