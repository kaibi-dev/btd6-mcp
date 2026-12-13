"""Local CLI and transport for BloonsAgent. No network or arbitrary method calls."""
import json
import struct
import sys
import time

PIPE = r"\\.\pipe\BloonsAgent.v1"


class GameError(RuntimeError):
    pass


def frame(request):
    data = json.dumps(request, allow_nan=False, separators=(",", ":")).encode()
    if len(data) > 65536:
        raise ValueError("Request exceeds 64 KiB")
    return struct.pack("<I", len(data)) + data


def receive(read):
    def exact(size):
        buf = bytearray()
        while len(buf) < size:
            block = read(size - len(buf))
            if not block:
                raise GameError("Disconnected. Check state before retrying.")
            buf.extend(block)
        return buf

    (size,) = struct.unpack("<I", exact(4))
    if not 1 <= size <= 32 * 1024 * 1024:
        raise GameError("Bad response length")
    try:
        return json.loads(exact(size))
    except ValueError as exc:
        raise GameError("Invalid JSON from game. Inspect state before repeating an action.") from exc


def unwrap(response):
    """Interpret the v1 envelope only after acknowledging the complete frame."""
    if isinstance(response, dict):
        if response.get("ok") is True and "result" in response:
            return response["result"]
        if response.get("ok") is False and isinstance(response.get("error"), str):
            raise GameError(response["error"])
    raise GameError("Invalid game response. Inspect state before repeating an action.")


def call(op, **args):
    import ctypes
    import msvcrt
    from ctypes import wintypes

    peek = ctypes.WinDLL("kernel32", use_last_error=True).PeekNamedPipe
    peek.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p,
                     ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    packet = frame({"op": op, **{k: v for k, v in args.items() if v is not None}})
    try:
        with open(PIPE, "r+b", buffering=0) as stream:
            handle = msvcrt.get_osfhandle(stream.fileno())
            stream.write(packet)
            deadline = time.monotonic() + 9

            def read(n):
                available = wintypes.DWORD()
                while time.monotonic() < deadline:
                    if not peek(handle, None, 0, None, ctypes.byref(available), None):
                        raise ctypes.WinError(ctypes.get_last_error())
                    if available.value:
                        return stream.read(min(available.value, n))
                    time.sleep(.01)
                raise GameError("Game timed out. Inspect state before repeating an action.")

            response = receive(read)
            stream.write(b"\x01")
    except OSError as exc:
        raise GameError(f"BloonsAgent unavailable ({exc.winerror or exc.errno}). Start modded BTD6 and check MelonLoader/Latest.log.") from exc
    return unwrap(response)


if __name__ == "__main__":
    try:
        print(json.dumps(call(sys.argv[1] if len(sys.argv) > 1 else "state",
                              **(json.loads(sys.argv[2]) if len(sys.argv) > 2 else {})),
                         ensure_ascii=True))
    except (GameError, ValueError) as exc:
        sys.exit(str(exc))
