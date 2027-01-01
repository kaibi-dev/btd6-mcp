import asyncio
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import agent_mcp as agent
import boards
from bridge import GameError
import planning


class BoardTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        replace = patch.object(boards, "ROOT", self.root)
        replace.start()
        self.addCleanup(replace.stop)
        self.board = "a123456789bc"
        entries = [
            {"kind": "opened", "data": {"map": "Logs", "stage": "match"}},
            {"kind": "outgoing", "data": {"nonce": "q", "player": 1, "text": "Camo", "recipients": [2, 3]}},
            {"kind": "transmit", "data": {"nonce": "q", "to": 2, "route": "game"}},
            {"kind": "incoming", "data": {"player": 2, "text": "</script><img src=x>"}},
            {"kind": "delivered", "data": {"nonce": "q", "player": 2}},
            {"kind": "unconfirmed", "data": {"nonce": "q", "to": 3}},
            {"kind": "emote", "data": {"player": 3, "id": "ok"}},
        ]
        (self.root / (self.board + ".jsonl")).write_text(
            "".join(json.dumps(row) + "\n" for row in entries) + "{", encoding="utf-8")

    def test_trace_cursor_and_partial_record(self):
        self.assertEqual(boards.list_boards()[0]["messages"], 3)
        page = boards.read(self.board, limit=1)
        self.assertTrue(page["more"])
        self.assertEqual(page["entries"][0]["receipts"], {"2": "delivered", "3": "unconfirmed"})
        self.assertEqual(len(boards.read(self.board, after=page["after"])["entries"]), 2)
        self.assertEqual(boards.read(self.board, traces=True)["entries"][-1]["kind"], "incomplete_row")
        self.assertEqual(boards.read(self.board, search="CAMO")["entries"][0]["row"], 2)

    def test_export_and_path_guard(self):
        with self.assertRaises(ValueError):
            boards.read("../" + self.board)
        html = Path(boards.export()).read_text(encoding="utf-8")
        self.assertNotIn("</script><img", html)
        self.assertIn("\\u003c/script", html)
        self.assertIn("unconfirmed", html)
        self.assertNotIn("/*ARCHIVE*/[]", html)

    def test_cash_observations_are_distinct_from_submissions(self):
        kinds = ["request_cash_submitted", "cash_request_received", "send_cash_submitted", "cash_received",
                 "agent_ready", "cash_notice", "cash_notice_receipt", "popup_opened", "popup_changed",
                 "popup_closed", "control_submitted", "play_resumed", "defeat", "victory"]
        path = self.root / (self.board + ".jsonl")
        path.write_text("".join(json.dumps({"kind": k, "data": {"player": 1}}) + "\n" for k in kinds))
        self.assertEqual([e["kind"] for e in boards.read(self.board)["entries"]], kinds)


