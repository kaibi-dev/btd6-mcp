using System.Runtime.InteropServices;
using Il2CppSteamworks;

namespace BloonsAgent;

// Steam's existing game client owns initialization. Only use our channel and explicitly
// paired IDs. Never open a public lobby or send a Steam friends chat message.
internal sealed class SteamChat
{
    private const int Channel = 0x42413632;
    private const int Reliable = 8;
    private const string Api = "steam_api64";
    private readonly Dictionary<int, ulong> peers = new();
    private readonly HashSet<int> live = new();
    public int[] Paired => peers.Keys.ToArray();
    public int[] Connected => live.ToArray();
    public bool Ready(int player) => live.Contains(player);
    public string? Error { get; private set; }

    [DllImport(Api)] private static extern IntPtr SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
    [DllImport(Api)] private static extern void SteamAPI_SteamNetworkingIdentity_SetSteamID64([In, Out] byte[] id, ulong value);
    [DllImport(Api)] private static extern ulong SteamAPI_SteamNetworkingIdentity_GetSteamID64(IntPtr id);
    [DllImport(Api)] private static extern int SteamAPI_ISteamNetworkingMessages_SendMessageToUser(
        IntPtr api, byte[] identity, byte[] data, uint length, int flags, int channel);
    [DllImport(Api)] private static extern int SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(
        IntPtr api, int channel, out IntPtr msg, int count);
    [DllImport(Api)] private static extern void SteamAPI_SteamNetworkingMessage_t_Release(IntPtr message);
    [DllImport(Api)] private static extern void SteamAPI_ISteamNetworkingMessages_CloseChannelWithUser(
        IntPtr api, byte[] identity, int channel);

    private static byte[] Identity(ulong value)
    {
        var id = new byte[136];
        SteamAPI_SteamNetworkingIdentity_SetSteamID64(id, value);
        return id;
    }

    private static IntPtr Client()
    {
        var api = SteamClient.IsValid ? SteamAPI_SteamNetworkingMessages_SteamAPI_v002() : IntPtr.Zero;
        if (api == IntPtr.Zero) throw new InvalidOperationException("Steam Networking Messages unavailable");
        return api;
    }

    public static string? LocalId() => SteamClient.IsValid ? SteamClient.SteamId.Value.ToString() : null;

    public void Pair(int player, ulong value)
    {
        if ((value >> 32) != 0x01100001 || value == 0x0110000100000000 || LocalId() == value.ToString() ||
            peers.Any(kv => kv.Value == value && kv.Key != player))
            throw new ArgumentException("Enter the other player's SteamID64");
        _ = Client();
        Unpair(player);
        peers[player] = value;
        Error = null;
    }

    public void Unpair(int player)
    {
        live.Remove(player);
        if (peers.Remove(player, out var id))
        {
            try { SteamAPI_ISteamNetworkingMessages_CloseChannelWithUser(Client(), Identity(id), Channel); }
            catch (Exception e) { Error = e.GetType().Name; }
        }
    }

    public void Clear()
    {
        foreach (int player in Paired) Unpair(player);
        Error = null;
    }

    public void Send(ChatPacket packet)
    {
        var bytes = packet.Encode();
        int result = SteamAPI_ISteamNetworkingMessages_SendMessageToUser(Client(), Identity(peers[packet.to]),
            bytes, (uint)bytes.Length, Reliable, Channel);
        if (result != 1) throw new InvalidOperationException($"Steam send returned {result}");
    }

    public void Poll(string room, int self, Action<ChatPacket> accept)
    {
        if (peers.Count == 0) return;
        try
        {
            var api = Client();
            for (int i = 0; i < 8; i++)
            {
                if (SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(api, Channel, out var msg, 1) != 1) break;
                try
                {
                    // SteamNetworkingMessage_t's Win64 prefix is data*, int size,
                    // HSteamNetConnection (uint32), then SteamNetworkingIdentity.
                    int size = Marshal.ReadInt32(msg, 8);
                    if (size < 1 || size > ChatPacket.MaxBytes) continue;
                    ulong from = SteamAPI_SteamNetworkingIdentity_GetSteamID64(msg + 16);
                    var data = new byte[size];
                    Marshal.Copy(Marshal.ReadIntPtr(msg), data, 0, size);
                    var p = ChatPacket.Decode(data);
                    if (p == null || p.room != room || p.to != self ||
                        !peers.TryGetValue(p.player, out var expected) || expected != from) continue;
                    if (p.kind is "hello" or "welcome") live.Add(p.player);
                    if (live.Contains(p.player)) accept(p);
                }
                finally { SteamAPI_SteamNetworkingMessage_t_Release(msg); }
            }
            Error = null;
        }
        catch (Exception e) { Error = e.GetType().Name; }
    }
}
