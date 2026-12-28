using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

namespace FileShareServer;

public sealed record AdminNetworkDto(string Adapter, string Ip, string Subnet);

public sealed record AdminLinkDto(string Label, string Url, bool Local);

public sealed record AdminShareDto(int Id, string Name, string Kind, long? Size);

public sealed record AdminUploadedFileDto(
    string Name,
    string FullPath,
    long? Size,
    DateTime ModifiedUtc,
    bool Shared,
    int? ItemId,
    bool IsDirectory = false);

public sealed record AdminOverviewDto(
    string HostName,
    int Port,
    string UploadDirectory,
    bool UploadFolderExists,
    IReadOnlyList<AdminUploadedFileDto> UploadedFiles,
    IReadOnlyList<AdminShareDto> Items,
    IReadOnlyList<AdminNetworkDto> Networks,
    IReadOnlyList<AdminLinkDto> Links,
    SmbSettingsDto Smb);

public sealed record AdminSendRequest(
    int ItemId,
    string? Host,
    string? Destination,
    string? Username = null,
    string? Password = null,
    bool? RememberPassword = null,
    string? SendId = null);

public sealed record AdminSendCancelRequest(string? SendId);

public sealed record AdminSmbSettingsRequest(
    string? Destination,
    string? Username,
    string? Password,
    bool RememberPassword);

public sealed record AdminSmbRequest(
    string? Host,
    string? Destination,
    string? Username,
    string? Password,
    string? Path = null,
    string? NewName = null,
    string? Content = null,
    string? Encoding = null);

public sealed record AdminSmbDownloadRequest(
    string? Host,
    string? Destination,
    string? Username,
    string? Password,
    string? Path = null,
    string? DownloadId = null);

public sealed record AdminSmbDownloadCancelRequest(string? DownloadId);

public sealed record AdminRemoveRequest(int ItemId);

public sealed record AdminUploadDeleteRequest(string? Name);

public sealed record AdminUploadShareResponse(bool Ok, int? ItemId, string? Name, string? Error);

