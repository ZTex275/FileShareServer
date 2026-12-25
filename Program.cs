using System.Text;
using System.Text.Json;
using FileShareServer;
using Microsoft.AspNetCore.StaticFiles;

try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or System.Security.SecurityException)
{
    // Не критично: просто останется кодировка консоли по умолчанию.
}

if (!CliParser.TryParse(args, out var options, out var parseError))
{
    Console.Error.WriteLine($"Ошибка: {parseError}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(CliParser.Usage);
    return 1;
}

if (options.ShowHelp)
{
    Console.WriteLine(CliParser.Usage);
    return 0;
}

var requestedPaths = options.Paths.ToList();

if (requestedPaths.Count == 0)
{
    Console.WriteLine("FileShareServer — быстрая передача файлов и папок по локальной сети.");
    Console.WriteLine("Перетащите в это окно файл или папку и нажмите Enter.");
    Console.WriteLine("Можно вставить путь вручную. Просто Enter — открыть доступ к текущей папке.");
    Console.Write("Путь: ");

    var line = Console.ReadLine();
    requestedPaths.AddRange(CliParser.ParseInteractivePaths(line));

    if (requestedPaths.Count == 0)
    {
        requestedPaths.Add(Directory.GetCurrentDirectory());
    }
}

var shares = new List<ShareItem>();
var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var invalidPaths = new List<string>();

foreach (var rawPath in requestedPaths)
{
    var candidate = rawPath.Trim().Trim('"');
    if (candidate.Length == 0)
    {
        invalidPaths.Add($"{rawPath} — пустой путь");
        continue;
    }

    string fullPath;
    try
    {
        fullPath = Path.GetFullPath(candidate);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
        invalidPaths.Add($"{candidate} — некорректный путь");
        continue;
    }

    var isDirectory = Directory.Exists(fullPath);
    if (!isDirectory && !File.Exists(fullPath))
    {
        invalidPaths.Add($"{fullPath} — путь не найден");
        continue;
    }

    if (!seenPaths.Add(fullPath))
    {
        continue;
    }

    var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
    var name = Path.GetFileName(trimmed);
    if (string.IsNullOrEmpty(name))
    {
        name = Path.GetPathRoot(fullPath) ?? fullPath;
    }

    shares.Add(new ShareItem(shares.Count, fullPath, name, isDirectory));
}

if (invalidPaths.Count > 0)
{
    Console.Error.WriteLine("Не удалось открыть доступ:");
    foreach (var invalidPath in invalidPaths)
    {
        Console.Error.WriteLine($"  • {invalidPath}");
    }

    return 1;
}

var port = options.Port;

Console.WriteLine();
Console.WriteLine("Открыт доступ:");
foreach (var share in shares)
{
    Console.WriteLine($"  {share.Id + 1}. {(share.IsDirectory ? "Папка" : "Файл ")}  {share.FullPath}");
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = Array.Empty<string>(),
    ContentRootPath = AppContext.BaseDirectory,
});

// Собственные сообщения выводим через Console, а стандартные логи ASP.NET оставляем только для предупреждений и ошибок.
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
    // Слушаем все интерфейсы (IPv4 и IPv6), чтобы сервер был доступен с других компьютеров сети.
    kestrel.ListenAnyIP(port);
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

    var items = shares
        .Select(item => new ShareDto(
            item.Id,
            item.Name,
            item.IsDirectory ? "folder" : "file",
            item.IsDirectory ? null : ServerHelpers.GetFileSizeOrNull(item.FullPath)))
        .ToArray();

    return Results.Json(new ServerInfo(Environment.MachineName, items));
});

var contentTypeProvider = new FileExtensionContentTypeProvider();

app.MapGet("/download/{id:int}", async (int id, HttpContext context) =>
{
    if ((uint)id >= (uint)shares.Count)
    {
        return ServerHelpers.ShareNotFound();
    }

    var item = shares[id];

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

    var contentType = contentTypeProvider.TryGetContentType(item.Name, out var mapped)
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

try
{
    await app.StartAsync();
}
catch (IOException ex)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine($"Не удалось запустить сервер на порту {port}: {ex.Message}");
    Console.Error.WriteLine($"Скорее всего, порт уже занят. Укажите другой, например: --port {(port < 65535 ? port + 1 : 8080)}");
    return 1;
}

Console.WriteLine();
Console.WriteLine("Сервер запущен. Откройте на другом компьютере в браузере:");

var lanEndpoints = ServerHelpers.GetLanEndpoints(port);
if (lanEndpoints.Count > 0)
{
    var urlWidth = lanEndpoints.Max(endpoint => endpoint.Url.Length) + 2;
    foreach (var endpoint in lanEndpoints)
    {
        Console.WriteLine($"  {endpoint.Url.PadRight(urlWidth)}{endpoint.Adapter}");
    }
}
else
{
    Console.WriteLine("  Сетевые адреса не найдены. Проверьте подключение к локальной сети.");
}

Console.WriteLine();
Console.WriteLine($"На этом компьютере: http://localhost:{port}/");
Console.WriteLine();
Console.WriteLine("Если Windows запросит доступ к сети, разрешите его для частных сетей.");
Console.WriteLine("Для остановки нажмите Ctrl+C.");

await app.WaitForShutdownAsync();
await app.DisposeAsync();

Console.WriteLine();
Console.WriteLine("Сервер остановлен.");
return 0;

internal sealed record ShareDto(int Id, string Name, string Kind, long? Size);

internal sealed record ServerInfo(string HostName, IReadOnlyList<ShareDto> Items);
