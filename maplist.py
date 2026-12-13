"""Read the current community Maplist. Gameplay downloads stay in BTD6."""
import json
import re
from urllib.request import Request, urlopen

from bridge import GameError


URL = "https://api.sarto.dev/btd6maplist/api/maps?format_id=1&per_page=50"
MAX_BYTES = 512 * 1024


def map_code(value):
    if not isinstance(value, str) or not re.fullmatch("[A-Za-z]{7}", value.strip()):
        raise ValueError("Use a seven-letter BTD6 map code")
    return value.strip().upper()


def current():
    request = Request(URL, headers={"Accept": "application/json", "User-Agent": "BloonsAgent/Maplist"})
    try:
        with urlopen(request, timeout=10) as response:
            raw = response.read(MAX_BYTES + 1)
        if len(raw) > MAX_BYTES:
            raise GameError("Maplist response was too large")
        rows = json.loads(raw)["data"]
        if not isinstance(rows, list) or not 1 <= len(rows) <= 50:
            raise ValueError("Unexpected map count")
        maps = []
        for row in rows:
            rank = row["placement_curver"]
            if type(rank) is not int or not 1 <= rank <= 50 or not isinstance(row["name"], str):
                raise ValueError("Invalid Maplist entry")
            maps.append({"rank": rank, "name": row["name"], "code": map_code(row["code"])})
        if any(len({m[key] for m in maps}) != len(maps) for key in ("code", "rank")):
            raise ValueError("Duplicate map code or rank")
    except OSError as exc:
        raise GameError("Could not reach the community Maplist") from exc
    except (KeyError, TypeError, ValueError) as exc:
        raise GameError("Invalid community Maplist response") from exc
    return sorted(maps, key=lambda m: m["rank"], reverse=True)
