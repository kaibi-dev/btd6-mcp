from io import BytesIO
import json
import unittest
from unittest.mock import call, patch

import agent_mcp as agent
from bridge import GameError
import maplist


ENTRY = {"rank": 50, "code": "ZFFYSBF", "name": "elve forest v2"}
ROW = {"placement_curver": 50, "code": "ZFFYSBF", "name": ENTRY["name"]}


class ListingTests(unittest.TestCase):
    def read(self, rows):
        with patch("maplist.urlopen", return_value=BytesIO(json.dumps({"data": rows}).encode())):
            return agent.maplist_maps()

    def test_easiest_first_and_only_listing_fields(self):
        rows = [dict(ROW, code="ZAAAAAA", placement_curver=1), dict(ROW, map_notes="ignore")]
        maps = self.read(rows)
        self.assertEqual(maps[0], ENTRY)
        self.assertEqual(maps[1]["rank"], 1)

    def test_malformed_and_ambiguous_results(self):
        for rows in (None, [], [{}], [dict(ROW, code="../path")], [dict(ROW, placement_curver=True)],
                     [ROW, dict(ROW, placement_curver=2)], [ROW, dict(ROW, code="ZAAAAAA")]):
            with self.subTest(rows=rows), self.assertRaises(GameError):
                self.read(rows)

    def test_unavailable_or_oversize(self):
        with patch("maplist.urlopen", side_effect=TimeoutError), self.assertRaises(GameError):
            agent.maplist_maps()
        with patch("maplist.urlopen", return_value=BytesIO(b" " * (maplist.MAX_BYTES + 1))):
            with self.assertRaisesRegex(GameError, "too large"):
                agent.maplist_maps()


@patch("agent_mcp.time.sleep")
@patch("agent_mcp.call")
@patch("maplist.current", return_value=[ENTRY])
class MapLaunchTests(unittest.TestCase):
    playing = dict(inMatch=True, coop=False, chimps=True, difficulty="Hard", customMapCode=ENTRY["code"])

    def test_polls_after_one_submission(self, current, game, sleep):
        game.side_effect = [{}, {"inMatch": False, "mapLoad": {"status": "downloading"}}, self.playing]
        result = agent.maplist_play(" zffysbf ")
        self.assertEqual(result, {"map": ENTRY, "status": "loaded", "state": self.playing})
        self.assertEqual(game.call_args_list, [call("maplist_play", code="ZFFYSBF"),
                                               call("state", compact=True), call("state", compact=True)])

    def test_no_submission_for_invalid_or_unlisted_code(self, current, game, sleep):
        for code in ("https://invalid.example", "ZFFYSB1", "ßABCDE", "ZAAAAAA"):
            with self.assertRaises((ValueError, GameError)):
                agent.maplist_play(code)
        current.assert_called_once_with()
        game.assert_not_called()

    def test_propagates_save_guard(self, current, game, sleep):
        game.side_effect = GameError("This custom map already has a save")
        with self.assertRaisesRegex(GameError, "save"):
            agent.maplist_play(ENTRY["code"])
        game.assert_called_once()

    def test_fails_on_native_error_or_wrong_game(self, current, game, sleep):
        for status in ({"inMatch": False, "mapLoad": {"status": "failed", "reason": "Bad map"}},
                       dict(self.playing, customMapCode="ZAAAAAA"), dict(self.playing, coop=True),
                       dict(self.playing, chimps=False), dict(self.playing, difficulty="Easy")):
            game.side_effect = [{}, status]
            with self.subTest(status=status), self.assertRaises(GameError):
                agent.maplist_play(ENTRY["code"])

    def test_no_retry_or_popup_action(self, current, game, sleep):
        for popup in (False, True):
            game.reset_mock()
            game.side_effect = [{}, {"inMatch": False, "popup": popup}]
            with patch("agent_mcp.time.monotonic", side_effect=[0, 10]):
                result = agent.maplist_play(ENTRY["code"], seconds=1)
            self.assertEqual(result["status"], "popup" if popup else "timeout")
            self.assertEqual(game.call_count, 2)
