import { DurableObject } from "cloudflare:workers";

// A socket only receives live encrypted frames for its own opaque room.
// Nothing is written to storage. The game clients own the messageboards.
export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const room = request.headers.get("X-Bloons-Room") ?? "";
    if (request.method !== "GET" || url.pathname !== "/v1" || url.search ||
        request.headers.get("Upgrade")?.toLowerCase() !== "websocket" ||
        request.headers.has("Origin") || !/^[A-F0-9]{64}$/.test(room))
      return new Response(null, {status: 404});
    const ip = request.headers.get("CF-Connecting-IP") ?? "unknown";
    if (!(await env.JOINS.limit({key: ip})).success)
      return new Response(null, {status: 429});
    return env.ROOMS.getByName(room).fetch(request);
  }
};

export class Room extends DurableObject {
  async fetch() {
    if (this.ctx.getWebSockets().length >= 6) return new Response(null, {status: 429});
    const [client, server] = Object.values(new WebSocketPair());
    this.ctx.acceptWebSocket(server);
    server.serializeAttachment({start: Date.now(), count: 0});
    return new Response(null, {status: 101, webSocket: client});
  }

  webSocketMessage(sender, bytes) {
    if (!(bytes instanceof ArrayBuffer) || bytes.byteLength < 41 ||
        bytes.byteLength > 1576 || new DataView(bytes).getUint32(0) !== 0x42414733) {
      sender.close(1008, "Invalid frame");
      return;
    }
    const rate = sender.deserializeAttachment();
    const now = Date.now();
    if (now - rate.start >= 1000) { rate.start = now; rate.count = 0; }
    if (++rate.count > 32) { sender.close(1008, "Slow down"); return; }
    sender.serializeAttachment(rate);
    for (const peer of this.ctx.getWebSockets()) {
      if (peer === sender || peer.readyState !== WebSocket.OPEN) continue;
      try { peer.send(bytes); } catch { peer.close(1011, "Reconnect"); }
    }
  }
}
