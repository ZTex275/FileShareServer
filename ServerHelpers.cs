using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace FileShareServer;

/// <summary>Сетевые и HTTP-вспомогательные функции.</summary>
public static class ServerHelpers
{
    public sealed record LanEndpoint(string Url, string Adapter, int Priority);

    public sealed record SiteLink(string Label, string Url, bool Local);

    /// <summary>Ссылки на страницу скачивания: сетевые адреса для получателей и localhost для этого ПК.</summary>
    public static IReadOnlyList<SiteLink> GetSiteLinks(int port)
    {
        var links = GetLanEndpoints(port)
            .Select(endpoint => new SiteLink(endpoint.Adapter, endpoint.Url, Local: false))
            .ToList();
        links.Add(new SiteLink("На этом компьютере", $"http://localhost:{port}/", Local: true));
        return links;
    }

    public static IReadOnlyList<LanEndpoint> GetLanEndpoints(int port)
    {
        var found = new List<(string Ip, string Adapter)>();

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
                        // APIPA — адрес выдан без DHCP, по нему обычно нет связи с другими компьютерами.
                        continue;
                    }

                    found.Add((ip, networkInterface.Name));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Не удалось получить список интерфейсов — покажем хотя бы localhost.
        }

        return found
            .GroupBy(item => item.Ip, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(item => new LanEndpoint($"http://{item.Ip}:{port}/", item.Adapter, GetAddressPriority(item.Ip)))
            .OrderBy(item => item.Priority)
            .ThenBy(item => item.Adapter, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Url, StringComparer.Ordinal)
            .ToList();
    }

    public static long? GetFileSizeOrNull(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "0 Б";
        }

        if (bytes < 1024)
        {
            return $"{bytes} Б";
        }

        string[] units = ["КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        var unitIndex = -1;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        var digits = value >= 100 ? 0 : value >= 10 ? 1 : 2;
        return $"{value.ToString("F" + digits, System.Globalization.CultureInfo.CurrentCulture)} {units[unitIndex]}";
    }

    /// <summary>Заголовок Content-Disposition с ASCII-запасным именем и UTF-8 именем по RFC 5987.</summary>
    public static string BuildAttachmentDisposition(string fileName)
    {
        var fallback = new StringBuilder(fileName.Length);
        foreach (var ch in fileName)
        {
            fallback.Append(ch is >= ' ' and <= '~' and not '"' and not '\\' ? ch : '_');
        }

        var encoded = Uri.EscapeDataString(fileName);
        return $"attachment; filename=\"{fallback}\"; filename*=UTF-8''{encoded}";
    }

    public static IResult ShareNotFound() =>
        Results.NotFound("Файл или папка больше не существует.");

    public static async Task<IResult> SendDirectoryAsync(HttpContext context, ShareItem item)
    {
        var archiveName = ZipStreamer.GetArchiveName(item);
        var response = context.Response;

        response.ContentType = "application/zip";
        response.Headers.ContentDisposition = BuildAttachmentDisposition(archiveName + ".zip");
        response.Headers.CacheControl = "no-store";

        try
        {
            await ZipStreamer.WriteDirectoryAsync(item.FullPath, archiveName, response.Body, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Клиент отменил скачивание — штатная ситуация.
        }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Соединение оборвалось во время отправки архива.
        }

        return Results.Empty;
    }

    private static int GetAddressPriority(string ip)
    {
        var parts = ip.Split('.');
        if (parts.Length == 4 && byte.TryParse(parts[0], out var first) && byte.TryParse(parts[1], out var second))
        {
            if (first == 192 && second == 168)
            {
                return 0;
            }

            if (first == 10)
            {
                return 1;
            }

            if (first == 172 && second is >= 16 and <= 31)
            {
                return 2;
            }
        }

        return 3;
    }
}