class AgentTests(unittest.TestCase):
    def test_discovery(self):
        tools = {t.name: t for t in asyncio.run(agent.mcp.list_tools())}
        self.assertTrue({"heroes", "abilities", "lobby_connect", "lobby_action", "micro", "chat_pair",
                         "emotes", "chat_status", "read_messageboard", "export_messageboard"} <= tools.keys())
        self.assertIn("steps", tools["micro"].inputSchema["required"])
        self.assertEqual(len(tools), 60)
        self.assertTrue({"map_progress", "map_options"} <= tools.keys())
        self.assertEqual(tools["map_options"].inputSchema["required"], ["map"])
        self.assertTrue({"maplist_maps", "maplist_play"} <= tools.keys())
        self.assertEqual(tools["maplist_play"].inputSchema["required"], ["code"])
        self.assertIn("acknowledge_popup", tools)
        self.assertTrue({"game_controls", "retry_last_round"} <= tools.keys())
        self.assertIn("lobby_ready", tools)
        self.assertIn("resolve_cash", tools)

    @patch("agent_mcp.call")
    def test_read_only_map_progress_requests(self, call):
        agent.map_progress()
        call.assert_called_once_with("map_progress", map=None)
        call.reset_mock()
        agent.map_progress("ExampleMap")
        call.assert_called_once_with("map_progress", map="ExampleMap")
        call.reset_mock()
        agent.map_options("ExampleMap")
        call.assert_called_once_with("map_options", map="ExampleMap")

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_notice_click_once_and_observe(self, call, _):
        for following, reason in ((dict(popup=False), "cleared"),
                                  (dict(popup=True, confirmation="other"), "another_prompt")):
            call.reset_mock()
            call.side_effect = [dict(submitted="acknowledge"), dict(popup=True), following]
            self.assertEqual(agent.game_action("a", "acknowledge", "id")["reason"], reason)
            self.assertEqual([c.args[0] for c in call.call_args_list],
                             ["acknowledge", "game_controls", "game_controls"])
            self.assertEqual(call.call_args_list[0].kwargs, {"match": "a", "confirmation": "id"})
        with self.assertRaises(GameError):
            agent.game_action("a", "acknowledge")

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_retry_does_not_accept_a_separate_notice(self, call, _):
        notice = dict(match="a", phase="playing", popup=True, rawLives=1, controls={
            "actions": ["acknowledge"], "confirmation": "different"})
        call.side_effect = [dict(actions=["retry_last_round"]), dict(request="token"), notice]
        self.assertEqual(agent.retry_last_round("a")["reason"], "notice")
        self.assertEqual(call.call_count, 3)

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_retry_confirms_once_then_checks_restored_play(self, call, _):
        popup = dict(match="a", phase="defeat", popup=True, controls={
            "actions": ["confirm", "cancel"], "confirmation": "token", "pending": "retry_last_round"})
        call.side_effect = [dict(phase="defeat", actions=[]), dict(actions=["retry_last_round"]),
                            dict(submitted="retry_last_round", request="token"), popup, {}, popup,
                            dict(match="a", phase="playing", terminal=False, rawLives=1, round=14)]
        result = agent.game_action("a", "retry_last_round")
        self.assertEqual(result["reason"], "resumed")
        self.assertEqual([c.args[0] for c in call.call_args_list],
                         ["game_controls", "game_controls", "retry_last_round", "state", "confirm", "state", "state"])
        self.assertEqual(call.call_args_list[4].kwargs, {"match": "a", "confirmation": "token"})

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_retry_stops_for_other_popup_or_match(self, call, _):
        for token, consent in (("changed", True), ("token", False)):
            call.side_effect = [dict(actions=["retry_last_round"]), dict(request="token"),
                                dict(match="a", phase="defeat", popup=True, controls={
                                    "actions": ["confirm"], "confirmation": token, "pending": "retry_last_round"})]
            self.assertEqual(agent.retry_last_round("a", consent)["reason"], "confirmation_required")
        call.side_effect = [dict(actions=["retry_last_round"]), dict(request="token"), dict(match="other")]
        self.assertEqual(agent.retry_last_round("a")["reason"], "match_changed")
        self.assertFalse(any(c.args[0] == "confirm" for c in call.call_args_list))

    @patch("agent_mcp.call")
    def test_no_paid_retry_or_unscoped_confirmation(self, call):
        call.return_value = dict(actions=["restart"], phase="defeat", retryCostPanel=True)
        self.assertEqual(agent.retry_last_round("a")["reason"], "unavailable")
        with self.assertRaises(GameError):
            agent.game_action("a", "confirm")
        call.assert_called_once_with("game_controls", match="a")

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_guarded_start_is_separate_from_declaration(self, call, _):
        call.side_effect = [dict(lobby="a", readiness={"allReady": False}),
                            dict(lobby="a", readiness={"allReady": True}), {}]
        self.assertTrue(agent.lobby_ready("a", True, 5)["readiness"]["allReady"])
        self.assertEqual([c.args[0] for c in call.call_args_list], ["lobby_ready", "lobby_state"])
        agent.lobby_action("ready", lobby="a", require_ready=True)
        call.assert_called_with("lobby_start_checked", lobby="a")
        with self.assertRaises(GameError):
            agent.lobby_action("create", require_ready=True)

    @patch("agent_mcp.call")
    def test_terminal_state_precedes_round_and_cash_conditions(self, call):
        for phase in ("defeat", "victory"):
            for active in (True, False):
                call.return_value = dict(match="a", phase=phase, active=active, lives=-35)
                self.assertEqual(agent.wait_for("a", "round_end")["reason"], phase)
                with patch("planning.call", return_value=call.return_value) as poll:
                    self.assertEqual(planning.play("a", 100, 10, None, True)["reason"], phase)
                    poll.assert_called_once_with("state", compact=True)
        self.assertEqual(agent.wait_for("b", "event")["reason"], "match_changed")
        call.return_value = dict(match="a", phase="playing", terminal=True)
        self.assertEqual(agent.wait_for("a", "cash")["reason"], "game_over")

    @patch("agent_mcp.call")
    def test_tracked_cash_cannot_mix_request_and_send(self, call):
        agent.coop_cash("r", requested_amount=200, purpose="Camo", donor=1)
        agent.coop_cash("r", player=2, amount=200, request_id="id")
        agent.resolve_cash("r", "id", "fulfilled")
        with self.assertRaises(GameError):
            agent.coop_cash("r", player=2, amount=200, requested_amount=200)
        with self.assertRaises(GameError):
            agent.coop_cash("r", request_id="id")
        self.assertEqual([c.args[0] for c in call.call_args_list],
                         ["request_cash_tracked", "send_cash_tracked", "resolve_cash"])

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_independent_cloud_receipt(self, call, _):
        call.side_effect = [dict(probeId="abc", peers=[1]), dict(probeId="abc", gameRelay=False,
                            cloudRelay={"connected": True}, nativeRoutes=[dict(player=1, verified=[], probeMs={"cloud": 38})])]
        result = agent.chat_probe("room")
        self.assertTrue(result["reachable"])
        self.assertEqual(result["cloudConfirmed"], [1])

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_probe_counts_only_confirmed_players(self, call, _):
        call.side_effect = [dict(probeId="abc", peers=[1, 3]),
                            dict(probeId="abc", gameRelay=True, nativeRoutes=[dict(player=1, verified=["team"])]),
                            dict(probeId="abc", gameRelay=True, nativeRoutes=[dict(player=1, verified=["team"]),
                                                                           dict(player=3, verified=["helper"])])]
        self.assertTrue(agent.chat_probe("room")["reachable"])
        self.assertEqual(call.call_count, 3)
        self.assertTrue(all(c.kwargs.get("match") == "room" for c in call.call_args_list))

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.time.monotonic", side_effect=[0, 7])
    @patch("agent_mcp.call")
    def test_relay_is_not_delivery(self, call, *_):
        call.side_effect = [dict(probeId="x", peers=[1]),
                            dict(probeId="x", gameRelay=True, nativeRoutes=[dict(player=1, verified=["team"], probeMs={})])]
        result = agent.chat_probe("room")
        self.assertFalse(result["reachable"])
        self.assertEqual(result["unconfirmed"], [1])

    @patch("agent_mcp.call")
    def test_cash_commands_exactly_once(self, call):
        agent.coop_cash("room")
        call.assert_called_once_with("request_cash", match="room")
        call.reset_mock()
        agent.coop_cash("room", 1, 140)
        call.assert_called_once_with("send_cash", match="room", player=1, amount=140)
        with self.assertRaises(GameError):
            agent.coop_cash("room", player=1)
        self.assertEqual(call.call_count, 1)

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_join_without_duplicate_clicks(self, call, _):
        call.side_effect = [dict(screen="main"), {}, dict(screen="main"),
                            dict(screen="social", busy=True), dict(screen="social"), {},
                            dict(screen="join"), {}, dict(screen="lobby", lobby="a")]
        self.assertEqual(agent.lobby_connect("abc123")["submitted"], ["open", "open_join", "join"])
        self.assertEqual(call.call_args_list[-2].kwargs["value"], "abc123")

    @patch("agent_mcp.call")
    def test_blocked_by_popup(self, call):
        call.return_value = dict(screen="main", popup=True)
        self.assertFalse(agent.lobby_connect()["submitted"])
        self.assertEqual(call.call_count, 1)

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_fallback_only_after_unconfirmed(self, call, _):
        def receipt(status):
            return {"messages": [dict(message=dict(nonce="x"), local=True, status=status,
                                      confirmed=[], unconfirmed=[2] if status == "unconfirmed" else [])]}
        for status in ("delivered", "unconfirmed", "stale"):
            call.reset_mock()
            call.side_effect = [{"emotes": [{"id": "ok"}]}, dict(nonce="x", chatSeq=5),
                                receipt("pending"), GameError("stale match") if status == "stale" else receipt(status),
                                dict(submitted="emote")]
            result = agent.chat_send("abc", "camo", fallback_emote="ok")
            self.assertEqual("fallback" in result, status == "unconfirmed")
            self.assertEqual(sum(c.args == ("emote",) for c in call.call_args_list), int(status == "unconfirmed"))
            self.assertEqual(call.call_args_list[2].kwargs, {"after": 4, "match": "abc"})

    @patch("agent_mcp.call")
    def test_micro_wire(self, call):
        step = agent.MicroStep(op="ability", id=7, round=98, frame=52, target=3)
        agent.micro("abc", [step])
        call.assert_called_once_with("micro", match="abc", steps=[
            dict(op="ability", id=7, round=98, frame=52, target=3)])
        for bad in ({"op": "home"}, {"op": "start", "typo": 1}, {"op": "start", "delay": -1}):
            with self.assertRaises(ValueError):
                agent.MicroStep(**bad)

    @patch("agent_mcp.time.sleep")
    @patch("agent_mcp.call")
    def test_priority(self, call, _):
        stats = dict(targets=["First", "Last", "Close", "Strong"])
        call.side_effect = [dict(stats=dict(stats, target="First")), {}, dict(stats=dict(stats, target="Strong"))]
        self.assertEqual(agent.priority("abc", 1, "Strong")["changes"], 1)
        self.assertTrue(call.call_args_list[1].kwargs["previous"])

    @patch("planning.call")
    def test_precision_grid(self, call):
        def fake(op, **kw):
            self.assertEqual(kw["match"], "abc")
            if op == "shop":
                return [dict(tower="Test", range=4)]
            if op == "map":
                return {"paths": [dict(points=[[-10, i], [10, i]], pathId=i) for i in [0, 20]]}
            self.assertLessEqual(len(kw["points"]), 128)
            return {"points": [dict(p, valid=True) for p in kw["points"]]}
        call.side_effect = fake
        sites = planning.find_sites("abc", "Test", 4, .25, dict(x=1.5, y=20), "20")["sites"]
        self.assertEqual(len(sites), 4)
        self.assertEqual(list(sites[0]["lanes"]), ["20"])
        self.assertEqual(sites[0]["x"], 1.5)