public sealed record AdminUploadResponse(bool Ok, string? Name, long Size, bool Shared, string? Error, bool Staged = false);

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
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> ActiveSends = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> ActiveDownloads = new();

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
                .Where(item => item.IsDirectory ? Directory.Exists(item.FullPath) : File.Exists(item.FullPath))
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

            var uploadedFiles = GetUploadedFiles(uploads.DirectoryPath, catalog);

            return Results.Json(new AdminOverviewDto(
                Environment.MachineName,
                port,
                uploads.DirectoryPath,
                Directory.Exists(uploads.DirectoryPath),
                uploadedFiles,
                items,
                networks,
                links,
                AppStateStore.Default.GetSmbSettings()));
        });

        app.MapPost("/api/admin/smb-settings", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            AdminSmbSettingsRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<AdminSmbSettingsRequest>(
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

            AppStateStore.Default.SaveSmbSettings(
                request.Destination, request.Username, request.Password, request.RememberPassword);

            return Results.Json(new { ok = true, smb = AppStateStore.Default.GetSmbSettings() });
        });

        app.MapPost("/api/admin/upload", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            var fileName = ServerHelpers.ReadUploadPath(context);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return Results.Json(
                    new AdminUploadResponse(false, null, 0, false, "Не указано имя файла."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var sessionId = ServerHelpers.ReadUploadSession(context);

            try
            {
                if (sessionId is not null)
                {
                    var staged = await uploads.SaveStagedAsync(sessionId, fileName, context.Request.Body, context.RequestAborted);
                    return Results.Json(new AdminUploadResponse(
                        true,
                        staged.RelativePath,
                        staged.Bytes,
                        false,
                        null,
                        Staged: true));
                }

                var saved = await uploads.SaveAsync(fileName, context.Request.Body, context.RequestAborted);
                var sharePath = saved.InFolder ? saved.TopLevelPath : saved.FullPath;
                var status = catalog.TryAdd(sharePath, out _, out var addError);
                var shared = status is AddShareStatus.Added or AddShareStatus.Duplicate;
                if (shared)
                {
                    AppStateStore.Default.RecordUploadedShare(uploads.DirectoryPath, sharePath);
                }

                return Results.Json(new AdminUploadResponse(
                    true,
                    saved.RelativePath,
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

        app.MapPost("/api/admin/upload-finalize", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            var request = await ReadJsonAsync<FolderUploadRequest>(context);
            if (request is null || string.IsNullOrWhiteSpace(request.SessionId))
            {
                return Results.Json(
                    new AdminUploadResponse(false, null, 0, false, "Не указан идентификатор загрузки."),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var saved = await uploads.FinalizeStagedAsync(request.SessionId, context.RequestAborted);
                var status = catalog.TryAdd(saved.FullPath, out _, out var addError);
                var shared = status is AddShareStatus.Added or AddShareStatus.Duplicate;
                if (shared)
                {
                    AppStateStore.Default.RecordUploadedShare(uploads.DirectoryPath, saved.FullPath);
                }

                return Results.Json(new AdminUploadResponse(
                    shared,
                    saved.RelativePath,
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
                    new AdminUploadResponse(false, null, 0, false, $"Не удалось упаковать папку в архив: {ex.Message}"),
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/admin/upload-cancel", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            var request = await ReadJsonAsync<FolderUploadRequest>(context);
            if (!string.IsNullOrWhiteSpace(request?.SessionId))
            {
                uploads.CancelStaged(request.SessionId);
            }

            return Results.Json(new { ok = true });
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

            var existing = catalog.Find(request.ItemId);
            var removed = catalog.Remove(request.ItemId);
            if (removed && existing is not null)
            {
                AppStateStore.Default.RemoveUploadedShare(existing.FullPath);
            }

            return Results.Json(new { ok = removed });
        });

        app.MapPost("/api/admin/upload-delete", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            AdminUploadDeleteRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<AdminUploadDeleteRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.Json(new { ok = false, error = "Некорректный запрос." }, statusCode: StatusCodes.Status400BadRequest);
            }

            var name = request.Name.Trim();
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('\\') ||
                name.Contains('/') ||
                name is "." or "..")
            {
                return Results.Json(new { ok = false, error = "Недопустимое имя файла." }, statusCode: StatusCodes.Status400BadRequest);
            }

            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(uploads.DirectoryPath));
            var fullPath = Path.GetFullPath(Path.Combine(directory, name));
            if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(new { ok = false, error = "Недопустимое имя файла." }, statusCode: StatusCodes.Status400BadRequest);
            }

            var isDirectory = Directory.Exists(fullPath);
            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
                else if (isDirectory)
                {
                    Directory.Delete(fullPath, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return Results.Json(new { ok = false, error = $"Не удалось удалить: {ex.Message}" });
            }

            RemoveSharesUnder(catalog, fullPath, isExactPath: !isDirectory);
            AppStateStore.Default.RemoveUploadedSharesUnder(fullPath);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/admin/upload-share", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            var request = await ReadJsonAsync<AdminUploadDeleteRequest>(context);
            if (request is null || string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.Json(new AdminUploadShareResponse(false, null, null, "Некорректный запрос."));
            }

            var name = request.Name.Trim();
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('\\') ||
                name.Contains('/') ||
                name is "." or "..")
            {
                return Results.Json(new AdminUploadShareResponse(false, null, null, "Недопустимое имя файла."));
            }

            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(uploads.DirectoryPath));
            var fullPath = Path.GetFullPath(Path.Combine(directory, name));
            if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(new AdminUploadShareResponse(false, null, null, "Недопустимое имя файла."));
            }

            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                return Results.Json(new AdminUploadShareResponse(false, null, null, "Файл или папка больше не существует в папке приёма."));
            }

            var status = catalog.TryAdd(fullPath, out var item, out var error);
            if (status == AddShareStatus.Invalid || item is null)
            {
                return Results.Json(new AdminUploadShareResponse(false, null, null, error ?? "Не удалось добавить файл в раздачу."));
            }

            AppStateStore.Default.RecordUploadedShare(uploads.DirectoryPath, item.FullPath);
            return Results.Json(new AdminUploadShareResponse(true, item.Id, item.Name, null));
        });

        app.MapPost("/api/admin/upload-folder-delete", (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(uploads.DirectoryPath));
            if (string.Equals(Path.GetPathRoot(directory), directory, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(new { ok = false, error = "Нельзя удалить корень диска." });
            }

            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return Results.Json(new { ok = false, error = $"Не удалось удалить папку с файлами: {ex.Message}" });
            }

            RemoveSharesUnder(catalog, directory, isExactPath: false);
            AppStateStore.Default.ClearUploadedShares(directory);
            return Results.Json(new { ok = true });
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
                request = null;
            }

            if (request is null)
            {
                return await WriteSendErrorAsync(context, "Некорректный запрос.");
            }

            var item = catalog.Find(request.ItemId);
            if (item is null)
            {
                return await WriteSendErrorAsync(context, "Такого файла или папки уже нет в списке доступных.");
            }

            if (!TryResolveHost(request.Host, out var host))
            {
                return await WriteSendErrorAsync(context, "Укажите IP-адрес компьютера в локальной сети.");
            }

            var state = AppStateStore.Default;
            // Сначала берём ранее сохранённый пароль, если поле в панели оставили пустым,
            // и только потом сохраняем настройки (в том числе снятие флажка «Запомнить»).
            var effectivePassword = string.IsNullOrEmpty(request.Password)
                ? state.GetSavedSmbPassword(request.Username)
                : request.Password;
            state.SaveSmbSettings(request.Destination, request.Username, request.Password, request.RememberPassword ?? true);

            var sendId = string.IsNullOrWhiteSpace(request.SendId)
                ? Guid.NewGuid().ToString("N")
                : request.SendId.Trim();
            var sendCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            ActiveSends[sendId] = sendCts;
            Task<SmbSendOutcome>? sendTask = null;

            try
            {
                context.Response.ContentType = "application/x-ndjson; charset=utf-8";
                var cancellationToken = sendCts.Token;
                var channel = Channel.CreateUnbounded<SmbProgress>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false,
                });

                sendTask = Task.Run(async () =>
                {
                    try
                    {
                        try
                        {
                            return await SmbSender.SendAsync(
                                item,
                                host,
                                request.Destination,
                                request.Username,
                                effectivePassword,
                                progress => channel.Writer.TryWrite(progress),
                                cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return new SmbSendOutcome(
                                false,
                                "Отправка отменена.",
                                null,
                                null,
                                0,
                                0,
                                [],
                                null,
                                Cancelled: true);
                        }
                    }
                    finally
                    {
                        channel.Writer.TryComplete();
                    }
                }, CancellationToken.None);

                try
                {
                    await foreach (var progress in channel.Reader.ReadAllAsync(context.RequestAborted))
                    {
                        await WriteNdjsonAsync(context, new { type = "progress", progress }, context.RequestAborted);
                    }

                    SmbSendOutcome outcome;
                    try
                    {
                        outcome = await sendTask;
                    }
                    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                    {
                        return Results.Empty;
                    }
                    catch (Exception ex)
                    {
                        outcome = new SmbSendOutcome(
                            false,
                            $"Не удалось выполнить отправку: {ex.Message}",
                            null,
                            null,
                            0,
                            0,
                            [],
                            ex.Message);
                    }

                    await WriteNdjsonAsync(context, new { type = "result", outcome }, context.RequestAborted);
                    return Results.Empty;
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    return Results.Empty;
                }
                catch (IOException)
                {
                    // Браузер закрыл соединение — копирование уже отменено через RequestAborted.
                    return Results.Empty;
                }
            }
            finally
            {
                if (ActiveSends.TryGetValue(sendId, out var currentCts) && ReferenceEquals(currentCts, sendCts))
                {
                    ActiveSends.TryRemove(sendId, out _);
                }

                if (sendTask is null)
                {
                    sendCts.Dispose();
                }
                else
                {
                    // Освобождаем CTS после завершения копирования, а не раньше:
                    // запрос отмены может прийти в последний момент.
                    _ = sendTask.ContinueWith(
                        _ => sendCts.Dispose(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        });

        app.MapPost("/api/admin/send/cancel", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";

            AdminSendCancelRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<AdminSendCancelRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.SendId))
            {
                return Results.Json(new { ok = false, error = "Некорректный запрос." }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (ActiveSends.TryGetValue(request.SendId.Trim(), out var cts))
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                return Results.Json(new { ok = true });
            }

            return Results.Json(new { ok = false, error = "Передача уже завершена." });
        });

        app.MapPost("/api/admin/smb/list", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbRequest>(context);
            if (request is null || !TryResolveHost(request.Host, out var host))
            {
                return Results.Json(new SmbListOutcome(
                    false,
                    "Укажите IP-адрес компьютера в локальной сети.",
                    null,
                    null,
                    []));
            }

            try
            {
                var password = ResolveSmbPassword(request);
                var outcome = await Task.Run(
                    () => SmbBrowser.List(host, request.Destination, request.Username, password, request.Path, context.RequestAborted),
                    context.RequestAborted);
                return Results.Json(outcome);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });

        app.MapPost("/api/admin/smb/rename", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbRequest>(context);
            if (request is null || !TryResolveHost(request.Host, out var host))
            {
                return Results.Json(new SmbOperationOutcome(false, "Укажите IP-адрес компьютера в локальной сети."));
            }

            try
            {
                var password = ResolveSmbPassword(request);
                var outcome = await Task.Run(
                    () => SmbBrowser.Rename(
                        host, request.Destination, request.Username, password, request.Path, request.NewName, context.RequestAborted),
                    context.RequestAborted);
                return Results.Json(outcome);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });

        app.MapPost("/api/admin/smb/delete", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbRequest>(context);
            if (request is null || !TryResolveHost(request.Host, out var host))
            {
                return Results.Json(new SmbOperationOutcome(false, "Укажите IP-адрес компьютера в локальной сети."));
            }

            try
            {
                var password = ResolveSmbPassword(request);
                var outcome = await Task.Run(
                    () => SmbBrowser.Delete(host, request.Destination, request.Username, password, request.Path, context.RequestAborted),
                    context.RequestAborted);
                return Results.Json(outcome);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });

        app.MapPost("/api/admin/smb/read", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbRequest>(context);
            if (request is null || !TryResolveHost(request.Host, out var host))
            {
                return Results.Json(new SmbTextOutcome(false, "Укажите IP-адрес компьютера в локальной сети."));
            }

            try
            {
                var password = ResolveSmbPassword(request);
                var outcome = await Task.Run(
                    () => SmbBrowser.ReadText(host, request.Destination, request.Username, password, request.Path, context.RequestAborted),
                    context.RequestAborted);
                return Results.Json(outcome);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });

        app.MapPost("/api/admin/smb/write", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbRequest>(context);
            if (request is null || !TryResolveHost(request.Host, out var host))
            {
                return Results.Json(new SmbOperationOutcome(false, "Укажите IP-адрес компьютера в локальной сети."));
            }

            try
            {
                var password = ResolveSmbPassword(request);
                var outcome = await Task.Run(
                    () => SmbBrowser.WriteText(
                        host,
                        request.Destination,
                        request.Username,
                        password,
                        request.Path,
                        request.Content,
                        request.Encoding,
                        context.RequestAborted),
                    context.RequestAborted);
                return Results.Json(outcome);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });

        app.MapPost("/api/admin/smb/download", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbDownloadRequest>(context);
            if (request is null || !TryResolveHost(request.Host, out var host))
            {
                return await WriteSmbDownloadErrorAsync(context, "Укажите IP-адрес компьютера в локальной сети.");
            }

            var downloadId = string.IsNullOrWhiteSpace(request.DownloadId)
                ? Guid.NewGuid().ToString("N")
                : request.DownloadId.Trim();
            var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            ActiveDownloads[downloadId] = downloadCts;
            Task<SmbDownloadOutcome>? downloadTask = null;

            try
            {
                context.Response.ContentType = "application/x-ndjson; charset=utf-8";
                var cancellationToken = downloadCts.Token;
                var channel = Channel.CreateUnbounded<SmbDownloadProgress>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false,
                });

                var password = ResolveSmbPassword(request);
                downloadTask = Task.Run(() =>
                {
                    try
                    {
                        try
                        {
                            return SmbBrowser.DownloadFile(
                                host,
                                request.Destination,
                                request.Username,
                                password,
                                request.Path,
                                uploads.DirectoryPath,
                                progress => channel.Writer.TryWrite(progress),
                                cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return new SmbDownloadOutcome(false, "Скачивание отменено.", Cancelled: true);
                        }
                    }
                    finally
                    {
                        channel.Writer.TryComplete();
                    }
                }, CancellationToken.None);

                try
                {
                    await foreach (var progress in channel.Reader.ReadAllAsync(context.RequestAborted))
                    {
                        await WriteNdjsonAsync(context, new { type = "progress", progress }, context.RequestAborted);
                    }

                    SmbDownloadOutcome outcome;
                    try
                    {
                        outcome = await downloadTask;
                    }
                    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                    {
                        return Results.Empty;
                    }
                    catch (Exception ex)
                    {
                        outcome = new SmbDownloadOutcome(
                            false,
                            $"Не удалось скачать файл: {ex.Message}",
                            Detail: ex.Message);
                    }

                    if (outcome.Ok && !string.IsNullOrEmpty(outcome.SavedPath))
                    {
                        var status = catalog.TryAdd(outcome.SavedPath, out var item, out var addError);
                        if (status is AddShareStatus.Added or AddShareStatus.Duplicate && item is not null)
                        {
                            AppStateStore.Default.RecordUploadedShare(uploads.DirectoryPath, outcome.SavedPath);
                            outcome = outcome with { ItemId = item.Id };
                        }
                        else if (status == AddShareStatus.Invalid)
                        {
                            outcome = outcome with { Detail = addError };
                        }
                    }

                    await WriteNdjsonAsync(context, new { type = "result", outcome }, context.RequestAborted);
                    return Results.Empty;
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    return Results.Empty;
                }
                catch (IOException)
                {
                    return Results.Empty;
                }
            }
            finally
            {
                if (ActiveDownloads.TryGetValue(downloadId, out var currentCts) && ReferenceEquals(currentCts, downloadCts))
                {
                    ActiveDownloads.TryRemove(downloadId, out _);
                }

                if (downloadTask is null)
                {
                    downloadCts.Dispose();
                }
                else
                {
                    _ = downloadTask.ContinueWith(
                        _ => downloadCts.Dispose(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        });

        app.MapPost("/api/admin/smb/download/cancel", async (HttpContext context) =>
        {
            if (!IsAdminRequest(context))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var request = await ReadJsonAsync<AdminSmbDownloadCancelRequest>(context);
            if (request is null || string.IsNullOrWhiteSpace(request.DownloadId))
            {
                return Results.Json(new { ok = false, error = "Некорректный запрос." }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (ActiveDownloads.TryGetValue(request.DownloadId.Trim(), out var cts))
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                return Results.Json(new { ok = true });
            }

            return Results.Json(new { ok = false, error = "Скачивание уже завершено." });
        });
    }

    private static List<AdminUploadedFileDto> GetUploadedFiles(string directory, ShareCatalog catalog)
    {
        var files = new List<AdminUploadedFileDto>();
        if (!Directory.Exists(directory))
        {
            return files;
        }

        var sharesByPath = new Dictionary<string, ShareItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in catalog.Snapshot())
        {
            sharesByPath[item.FullPath] = item;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var fullPath = Path.GetFullPath(path);
                if (UploadStore.IsInternalName(Path.GetFileName(fullPath)))
                {
                    continue;
                }

                var info = new FileInfo(fullPath);
                long size;
                DateTime modifiedUtc;
                try
                {
                    size = info.Length;
                    modifiedUtc = info.LastWriteTimeUtc;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    size = 0;
                    modifiedUtc = DateTime.MinValue;
                }

                sharesByPath.TryGetValue(fullPath, out var share);
                files.Add(new AdminUploadedFileDto(
                    Path.GetFileName(fullPath),
                    fullPath,
                    size,
                    modifiedUtc,
                    share is not null,
                    share?.Id,
                    false));
            }

            foreach (var path in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var fullPath = Path.GetFullPath(path);
                if (UploadStore.IsInternalName(Path.GetFileName(fullPath)))
                {
                    continue;
                }

                var info = new DirectoryInfo(fullPath);
                DateTime modifiedUtc;
                try
                {
                    modifiedUtc = info.LastWriteTimeUtc;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    modifiedUtc = DateTime.MinValue;
                }

                sharesByPath.TryGetValue(fullPath, out var share);
                files.Add(new AdminUploadedFileDto(
                    Path.GetFileName(fullPath),
                    fullPath,
                    null,
                    modifiedUtc,
                    share is not null,
                    share?.Id,
                    true));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Если папку не удалось прочитать, список загруженных файлов будет пустым.
        }

        files.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return files;
    }

    private static void RemoveSharesUnder(ShareCatalog catalog, string path, bool isExactPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var prefix = normalized + Path.DirectorySeparatorChar;
        foreach (var item in catalog.Snapshot())
        {
            var itemPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.FullPath));
            var matches = isExactPath
                ? string.Equals(itemPath, normalized, StringComparison.OrdinalIgnoreCase)
                : string.Equals(itemPath, normalized, StringComparison.OrdinalIgnoreCase) ||
                  itemPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (matches)
            {
                catalog.Remove(item.Id);
            }
        }
    }

    private static string? ResolveSmbPassword(AdminSmbRequest request) =>
        string.IsNullOrEmpty(request.Password)
            ? AppStateStore.Default.GetSavedSmbPassword(request.Username)
            : request.Password;

    private static string? ResolveSmbPassword(AdminSmbDownloadRequest request) =>
        string.IsNullOrEmpty(request.Password)
            ? AppStateStore.Default.GetSavedSmbPassword(request.Username)
            : request.Password;

    private static async Task<T?> ReadJsonAsync<T>(HttpContext context)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, JsonOptions, context.RequestAborted);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static bool TryResolveHost(string? rawHost, out IPAddress host)
    {
        host = IPAddress.None;
        return !string.IsNullOrWhiteSpace(rawHost) &&
               IPAddress.TryParse(rawHost.Trim(), out var parsed) &&
               IsSupportedTarget(parsed) &&
               (host = parsed) is not null;
    }

    private static async Task<IResult> WriteSendErrorAsync(HttpContext context, string message)
    {
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        try
        {
            await WriteNdjsonAsync(
                context,
                new
                {
                    type = "result",
                    outcome = new SmbSendOutcome(false, message, null, null, 0, 0, [], null),
                },
                context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }

        return Results.Empty;
    }

    private static async Task<IResult> WriteSmbDownloadErrorAsync(HttpContext context, string message)
    {
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        try
        {
            await WriteNdjsonAsync(
                context,
                new
                {
                    type = "result",
                    outcome = new SmbDownloadOutcome(false, message),
                },
                context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }

        return Results.Empty;
    }

    private static async Task WriteNdjsonAsync<T>(HttpContext context, T payload, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await context.Response.WriteAsync(json + "\n", cancellationToken);
        await context.Response.Body.FlushAsync(cancellationToken);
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
