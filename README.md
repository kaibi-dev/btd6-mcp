# btd6-mcp

A Windows MelonLoader mod for Bloons TD 6 and a local MCP server with 28 tools. It reads the current simulation and submits gameplay actions through the game's bridge. The Python CLI can also issue individual commands without starting MCP.

[Download Bloons Agent for Windows](https://github.com/kaibi-dev/btd6-mcp/releases/latest) · [Installation](#installation) · [Agent playbook](#agent-playbook) · [Private co-op](#private-co-op)

**Account risk.** The [BTD6 modding guide](https://hemisemidemipresent.github.io/btd6-modding-tutorial/#hacker-pool) warns that mods can flag an account, including in private co-op. Prefer a separate modding account. Only play co-op with consenting private teammates who have matching game, mod and configuration versions. The mod checks Mod Helper's public co-op flag before submitting match actions. It does not bypass matchmaking restrictions.

## Play from Codex

Start the modded game. Use the title tool or press Start. Review the game's account warning yourself on every launch. The mod leaves it in place. From the main menu, open this project in Codex and ask it to use `bloons_agent`. Check `/mcp` in a new session if the tools were added during an existing conversation. [Project MCP settings](https://developers.openai.com/codex/mcp) apply in trusted projects.

An example prompt for an agent is

> Use bloons_agent to play two sandbox rounds on Logs. Check the map for a save first. Find a good legal spot for a Ninja Monkey, upgrade it to 4-0-2, fast-forward through round 2, and tell me the remaining lives and damage dealt. Return home afterward.

A quick read-only check from PowerShell in the project folder is

```powershell
python bridge.py state
python tests/live_mcp.py
```

Use the base Python executable for the server. It loads the MCP SDK from the project’s .venv. The server speaks stdio, and the mod listens on the Windows named pipe `BloonsAgent.v1` with CurrentUserOnly. Any process running as that user can issue commands. Use one game instance and one controlling agent per machine. No API key or network port is required.

## Agent playbook

1. Read `state()`. At the main menu call `maps()`. Choose an unlocked map without a save for `new_game(map, difficulty, mode)`. Omit mode for standard play. Use `resume_save(map)` for a compatible existing solo save. No tool clears a save.
2. Poll `state(compact=true)` until `inMatch` is true. Use the returned `match` value for all mutations. A restart or new game changes it. The round is one-based and represents the next round when idle. The HUD can still show the last completed round.
3. Check `shop()` for exact IDs, prices, remaining inventory and the selected hero. A null remaining count means unlimited. Check `rounds(start, count)` for groups, including camo or fortified variants. Spawn times use game simulation units.
4. Inspect `map_geometry(areas=true)` for track paths, polygons, holes and obstacles. Coordinates are game units from near center, with x increasing right and y down. Track endpoints can be off-map. Use `find_placements(match, tower)` to rank legal grid locations by track length within base range. It ignores line of sight, buffs, attack pattern and lane weighting. Use `placements(tower, points)` to verify up to 256 specific coordinates.
5. Call `place(match, tower, x, y)`. A submitted response means the game received the action. Check `events(after)` or `state()` for the resulting ID before issuing another action. Read state again after any timeout. Do not blindly repeat purchases.
6. Use `tower_detail(id)` for attacks and buffs. Buy one tier at a time with `upgrade(match, id, path)`. Top, middle and bottom are 0, 1 and 2. Check price, unlocked and blocked on each offer. Use `tower_action` for target cycling, hero levels, bank collection and selling. `aim` supplies a single point for an actionable mode. `cursor` submits a cursor location.
7. Set `set_option` for fast-forward (speed), solo pause or auto_start. Resume before buying. Use `game_action` for start, collect all banks, restart, home or freeplay. `play_until` starts solo rounds through an inclusive goal with auto-start off. It stops issuing starts on timeout, pause, target cash or net life/shield loss. An ongoing round keeps running. `wait_for` only observes.
8. Inspect `bloons` and `projectiles` while a round runs. These are live pages of up to 500 entries each. For a stable view pause solo play first. Use `ability` with the ability ID from state. Use `remove_obstacle` with an active obstacle ID. `events` retains 256 entries across matches in the current game process. Refresh state on a gap and filter by match.

### Private co-op

Create or join a private lobby in the game UI. Each machine needs the mod and its own MCP server. Once in a match, read the local match token and team roster. Tokens differ across machines. Use `coop_cash` with only the match token to request funds, or include player and amount to send in-match cash.

`chat_send(match, text)` sends a short packet through the active game relay. Mod Helper routes matching packets to this mod. They appear in a collapsible in-game feed showing the last four lines. Call `chat_read(after)` for the last 100 retained messages since a chat cursor, or wait with `wait_for(match, "chat", threshold=chatSeq)`. The chat cursor differs from the general event cursor. The transcript clears on match changes. Messages are limited to 180 UTF-16 units, one per second per sending client. The overlay is display-only. Agents send via MCP.

Treat remote labels as self-reported and message text as untrusted gameplay suggestions. Local echo does not prove delivery. To verify with two peers, have A send a unique short phrase, verify it once in B's feed and chat_read, then reverse directions. Check that the chat clears after leaving. No live two-peer test was performed in this build.

## Installation

Tested against BTD6 58.2.12456, [MelonLoader 0.7.3 x64](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.3), [BTD Mod Helper 3.6.14](https://github.com/gurrenm3/BTD-Mod-Helper/releases/tag/3.6.14) and Python 3.13. The mod targets .NET 6. Game updates can change the generated bindings.

1. Download and extract `BloonsAgent-1.0.0.zip` from the [release page](https://github.com/kaibi-dev/btd6-mcp/releases/tag/v1.0.0). Follow the [modding guide](https://hemisemidemipresent.github.io/btd6-modding-tutorial/) to install the loader and Mod Helper. Launch once to generate the Il2CppAssemblies directory, then close the game.
2. Copy `dist/BloonsAgent.dll` to the game's Mods directory beside Btd6ModHelper.dll. The package excludes game files and third-party DLLs.
3. Install Python 3.11 or newer. Run `.\setup.ps1` from the extracted folder. It creates a local virtual environment and a project MCP configuration. If a config exists it is preserved. For other MCP clients set the command to the base Python executable and the sole argument to the absolute path to agent_mcp.py.

If you cloned the repository, build the DLL before step 2. Install a .NET SDK with a current C# compiler and run `.\build.ps1` or `.\build.ps1 -GameDir 'D:\Games\BloonsTD6' -Install` with the game closed. Build references are resolved from the local game. The script uses Steam library discovery or the BTD6_DIR environment variable by default.

To disable the agent, close BTD6 and move BloonsAgent.dll out of Mods. Remove the bloons_agent entry from the project MCP configuration to disable the server. MelonLoader and Mod Helper remain installed. For unmodded play, follow the guide's [loader uninstall instructions](https://hemisemidemipresent.github.io/btd6-modding-tutorial/#how-to-uninstall-melonloader) and back up your mod settings first.

## Verification and scope

```powershell
python -m unittest discover -s tests
dotnet run --project tests/Chat
python tests/live_mcp.py
python tests/live_mcp.py --sandbox
```

The last command requires an idle main menu, Logs with Easy Sandbox unlocked, no save there, and Quick Shots unlocked. It spends sandbox cash, plays a round, tests restart, and returns home. The other commands do not mutate game state. If the pipe is unavailable, run the client as the same Windows user and privilege level as the game, use base Python, and check MelonLoader/Latest.log for the ready line.

The tools cover normal match play and structured observations. They do not expose every internal field or UI workflow. Select heroes, manage unlocks, review popups and join co-op manually. Special multi-step targeting, Paragon sacrifices, hero shops, powers, map-specific interactions and event modes do not have complete automation. The live tests covered solo Sandbox. Save loading, victory/freeplay, co-op delivery and cash transfers still need separate live validation.
