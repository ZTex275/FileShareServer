using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using FileShareServer;

namespace FileShareServer;

internal static class Program
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private static bool _consolePrepared;
    private static bool _consoleAvailable;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        if (!CliParser.TryParse(args, out var options, out var parseError))
        {
            return ReportCliError($"Ошибка: {parseError}{Environment.NewLine}{Environment.NewLine}{CliParser.Usage}");
        }

        if (options.ShowHelp)
        {
            if (EnsureConsoleOutput())
            {
                Console.WriteLine(CliParser.Usage);
            }
            else
            {
                MessageBox.Show(CliParser.Usage, "FileShareServer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return 0;
        }

        if (options.ConsoleMode)
        {
            EnsureConsoleOutput();
            TrySetConsoleEncoding();
            return RunConsoleAsync(options).GetAwaiter().GetResult();
        }

        if (options.WindowMode)
        {
            return RunGui(options);
        }

        return RunWebUi(options);
    }

    private static int RunGui(CliOptions options)
    {
        var catalog = BuildCatalog(options);
        if (catalog is null)
        {
            return 1;
        }

        try
        {
            ApplicationConfiguration.Initialize();
            using var form = new MainForm(options, catalog);
            Application.Run(form);
            return 0;
        }
        catch (Exception ex)
        {
            ReportCliError($"Не удалось запустить FileShareServer: {ex.Message}");
            return 1;
        }
    }

    private static int RunWebUi(CliOptions options)
    {
        using var singleInstance = SingleInstanceLock.TryAcquire();
        if (singleInstance is null)
        {
            if (!options.NoBrowser)
            {
                SingleInstanceLock.NotifyExistingInstance();
            }

            return 0;
        }

        var catalog = BuildCatalog(options);
        if (catalog is null)
        {
            return 1;
        }

        UploadStore uploads;
        try
        {
            uploads = new UploadStore(options.UploadDirectory ?? UploadStore.GetDefaultDirectory());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ReportCliError($"Не удалось выбрать папку для файлов из браузера: {ex.Message}");
            return 1;
        }

        AppStateStore.Default.SyncUploadedShares(catalog, uploads.DirectoryPath);

        ApplicationConfiguration.Initialize();

        var server = new ShareServer(catalog, options.Port, uploads);
        try
        {
            server.StartAsync().GetAwaiter().GetResult();
        }
        catch (ServerStartException ex)
        {
            ReportCliError(
                $"Не удалось запустить сервер на порту {ex.Port}: {ex.Reason}{Environment.NewLine}" +
                $"Скорее всего, порт уже занят. Укажите другой, например: --port {ex.SuggestedPort}");
            return 1;
        }
        catch (Exception ex)
        {
            ReportCliError($"Не удалось запустить сервер: {ex.Message}");
            return 1;
        }

        var url = $"http://localhost:{server.Port}/admin";
        if (!options.NoBrowser)
        {
            OpenUrlSilently(url);
        }

        // Если программу запустили из консоли (cmd, PowerShell, dotnet run), подключаемся
        // к ней, чтобы закрытие консоли останавливало фоновый сервер.
        AttachConsole(AttachParentProcess);

        try
        {
            using var context = new BackgroundContext(server, url);
            server.ShutdownRequested = context.RequestExit;
            Application.Run(context);
            return 0;
        }
        catch (Exception ex)
        {
            ReportCliError($"Не удалось запустить фоновый режим: {ex.Message}");
            return 1;
        }
        finally
        {
            try
            {
                server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }
    }

    private static ShareCatalog? BuildCatalog(CliOptions options)
    {
        var catalog = new ShareCatalog();
        var invalidPaths = new List<string>();

        foreach (var path in options.Paths)
        {
            var status = catalog.TryAdd(path, out _, out var error);
            if (status == AddShareStatus.Invalid)
            {
                invalidPaths.Add(error ?? path);
            }
        }

        if (invalidPaths.Count > 0)
        {
            var lines = new List<string> { "Не удалось открыть доступ:" };
            lines.AddRange(invalidPaths.Select(path => $"  • {path}"));
            ReportCliError(string.Join(Environment.NewLine, lines));
            return null;
        }

        return catalog;
    }

    private static void OpenUrlSilently(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Браузер не открылся — пользователь может открыть адрес из справки или вручную.
        }
    }

    private static async Task<int> RunConsoleAsync(CliOptions options)
    {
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

        var catalog = new ShareCatalog();
        var invalidPaths = new List<string>();

        foreach (var rawPath in requestedPaths)
        {
            var status = catalog.TryAdd(rawPath, out _, out var error);
            if (status == AddShareStatus.Invalid)
            {
                invalidPaths.Add(error ?? rawPath);
            }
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
        foreach (var share in catalog.Snapshot())
        {
            Console.WriteLine($"  {share.Id + 1}. {(share.IsDirectory ? "Папка" : "Файл ")}  {share.FullPath}");
        }

        var uploads = new UploadStore(options.UploadDirectory ?? UploadStore.GetDefaultDirectory());
        AppStateStore.Default.SyncUploadedShares(catalog, uploads.DirectoryPath);
        await using var server = new ShareServer(catalog, port, uploads);
        try
        {
            await server.StartAsync();
        }
        catch (ServerStartException ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Не удалось запустить сервер на порту {port}: {ex.Reason}");
            Console.Error.WriteLine($"Скорее всего, порт уже занят. Укажите другой, например: --port {ex.SuggestedPort}");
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
        Console.WriteLine($"Панель отправки на другие ПК: http://localhost:{port}/admin");
        Console.WriteLine($"Файлы из браузера сохраняются в: {uploads.DirectoryPath}");
        Console.WriteLine();
        Console.WriteLine("Если Windows запросит доступ к сети, разрешите его для частных сетей.");
        Console.WriteLine("Для остановки нажмите Ctrl+C.");

        await server.WaitForShutdownAsync();
        await server.StopAsync();

        Console.WriteLine();
        Console.WriteLine("Сервер остановлен.");
        return 0;
    }

    private static int ReportCliError(string message)
    {
        if (EnsureConsoleOutput())
        {
            Console.Error.WriteLine(message);
        }
        else
        {
            MessageBox.Show(message, "FileShareServer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        return 1;
    }

    private static bool EnsureConsoleOutput()
    {
        if (_consolePrepared)
        {
            return _consoleAvailable;
        }

        _consolePrepared = true;

        if (Console.IsOutputRedirected)
        {
            _consoleAvailable = true;
            return true;
        }

        try
        {
            if (!AttachConsole(AttachParentProcess))
            {
                _consoleAvailable = false;
                return false;
            }

            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var stdout = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };
            var stderr = new StreamWriter(Console.OpenStandardError(), encoding) { AutoFlush = true };
            Console.SetOut(stdout);
            Console.SetError(stderr);
            _consoleAvailable = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or System.Security.SecurityException)
        {
            _consoleAvailable = false;
            return false;
        }
    }

    private static void TrySetConsoleEncoding()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or System.Security.SecurityException)
        {
            // Не критично: просто останется кодировка консоли по умолчанию.
        }
    }
}
