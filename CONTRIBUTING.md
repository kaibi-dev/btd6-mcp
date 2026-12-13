# Contributing to btd6-mcp

Use Windows, Python 3.11 or newer and the .NET 10 SDK for the standalone C# tests. Install the Python dependencies with `./setup.ps1` or `python -m pip install -r requirements.txt` in an activated environment. Run `python check.py` at the repository root. It exercises Python, the independent C# test executable and offline MCP discovery. It never submits a game action or connects to the chat relay.

For a protocol change, add a fixture to [test_bridge.py](tests/test_bridge.py). For a new tool, update [agent_mcp.py](agent_mcp.py), the mod operation handler, the README and the discovery checks together. For a scheduling change, test ordering and failure cases in [the C# harness](tests/Chat/Program.cs). Run live tests only when the prerequisites in the [README](README.md) are met.

Please submit source and synthetic fixtures. Keep game assemblies, local configurations, build products, chat logs, room codes and account details private. When reporting a bug, include the mod version, platform, operation and expected outcome. Use invented player and match identifiers.

## Architecture decisions

The project connects a local agent to one Windows game instance. The main invariant is that a lost reply cannot justify repeating a purchase or a transfer.

| Area | Decision and driver | Cost and failure behavior | Alternatives considered |
| --- | --- | --- | --- |
| Domain and boundaries | MCP owns public inputs, planning owns polling, the bridge owns transport, and the mod validates game actions on the main thread. | Changes cross languages. The mod rejects stale match IDs. | Direct UI scripting loses state checks. A new orchestration service adds a second controller. |
| Security and data | The pipe is scoped to the current Windows user. Private co-op chat and local archives are separate from the command transport. | The local account is trusted. Omit sensitive data from fixtures and errors. | A general network listener expands exposure. A separate identity service changes local setup. |
| Workflow and compatibility | Keep the v1 length-prefixed request and acknowledgement. Treat uncertain submissions as unresolved. | The caller must observe state after failures. Malformed responses become explicit errors. | Automatic retries risk duplicate actions. Durable queues would change input timing. |
| Release and reliability | A standalone check exercises protocol, C# logic and MCP discovery without proprietary assemblies. | It cannot verify Unity callbacks. Stop on a failed stage and document live coverage separately. | Import-only smoke tests miss transport failures. Requiring a modded game excludes contributors. |

This setup leaves hosting, tenant provisioning, regulation, physical safety, replication, cloud infrastructure, relay deployment, operations, pricing and commercial planning unchanged. No additional architecture gates apply.

## Code decisions

| Area | Choice and reason | Simpler and more elaborate alternatives |
| --- | --- | --- |
| Fit and responsibilities | Keep wire parsing in `bridge.py` so all clients share it. | Per-tool checks duplicate logic. A separate package complicates the Windows release. |
| Interfaces and types | Decode a boolean success flag and require the matching result or error field. Allow a null result. | Truthiness accepts malformed data. Per-operation result schemas would constrain future extensions. |
| State, errors and effects | Raise `GameError` on invalid responses without automatically repeating calls. | Raw key failures lack context. A recovery state machine would make transport decide game policy. |
| Dependencies and resources | Retain standard-library framing and the existing pipe lifetime. | Whole-stream reads can block. A new RPC dependency changes distribution. |
| Security and observability | Use fixed diagnostics for malformed input, keeping raw data out of those messages. | Dumping bytes risks disclosing player data. A telemetry service is unnecessary. |
| Compatibility and configuration | Preserve the wire format and CLI. Keep the one-command check independent of user-specific paths. | Hardcoded tool paths break clones. A configuration generator adds maintenance. |
| Tests, readability and enforcement | Exercise malformed, truncated and valid replies with in-memory fixtures, then run discovery against the real MCP SDK. | Success-only tests miss failures. Full game automation is unnecessary for protocol changes. |

No scheduling, concurrency, runtime performance, generic abstraction or other code changes are required for this setup.
