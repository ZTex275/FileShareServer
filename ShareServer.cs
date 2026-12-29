using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;

namespace FileShareServer;

public sealed class ServerStartException : Exception
{
    public ServerStartException(int port, string reason, Exception innerException)
        : base(reason, innerException)
    {
        Port = port;
        Reason = reason;
    }

    public int Port { get; }

    public string Reason { get; }

    public int SuggestedPort => Port < 65535 ? Port + 1 : 8080;
}

/// <summary>
/// HTTP-сервер FileShareServer: Kestrel, раздача файлов и ZIP-архивов, админ-API.
/// Может запускаться и останавливаться из графического окна и из консольного режима.
/// </summary>
public sealed class ShareServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ShareCatalog _catalog;
    private readonly UploadStore _uploads;
    private readonly FileExtensionContentTypeProvider _contentTypeProvider = new();
    private WebApplication? _app;

    public ShareServer(ShareCatalog catalog, int port, UploadStore? uploads = null)
    {
        _catalog = catalog;
        _uploads = uploads ?? new UploadStore(UploadStore.GetDefaultDirectory());
        Port = port;
    }

    public int Port { get; }

    public bool IsRunning => _app is not null;

    /// <summary>Вызывается при нажатии «Остановить сервер» в локальной веб-панели.</summary>
    public Action? ShutdownRequested { get; set; }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            return;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory,
        });

        // Собственные сообщения выводит интерфейс; стандартные логи ASP.NET оставляем только для предупреждений и ошибок.
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // Ошибку занятого порта обрабатываем сами и показываем понятное сообщение без стека вызовов.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // ZipArchive пишет служебные заголовки архива синхронно; разрешаем это для ответа.
            // Сами файлы копируются в ответ асинхронно.
            kestrel.AllowSynchronousIO = true;
            // Файлы из браузера могут быть больше стандартного лимита Kestrel (30 МБ).
            kestrel.Limits.MaxRequestBodySize = null;
            // Слушаем все интерфейсы (IPv4 и IPv6), чтобы сервер был доступен с других компьютеров сети.
            kestrel.ListenAnyIP(Port);
        });

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; " +
                "script-src 'self' 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

            await next(context);
        });

        app.MapGet("/", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Content(UiPage.Html, "text/html; charset=utf-8");
        });

        app.MapGet("/api/info", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            var items = _catalog.Snapshot()
                .Where(item => item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath))
                .Select(item => new ShareDto(
                    item.Id,
                    item.Name,
                    item.IsDirectory ? "folder" : "file",
                    item.IsDirectory ? null : ServerHelpers.GetFileSizeOrNull(item.FullPath)))
                .ToArray();

            return Results.Json(new ServerInfo(Environment.MachineName, items));
        });

        app.MapGet("/api/folder/{id:int}", (int id, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var item = _catalog.Find(id);
            if (item is null || !item.IsDirectory || !Directory.Exists(item.FullPath))
            {
                return ServerHelpers.ShareNotFound();
            }

            try
            {
                return Results.Json(FolderListing.Build(item, context.RequestAborted));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new { error = $"Не удалось прочитать папку: {ex.Message}" },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapGet("/download/{id:int}/file", (int id, HttpContext context) =>
        {
            var item = _catalog.Find(id);
            if (item is null || !item.IsDirectory || !Directory.Exists(item.FullPath))
            {
                return ServerHelpers.ShareNotFound();
            }

            var relativePath = context.Request.Query["path"].ToString();
            if (!FolderListing.TryResolveFile(item.FullPath, relativePath, out var filePath))
            {
                return ServerHelpers.ShareNotFound();
            }

            var fileName = Path.GetFileName(filePath);
            var contentType = _contentTypeProvider.TryGetContentType(fileName, out var mapped)
                ? mapped
                : "application/octet-stream";
            var lastModified = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath));
            context.Response.Headers.CacheControl = "no-store";

            return Results.File(
                filePath,
                contentType,
                fileDownloadName: fileName,
                enableRangeProcessing: true,
                lastModified: lastModified);
        });

        app.MapGet("/download/{id:int}", async (int id, HttpContext context) =>
        {
            var item = _catalog.Find(id);
            if (item is null)
            {
                return ServerHelpers.ShareNotFound();
            }

            if (item.IsDirectory)
            {
                if (!Directory.Exists(item.FullPath))
                {
                    return ServerHelpers.ShareNotFound();
                }

                return await ServerHelpers.SendDirectoryAsync(context, item);
            }

            if (!File.Exists(item.FullPath))
            {
                return ServerHelpers.ShareNotFound();
            }

            var contentType = _contentTypeProvider.TryGetContentType(item.Name, out var mapped)
                ? mapped
                : "application/octet-stream";
            var lastModified = new DateTimeOffset(File.GetLastWriteTimeUtc(item.FullPath));

            // Results.File отдаёт файл потоком, поддерживает Range (докачку) и корректный Content-Disposition.
            return Results.File(
                item.FullPath,
                contentType,
                fileDownloadName: item.Name,
                enableRangeProcessing: true,
                lastModified: lastModified);
        });

        app.MapPost("/api/upload", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            // Имя или относительный путь передаётся отдельным ASCII-заголовком
            // в percent-encoding, чтобы поддержать кириллицу и папки.
            var fileName = ServerHelpers.ReadUploadPath(context);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return Results.Json(
                    new UploadResponse(false, null, 0, "Не указано имя файла."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var sessionId = ServerHelpers.ReadUploadSession(context);

            try
            {
                if (sessionId is not null)
                {
                    // Файл загружаемой папки: временно сохраняем, после загрузки всех файлов папка упакуется в ZIP.
                    var staged = await _uploads.SaveStagedAsync(sessionId, fileName, context.Request.Body, context.RequestAborted);
                    return Results.Json(new UploadResponse(true, staged.RelativePath, staged.Bytes, null, Staged: true));
                }

                var saved = await _uploads.SaveAsync(fileName, context.Request.Body, context.RequestAborted);
                var sharePath = saved.InFolder ? saved.TopLevelPath : saved.FullPath;
                var status = _catalog.TryAdd(sharePath, out _, out _);
                if (status is AddShareStatus.Added or AddShareStatus.Duplicate)
                {
                    AppStateStore.Default.RecordUploadedShare(_uploads.DirectoryPath, sharePath);
                }

                return Results.Json(new UploadResponse(true, saved.RelativePath, saved.Bytes, null));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // Загрузку отменил клиент — недописанный файл уже удалён.
                return Results.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                return Results.Json(
                    new UploadResponse(false, null, 0, $"Не удалось сохранить файл: {ex.Message}"),
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/upload/finalize", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            FolderUploadRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<FolderUploadRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.SessionId))
            {
                return Results.Json(
                    new UploadResponse(false, null, 0, "Не указан идентификатор загрузки."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var saved = await _uploads.FinalizeStagedAsync(request.SessionId, context.RequestAborted);
                var status = _catalog.TryAdd(saved.FullPath, out _, out var addError);
                var shared = status is AddShareStatus.Added or AddShareStatus.Duplicate;
                if (shared)
                {
                    AppStateStore.Default.RecordUploadedShare(_uploads.DirectoryPath, saved.FullPath);
                }

                return Results.Json(new UploadResponse(
                    shared,
                    saved.RelativePath,
                    saved.Bytes,
                    shared ? null : addError));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                return Results.Json(
                    new UploadResponse(false, null, 0, $"Не удалось упаковать папку в архив: {ex.Message}"),
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/upload/cancel", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            FolderUploadRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<FolderUploadRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (!string.IsNullOrWhiteSpace(request?.SessionId))
            {
                _uploads.CancelStaged(request.SessionId);
            }

            return Results.Json(new { ok = true });
        });

        app.MapAdminEndpoints(_catalog, _uploads, Port, () => ShutdownRequested);

        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch (IOException ex)
        {
            await app.DisposeAsync();
            throw new ServerStartException(Port, ex.Message, ex);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        _app = app;
    }

    public async Task WaitForShutdownAsync(CancellationToken cancellationToken = default)
    {
        var app = _app;
        if (app is not null)
        {
            await app.WaitForShutdownAsync(cancellationToken);
        }
    }

    public async Task StopAsync()
    {
        var app = _app;
        _app = null;
        if (app is null)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Сервер уже остановлен или не успел завершиться — освобождаем ресурсы ниже.
        }

        try
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private sealed record ShareDto(int Id, string Name, string Kind, long? Size);

    private sealed record ServerInfo(string HostName, IReadOnlyList<ShareDto> Items);

    private sealed record UploadResponse(bool Ok, string? Name, long Size, string? Error, bool Staged = false);
}
