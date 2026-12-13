"""Read per-session traces offline and build a private, self-contained messageboard."""
import json
import os
import re
from pathlib import Path
from tempfile import NamedTemporaryFile

ROOT = Path(os.getenv("LOCALAPPDATA", Path.home())) / "BloonsAgent" / "Boards"
BOARD = re.compile("[a-f0-9]{12}")
VISIBLE = {"imported", "incoming", "outgoing", "emote", "emote_submitted",
           "request_cash_submitted", "send_cash_submitted", "cash_received", "cash_request_received",
           "cash_notice", "cash_notice_receipt", "agent_ready", "popup_opened", "popup_changed",
           "popup_closed", "control_submitted", "play_resumed", "defeat", "victory"}


def _rows(board):
    if not BOARD.fullmatch(board):
        raise ValueError("Use a board ID from messageboards")
    path = ROOT / (board + ".jsonl")
    if path.is_symlink() or not path.is_file():
        raise ValueError("No local board with that ID")
    with path.open(encoding="utf-8") as f:
        for i, line in enumerate(f, 1):
            try:
                entry = json.loads(line)
                if not isinstance(entry, dict) or not isinstance(entry.get("kind"), str):
                    raise ValueError
            except ValueError:
                # A live append or interrupted write must not hide earlier messages.
                entry = {"kind": "incomplete_row"}
            yield {**entry, "row": i}


def list_boards():
    if not ROOT.exists():
        return []
    result = []
    for path in sorted(ROOT.glob("*.jsonl"), key=lambda p: p.stat().st_mtime, reverse=True):
        if not BOARD.fullmatch(path.stem) or path.is_symlink():
            continue
        rows = list(_rows(path.stem))
        if not rows:
            continue
        header = rows[0].get("data") or rows[0]
        result.append({"board": path.stem, "opened": rows[0].get("at"), "updated": rows[-1].get("at"),
                       "stage": header.get("stage", "match"), "map": header.get("map"),
                       "difficulty": header.get("difficulty"), "mode": header.get("mode"),
                       "messages": sum(r.get("kind") in VISIBLE for r in rows), "rows": len(rows)})
    return result


def _with_receipts(board):
    rows = list(_rows(board))
    receipts = {}
    for r in rows:
        data = r.get("data") or {}
        if r["kind"] in ("delivered", "unconfirmed", "cancelled") and data.get("nonce"):
            receipts.setdefault(data["nonce"], {})[str(data.get("player", data.get("to")))] = r["kind"]
    for r in rows:
        if r["kind"] == "outgoing":
            r["receipts"] = receipts.get((r.get("data") or {}).get("nonce"), {})
    return rows


def read(board, after=0, limit=100, traces=False, search=""):
    if not 1 <= limit <= 500 or after < 0:
        raise ValueError("Choose a nonnegative cursor and a limit of 1–500")
    rows = _with_receipts(board)
    result = []
    cursor = after
    for r in rows:
        if r["row"] <= after:
            continue
        cursor = r["row"]
        if not traces and r["kind"] not in VISIBLE:
            continue
        if search and search.casefold() not in json.dumps(r, ensure_ascii=False).casefold():
            continue
        result.append(r)
        if len(result) == limit:
            break
    return {"board": board, "after": cursor, "more": cursor < len(rows), "entries": result}


def export():
    ROOT.mkdir(parents=True, exist_ok=True)
    boards = list_boards()
    for board in boards:
        board["entries"] = _with_receipts(board["board"])
    data = json.dumps(boards).replace("<", "\\u003c").replace(">", "\\u003e").replace("&", "\\u0026")
    html = Path(__file__).with_name("messageboard.html").read_text(encoding="utf-8")
    destination = ROOT / "index.html"
    with NamedTemporaryFile(dir=ROOT, mode="w", encoding="utf-8", delete=False) as output:
        output.write(html.replace("/*ARCHIVE*/[]", data))
    Path(output.name).replace(destination)
    return str(destination)


if __name__ == "__main__":
    print(export())
