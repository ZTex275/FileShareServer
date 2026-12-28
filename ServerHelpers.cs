using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace FileShareServer;

/// <summary>Сетевые и HTTP-вспомогательные функции.</summary>
public static class ServerHelpers
{
    private const byte PreferredLastOctet = 87;

    public sealed record LanEndpoint(string Url, string Adapter, int Priority);

    public sealed record SiteLink(string Label, string Url, bool Local);

    /// <summary>Относительный путь файла из заголовка загрузки (X-File-Path или X-File-Name).</summary>
    public static string? ReadUploadPath(HttpContext context)
    {
        var header = context.Request.Headers["X-File-Path"].ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            header = context.Request.Headers["X-File-Name"].ToString();
        }

        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(header);
        }
        catch (UriFormatException)
        {
            return header;
        }
    }

    /// <summary>Идентификатор сессии загрузки папки (файлы копятся во временной папке до упаковки в ZIP).</summary>
    public static string? ReadUploadSession(HttpContext context)
    {
        var header = context.Request.Headers["X-Upload-Session"].ToString();
        return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
    }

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
            .OrderBy(item => HasPreferredLastOctet(item.Url) ? 0 : 1)
            .ThenBy(item => item.Priority)
            .ThenBy(item => item.Adapter, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Url, StringComparer.Ordinal)
            .ToList();
    }

    private static bool HasPreferredLastOctet(string url)
    {
        var host = url;
        var schemeIndex = host.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            host = host[(schemeIndex + 3)..];
        }

        var colonIndex = host.IndexOf(':');
        if (colonIndex >= 0)
        {
            host = host[..colonIndex];
        }

        var parts = host.Split('.');
        return parts.Length == 4 &&
               byte.TryParse(parts[3], out var last) &&
               last == PreferredLastOctet;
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
