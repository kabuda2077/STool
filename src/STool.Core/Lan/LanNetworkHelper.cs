using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace STool.Core.Lan;

public static class LanNetworkHelper
{
    private static readonly string[] VirtualKeywords =
    [
        "wsl", "hyper-v", "vethernet", "docker", "vmware", "virtualbox", "vbox",
        "virtual", "vpn", "wireguard", "tailscale", "zerotier", "clash", "mihomo",
        "tun", "tap", "wintun", "hamachi", "radmin", "sing-box", "nekobox", "loopback"
    ];

    public static string GetBestLanIpv4Address()
    {
        var candidates = new List<(IPAddress Ip, int Score)>();

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return "127.0.0.1";
        }

        foreach (var ni in interfaces)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (IsVirtualAdapter(ni.Name, ni.Description)) continue;

            IPInterfaceProperties props;
            try
            {
                props = ni.GetIPProperties();
            }
            catch
            {
                continue;
            }
            var hasGateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.Any.Equals(g.Address));

            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var ip = ua.Address;
                if (IPAddress.IsLoopback(ip)) continue;

                var bytes = ip.GetAddressBytes();
                // Skip APIPA link-local (169.254.x.x) and CGNAT/VPN (100.64.0.0/10)
                if (bytes[0] == 169 && bytes[1] == 254) continue;
                if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) continue;

                var score = 0;
                if (hasGateway) score += 100;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 30;
                else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 25;

                if (bytes[0] == 192 && bytes[1] == 168) score += 50;
                else if (bytes[0] == 10) score += 35;
                else if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) score += 20;

                candidates.Add((ip, score));
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .Select(c => c.Ip.ToString())
            .FirstOrDefault() ?? "127.0.0.1";
    }

    public static bool IsVirtualAdapter(string? name, string? description)
    {
        var combined = $"{name} {description}".ToLowerInvariant();
        return VirtualKeywords.Any(k => combined.Contains(k, StringComparison.Ordinal));
    }

    public static int FindAvailablePort(int startPort = 17655)
    {
        for (var port = Math.Clamp(startPort, 1024, 65000); port < 65500; port++)
        {
            if (IsPortAvailable(port))
            {
                return port;
            }
        }

        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        var chosen = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return chosen;
    }

    public static bool IsPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
