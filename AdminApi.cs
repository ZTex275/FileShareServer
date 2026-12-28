using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace FileShareServer;

public sealed record AdminNetworkDto(string Adapter, string Ip, string Subnet);

public sealed record AdminLinkDto(string Label, string Url, bool Local);

public sealed record AdminShareDto(int Id, string Name, string Kind, long? Size);

public sealed record AdminOverviewDto(
    string HostName,
    int Port,
    string UploadDirectory,
    IReadOnlyList<AdminShareDto> Items,
    IReadOnlyList<AdminNetworkDto> Networks,
    IReadOnlyList<AdminLinkDto> Links);

public sealed record AdminSendRequest(int ItemId, string? Host, string? Destination);

public sealed record AdminRemoveRequest(int ItemId);

public sealed record AdminUploadResponse(bool Ok, string? Name, long Size, bool Shared, string? Error);

/// <summary>
/// Локальная панель отправки на другие компьютеры. Доступна только с этого же ПК (loopback)
/// и только с обязательным заголовком X-FileShare-Admin, чтобы чужие сайты не могли
/// дергать эти методы из браузера.
/// </summary>
public static class AdminApi
{
    public const string HeaderName = "X-FileShare-Admin";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim ScanLock = new(1, 1);

    public static bool IsLocalRequest(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (remote is null)
        {
            return false;
        }

        if (remote.IsIPv4MappedToIPv6)
        {
            remote = remote.MapToIPv4();
        }

        return IPAddress.IsLoopback(remote);
    }

    private static bool IsAdminRequest(HttpContext context) =>
        IsLocalRequest(context) &&
        string.Equals(context.Request.Headers[HeaderName].ToString(), "1", StringComparison.Ordinal);

    public static void MapAdminEndpoints(
        this WebApplication app,
        ShareCatalog catalog,
        UploadStore uploads,
        int port,
        Func<Action?>? getShutdown = null)
    {
        app.MapGet("/admin", (HttpContext context) =>
        {
            if (!IsLocalRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-cache";
            return Results.Content(UiPage.AdminHtml, "text/html; charset=utf-8");
        });

        app.MapGet("/api/admin/overview", (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var items = catalog.Snapshot()
                .Select(item => new AdminShareDto(
                    item.Id,
                    item.Name,
                    item.IsDirectory ? "folder" : "file",
                    item.IsDirectory ? null : ServerHelpers.GetFileSizeOrNull(item.FullPath)))
                .ToArray();
            var networks = NetworkScanner.GetLocalNetworks()
                .Select(network => new AdminNetworkDto(network.Adapter, network.Ip, network.Subnet))
                .ToArray();
            var links = ServerHelpers.GetSiteLinks(port)
                .Select(link => new AdminLinkDto(link.Label, link.Url, link.Local))
                .ToArray();

            return Results.Json(new AdminOverviewDto(
                Environment.MachineName,
                port,
                uploads.DirectoryPath,
                items,
                networks,
                links));
        });

        app.MapPost("/api/admin/upload", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            var header = context.Request.Headers["X-File-Name"].ToString();
            if (string.IsNullOrWhiteSpace(header))
            {
                return Results.Json(
                    new AdminUploadResponse(false, null, 0, false, "Не указано имя файла."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            string fileName;
            try
            {
                fileName = Uri.UnescapeDataString(header);
            }
            catch (UriFormatException)
            {
                fileName = header;
            }

            try
            {
                var saved = await uploads.SaveAsync(fileName, context.Request.Body, context.RequestAborted);
                var status = catalog.TryAdd(saved.FullPath, out _, out var addError);
                var shared = status is AddShareStatus.Added or AddShareStatus.Duplicate;
                return Results.Json(new AdminUploadResponse(
                    true,
                    saved.SavedName,
                    saved.Bytes,
                    shared,
                    shared ? null : addError));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                return Results.Json(
                    new AdminUploadResponse(false, null, 0, false, $"Не удалось сохранить файл: {ex.Message}"),
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/admin/remove", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            AdminRemoveRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<AdminRemoveRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new { ok = false, error = "Некорректный запрос." }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request is null)
            {
                return Results.Json(new { ok = false, error = "Некорректный запрос." }, statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Json(new { ok = catalog.Remove(request.ItemId) });
        });

        app.MapPost("/api/admin/shutdown", (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            var shutdown = getShutdown?.Invoke();
            if (shutdown is null)
            {
                return Results.Json(
                    new { ok = false, error = "Остановка из панели недоступна в этом режиме." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            context.Response.OnCompleted(() =>
            {
                try
                {
                    shutdown();
                }
                catch
                {
                    // Остановка не должна ломать завершение HTTP-ответа.
                }

                return Task.CompletedTask;
            });

            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/admin/scan", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            await ScanLock.WaitAsync(context.RequestAborted);
            try
            {
                var computers = await NetworkScanner.ScanAsync(context.RequestAborted);
                return Results.Json(new { computers });
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            finally
            {
                ScanLock.Release();
            }
        });

        app.MapPost("/api/admin/send", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            AdminSendRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<AdminSendRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.Json(new SmbSendOutcome(false, "Некорректный запрос.", null, null, 0, 0, [], null));
            }

            if (request is null)
            {
                return Results.Json(new SmbSendOutcome(false, "Некорректный запрос.", null, null, 0, 0, [], null));
            }

            var item = catalog.Find(request.ItemId);
            if (item is null)
            {
                return Results.Json(new SmbSendOutcome(false, "Такого файла или папки уже нет в списке доступных.", null, null, 0, 0, [], null));
            }

            if (string.IsNullOrWhiteSpace(request.Host) ||
                !IPAddress.TryParse(request.Host.Trim(), out var host) ||
                !IsSupportedTarget(host))
            {
                return Results.Json(new SmbSendOutcome(false, "Укажите IP-адрес компьютера в локальной сети.", null, null, 0, 0, [], null));
            }

            try
            {
                var outcome = await SmbSender.SendAsync(item, host, request.Destination, context.RequestAborted);
                return Results.Json(outcome);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });
    }

    private static bool IsSupportedTarget(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        var first = bytes[0];
        var second = bytes[1];
        return first == 10 ||
               (first == 172 && second is >= 16 and <= 31) ||
               (first == 192 && second == 168) ||
               (first == 100 && second is >= 64 and <= 127);
    }
}
