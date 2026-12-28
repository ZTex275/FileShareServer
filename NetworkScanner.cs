using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace FileShareServer;

/// <summary>Сеть, в пределах которой ищем компьютеры (не крупнее /24).</summary>
public sealed record LocalNetwork(string Adapter, string Ip, string Subnet);

public sealed record DiscoveredComputer(string Ip, string? Name, string? Adapter, bool Ping, bool Smb);

/// <summary>
/// Поиск компьютеров в непосредственно подключённых сетях: ping, порт SMB (445) и обратное имя DNS.
/// Чужие адреса не перебираются — только собственные сети этого компьютера.
/// </summary>
public static class NetworkScanner
{
    private const int MaxConcurrency = 96;
    private const int TcpTimeoutMs = 300;
    private const int PingTimeoutMs = 450;
    private const int DnsTimeoutMs = 700;
    private const int SmbPort = 445;

    public static IReadOnlyList<LocalNetwork> GetLocalNetworks()
    {
        var result = new List<LocalNetwork>();

        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (networkInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = networkInterface.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                foreach (var unicast in properties.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any))
                    {
                        continue;
                    }

                    var ip = address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var prefix = Math.Max(unicast.PrefixLength, 24);
                    if (prefix >= 31)
                    {
                        continue;
                    }

                    var mask = 0xFFFFFFFFu << (32 - prefix);
                    var network = ToUInt(address) & mask;
                    var broadcast = network | ~mask;
                    if (broadcast <= network + 1)
                    {
                        continue;
                    }

                    result.Add(new LocalNetwork(networkInterface.Name, ip, $"{FromUInt(network)}/{prefix}"));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Нет доступа к списку интерфейсов — поиск просто нечего будет делать.
        }

        return result
            .GroupBy(item => $"{item.Subnet}|{item.Adapter}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.Adapter, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Subnet, StringComparer.Ordinal)
            .ToList();
    }

    public static async Task<IReadOnlyList<DiscoveredComputer>> ScanAsync(CancellationToken cancellationToken)
    {
        var ownAddresses = GetOwnAddresses();
        var candidates = new Dictionary<uint, (string Ip, string Adapter, IPAddress Address)>();

        foreach (var network in GetLocalNetworks())
        {
            var parts = network.Subnet.Split('/');
            if (parts.Length != 2 ||
                !IPAddress.TryParse(parts[0], out var baseAddress) ||
                !int.TryParse(parts[1], out var prefix) ||
                prefix is < 24 or > 30)
            {
                continue;
            }

            var mask = 0xFFFFFFFFu << (32 - prefix);
            var start = ToUInt(baseAddress) & mask;
            var end = start | ~mask;

            for (var value = start + 1; value < end; value++)
            {
                if (ownAddresses.Contains(value) || candidates.ContainsKey(value))
                {
                    continue;
                }

                candidates[value] = (FromUInt(value), network.Adapter, FromUIntAddress(value));
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var found = new ConcurrentBag<DiscoveredComputer>();
        using var gate = new SemaphoreSlim(MaxConcurrency);

        var tasks = candidates.Values.Select(async candidate =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var pingTask = PingAsync(candidate.Address, cancellationToken);
                var smbTask = IsPortOpenAsync(candidate.Address, SmbPort, TcpTimeoutMs, cancellationToken);
                await Task.WhenAll(pingTask, smbTask);

                var ping = await pingTask;
                var smb = await smbTask;
                if (!ping && !smb)
                {
                    return;
                }

                var name = await ResolveNameAsync(candidate.Address, cancellationToken);
                found.Add(new DiscoveredComputer(candidate.Ip, name, candidate.Adapter, ping, smb));
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);

        return found
            .OrderByDescending(item => item.Smb)
            .ThenBy(item => item.Name is null ? 1 : 0)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => ToUInt(IPAddress.Parse(item.Ip)))
            .ToList();
    }

    private static async Task<bool> PingAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(PingTimeoutMs), null, null, cancellationToken);
            return reply.Status == IPStatus.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is PingException or SocketException or OperationCanceledException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<bool> IsPortOpenAsync(IPAddress address, int port, int timeoutMs, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);

        try
        {
            await client.ConnectAsync(address, port, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<string?> ResolveNameAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(address).WaitAsync(TimeSpan.FromMilliseconds(DnsTimeoutMs), cancellationToken);
            var name = entry.HostName?.TrimEnd('.');
            if (string.IsNullOrWhiteSpace(name) || IPAddress.TryParse(name, out _))
            {
                return null;
            }

            return name;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    private static HashSet<uint> GetOwnAddresses()
    {
        var own = new HashSet<uint> { ToUInt(IPAddress.Loopback), ToUInt(IPAddress.Any) };

        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        own.Add(ToUInt(unicast.Address));
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Без полного списка своих адресов тоже можно искать.
        }

        return own;
    }

    private static uint ToUInt(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static IPAddress FromUIntAddress(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    private static string FromUInt(uint value) =>
        $"{(value >> 24) & 255}.{(value >> 16) & 255}.{(value >> 8) & 255}.{value & 255}";
}
