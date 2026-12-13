"""Check the client, standalone C# rules and MCP discovery without controlling a game."""

from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parent
CHECKS = (
    (sys.executable, "-m", "unittest", "discover", "-s", "tests"),
    ("dotnet", "run", "--project", "tests/Chat"),
    (sys.executable, "tests/live_mcp.py", "--offline"),
)


def main():
    for command in CHECKS:
        print("+", *command, flush=True)
        try:
            subprocess.run(command, cwd=ROOT, check=True)
        except FileNotFoundError:
            sys.exit(f"Missing executable {command[0]}. See CONTRIBUTING.md")
        except subprocess.CalledProcessError as error:
            sys.exit(error.returncode)


if __name__ == "__main__":
    main()
