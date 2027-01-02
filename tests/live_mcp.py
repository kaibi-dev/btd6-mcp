"""Read-only MCP probe by default. --sandbox plays one round on Logs from the main menu."""
import asyncio
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import agent_mcp  # adds local SDK to sys.path
from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client


async def main():
    config = StdioServerParameters(command=sys.executable, args=[str(ROOT / "agent_mcp.py")])
    async with stdio_client(config) as (reader, writer), ClientSession(reader, writer) as client:
        await client.initialize()
        tools = await client.list_tools()
        print(len(tools.tools), "tools")
        assert len(tools.tools) >= 61
        assert {"maplist_maps", "maplist_play", "menu_state", "menu_back", "finish_game"} <= {t.name for t in tools.tools}

        async def run(name, expect_error=False, **args):
            response = await client.call_tool(name, args)
            assert response.isError == expect_error, (name, response.content[:1])
            if expect_error:
                print("Rejected", name, response.content[0].text[:100])
                return
            values = [json.loads(x.text) for x in response.content]
            return values[0] if len(values) == 1 else values

        if "--offline" in sys.argv:
            await run("messageboards")
            print("Stdio discovery and offline archive query passed")
            return
        status = await run("state", compact=True)
        print(status)
        if "--sandbox" not in sys.argv:
            return
        assert status["phase"] == "menu"
        assert status.get("version") == "1.4.1"
        assert (await run("lobby_state"))["screen"] == "main"
        logs = next(m for m in await run("maps") if m["id"] == "Logs")
        assert not logs["saved"] and logs["unlocked"]
        await run("new_game", map="Logs", difficulty="Easy", mode="Sandbox")
        for _ in range(80):
            await asyncio.sleep(.25)
            status = await run("state", compact=True)
            if status["inMatch"]:
                break
        print(status)
        assert status["mode"] == "Sandbox" and status["map"] == "Logs"
        match = status["match"]
        assert status["endRound"] == 40
        assert (await run("map_geometry", areas=True))["paths"]
        assert (await run("micro_status"))["status"] == "idle"
        future = await run("micro", match=match, steps=[{"op": "start", "round": 10}])
        assert (await run("micro_cancel", match=match, id=future["id"]))["status"] == "cancelled"
        assert (await run("rounds", count=1))["groups"]
        assert any(t["tower"] == "DartMonkey" for t in await run("shop"))
        point = {"x": -90, "y": -45}
        assert (await run("find_placements", match=match, tower="DartMonkey"))["sites"]
        probe = await run("placements", tower="DartMonkey", points=[point])
        assert probe["points"][0]["valid"]
        await run("place", expect_error=True, match="stale", tower="DartMonkey", **point)
        await run("chat_send", expect_error=True, match=match, text="solo test")
        await run("place", match=match, tower="DartMonkey", **point)
        await asyncio.sleep(.35)
        t = (await run("state"))["towers"][0]
        print("Placement", t["x"], t["y"])
        assert t["x"] == point["x"] and t["y"] == point["y"]
        detail = await run("tower_detail", id=t["id"])
        print(detail["attacks"])
        await run("upgrade", match=match, id=t["id"], path=1)
        await asyncio.sleep(.25)
        assert (await run("state"))["towers"][0]["tiers"] == [0, 1, 0]
        await run("set_option", match=match, option="speed", enabled=True)
        await run("game_action", match=match, action="start")
        await asyncio.sleep(.5)
        assert (await run("bloons"))["total"] > 0
        assert (await run("threats"))["lanes"]
        await run("projectiles")
        await run("set_option", match=match, option="pause", enabled=True)
        assert (await run("state", compact=True))["paused"]
        await run("set_option", match=match, option="pause", enabled=False)
        result = await run("wait_for", match=match, condition="round_end", seconds=40)
        assert result["reason"] == "round_end", result
        print("Round completed", result["state"]["round"])
        await run("tower_action", match=match, action="sell", id=t["id"])
        await asyncio.sleep(.35)
        assert not (await run("state"))["towers"]
        events = (await run("events", after=status["seq"]))["events"]
        assert {"placed", "upgraded", "round_started", "round_ended", "sold"} <= {e["kind"] for e in events}
        await run("place", match=match, tower="DartMonkey", **point)
        await asyncio.sleep(.35)
        assert (await run("state"))["towers"]
        await run("game_action", match=match, action="restart")
        await asyncio.sleep(2)
        reset = await run("state")
        assert reset["match"] != match and reset["round"] == 1 and not reset["towers"], reset
        await run("game_action", match=reset["match"], action="home")
        print("MCP live test passed")


if __name__ == "__main__":
    asyncio.run(main())
