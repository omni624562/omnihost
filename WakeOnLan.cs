using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RemoteHub;

/// <summary>Wake-on-LAN：送喚醒封包（magic packet），以及從 ARP 表查出同一個區域網路主機的網路卡位址。</summary>
static class WakeOnLan
{
    /// <summary>解析網路卡位址：12 個十六進位數字，可用「-」「:」「.」或空白分隔。格式錯誤回傳 null。</summary>
    public static byte[]? ParseMac(string text)
    {
        string hex = string.Concat(text.Where(c => c is not ('-' or ':' or '.' or ' ')));
        if (hex.Length != 12) return null;
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return null; }
    }

    public static string Format(byte[] mac) => string.Join("-", mac.Select(b => b.ToString("X2")));

    /// <summary>
    /// 從這台電腦每張網路卡送出喚醒封包（6 個 FF＋位址重複 16 次，UDP 9），
    /// 同時送到該網段的廣播位址與 255.255.255.255，多張網卡時才會走到對的網段。
    /// </summary>
    public static async Task SendAsync(byte[] mac)
    {
        var packet = new byte[102];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (int i = 0; i < 16; i++) mac.CopyTo(packet, 6 + i * 6);

        int sent = 0;
        foreach (var (address, mask) in LocalIPv4())
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(address, 0)) { EnableBroadcast = true };
                await udp.SendAsync(packet, new IPEndPoint(Broadcast(address, mask), 9));
                await udp.SendAsync(packet, new IPEndPoint(IPAddress.Broadcast, 9));
                sent++;
            }
            catch (SocketException) { } // 這張網卡送不出去就換下一張
        }
        if (sent == 0) // 沒有可用的網卡位址時，交給系統選
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            await udp.SendAsync(packet, new IPEndPoint(IPAddress.Broadcast, 9));
        }
    }

    /// <summary>
    /// 查主機的網路卡位址（主機要跟這台電腦在同一個網段，且剛連線過、在 ARP 表裡）。查不到回傳 null。
    /// </summary>
    public static async Task<string?> LearnMacAsync(string host)
    {
        try
        {
            var ip = (await Dns.GetHostAddressesAsync(host)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ip == null || IPAddress.IsLoopback(ip)) return null;
            // 不在同一個網段時 ARP 查到的會是路由器，不能用
            if (!LocalIPv4().Any(l => Network(l.Address, l.Mask) == Network(ip, l.Mask))) return null;
            return await Task.Run(() =>
            {
                var mac = new byte[6];
                int len = mac.Length;
                if (SendARP(BitConverter.ToInt32(ip.GetAddressBytes()), 0, mac, ref len) != 0 || len != 6 || mac.All(b => b == 0))
                    return null;
                return Format(mac);
            });
        }
        catch (SocketException) { return null; }
    }

    static IEnumerable<(IPAddress Address, IPAddress Mask)> LocalIPv4() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask is not null)
            .Select(u => (u.Address, u.IPv4Mask));

    static uint ToUInt(IPAddress a) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());
    static uint Network(IPAddress a, IPAddress mask) => ToUInt(a) & ToUInt(mask);
    static IPAddress Broadcast(IPAddress a, IPAddress mask)
    {
        var bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, ToUInt(a) | ~ToUInt(mask));
        return new IPAddress(bytes);
    }

    [DllImport("iphlpapi.dll")]
    static extern int SendARP(int destIp, int srcIp, byte[] macAddr, ref int physicalAddrLen);
}
