import io
import json
import struct
import unittest
from unittest.mock import patch

import bridge
import planning


class TransportTests(unittest.TestCase):
    def test_v1_response_envelopes(self):
        for result in [None, False, [], {"submitted": "start"}]:
            self.assertEqual(bridge.unwrap({"ok": True, "result": result}), result)
        with self.assertRaisesRegex(bridge.GameError, "Stale match"):
            bridge.unwrap({"ok": False, "error": "Stale match"})

    def test_unknown_outcomes_have_no_implicit_success(self):
        for value in [None, [], {}, {"ok": True}, {"ok": False, "error": 1},
                      {"ok": 1, "result": "private"}, {"ok": "false", "result": "private"}]:
            with self.assertRaisesRegex(bridge.GameError, "Inspect state") as caught:
                bridge.unwrap(value)
            self.assertNotIn("private", str(caught.exception))
        for payload in [b"{", b"\xff"]:
            packet = struct.pack("<I", len(payload)) + payload
            with self.assertRaisesRegex(bridge.GameError, "Invalid JSON"):
                bridge.receive(io.BytesIO(packet).read)

    def test_chunked(self):
        data = {"op": "chat_send", "text": "塔 🐒"}
        packet = bridge.frame(data)
        self.assertEqual(struct.unpack("<I", packet[:4])[0], len(packet)-4)
        buf = io.BytesIO(packet)
        self.assertEqual(bridge.receive(lambda n: buf.read(min(n, 2))), data)

    def test_map_progress_response_fixture(self):
        result = {"scope": "standard_solo_medals", "completedModes": 0, "maps": [
            {"id": "ExampleMap", "nativeMedalCount": 0, "modes": [
                {"difficulty": "Hard", "mode": "Standard", "completed": False, "legacyOnly": True}]}]}
        reply = {"ok": True, "result": result}
        self.assertEqual(bridge.unwrap(bridge.receive(io.BytesIO(bridge.frame(reply)).read)), result)

    def test_limits_and_disconnect(self):
        for packet in (b"", b"\xff"*4, b"\x08\x00\x00\x00{}"):
            with self.assertRaises(bridge.GameError):
                bridge.receive(io.BytesIO(packet).read)
        with self.assertRaises(ValueError):
            bridge.frame({"s": "x"*65536})
        with self.assertRaises(ValueError):
            bridge.frame({"x": float("nan")})


class PlanningTests(unittest.TestCase):
    def test_ranking(self):
        paths = [{"points": [[-100, 0], [100, 0]]}]
        points = [{"x": 0, "y": y, "valid": y != 0} for y in [0, 2, 3, 30]]
        result = planning.rank_sites(points, paths, 12, 3)
        self.assertEqual([p["y"] for p in result], [2, 30])
        self.assertAlmostEqual(result[0]["track_in_range"], 24, delta=4)

    @staticmethod
    def state(n, active=False):
        return dict(match="a", phase="playing", coop=False, autoStart=False, paused=False,
                    active=active, round=n, lives=100, shield=0, availableCash=50)

    @patch("planning.time.sleep")
    @patch("planning.call")
    def test_no_duplicate_start(self, call, _):
        call.side_effect = [self.state(1), {}, self.state(1), self.state(1, True), self.state(2)]
        self.assertEqual(planning.play("a", 1, 10, None, True)["reason"], "round_goal")
        self.assertEqual(sum(c.args == ("start",) for c in call.call_args_list), 1)

    @patch("planning.call")
    def test_stale_match(self, call):
        call.return_value = self.state(1)
        self.assertEqual(planning.play("stale", 1, 10, None, True)["reason"], "match_changed")
        self.assertEqual(call.call_count, 1)

    @patch("planning.time.sleep")
    @patch("planning.call")
    def test_life_loss(self, call, _):
        call.side_effect = [self.state(1, True), {**self.state(1, True), "lives": 99}]
        self.assertEqual(planning.play("a", 2, 10, None, True)["reason"], "life_loss")
