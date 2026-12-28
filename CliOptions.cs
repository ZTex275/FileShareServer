using System.Globalization;
using System.Text.RegularExpressions;

namespace FileShareServer;

/// <summary>Один файл или папка, открытые для скачивания.</summary>
public sealed record ShareItem(int Id, string FullPath, string Name, bool IsDirectory);

public sealed record CliOptions(
    IReadOnlyList<string> Paths,
    int Port,
    bool ShowHelp,
    bool ConsoleMode,
    string? UploadDirectory = null,
    bool WindowMode = false,
    bool NoBrowser = false);

public static class CliParser
{
    public const int DefaultPort = 8080;

    public const string Usage = """
        FileShareServer — быстрая передача файлов и папок по локальной сети.

        Использование:
          FileShareServer.exe [путь ...] [--port <порт>] [--upload-dir <папка>] [--no-browser]
          FileShareServer.exe [путь ...] [--port <порт>] --window

        Параметры:
          путь            Файл или папка для передачи. Можно указать несколько.
                          Файлы и папки можно перетащить на FileShareServer.exe или в окно программы.
          -p, --port      Порт HTTP-сервера (по умолчанию 8080).
          --upload-dir    Папка, куда сохранять файлы, загруженные из браузера
                          (по умолчанию «Загрузки\FileShareServer»).
          --no-browser    Не открывать браузер автоматически (панель останется доступна
                          по адресу http://localhost:<порт>/admin).
          --window        Открыть старое окно программы вместо браузерной панели.
          --console       Запуск без окна, значка и браузера, с выводом в консоль (для скриптов).
          -h, --help      Показать эту справку.

        Примеры:
          FileShareServer.exe
          FileShareServer.exe "C:\Downloads\Photos"
          FileShareServer.exe report.pdf "C:\Video" --port 9000
          FileShareServer.exe --console "C:\Downloads\Photos" --port 9000
          FileShareServer.exe --upload-dir "D:\Приём" --port 9000

        Без параметров сервер запускается в фоне (значок в области уведомлений) и сразу открывает
        локальную веб-панель в браузере: там можно загрузить файлы для передачи, найти компьютер
        в сети и отправить файл по SMB, а также посмотреть ссылки для получателей.
        На втором компьютере откройте показанную ссылку в браузере — устанавливать ничего не нужно.
        """;

    public static bool TryParse(string[] args, out CliOptions options, out string error)
    {
        if (args.Any(IsHelpArgument))
        {
            options = new CliOptions([], DefaultPort, ShowHelp: true, ConsoleMode: false);
            error = string.Empty;
            return true;
        }

        var paths = new List<string>();
        var port = DefaultPort;
        var consoleMode = false;
        string? uploadDirectory = null;
        var windowMode = false;
        var noBrowser = false;
        var optionsEnded = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (optionsEnded)
            {
                paths.Add(arg);
                continue;
            }

            switch (arg)
            {
                case "--":
                    optionsEnded = true;
                    break;

                case "--console":
                    consoleMode = true;
                    break;

                case "--window":
                    windowMode = true;
                    break;

                case "--no-browser":
                    noBrowser = true;
                    break;

                case "-p":
                case "--port":
                    if (i + 1 >= args.Length)
                    {
                        options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode);
                        error = $"Не указан номер порта после {arg}.";
                        return false;
                    }

                    if (!TryParsePort(args[++i], out port, out error))
                    {
                        options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode);
                        return false;
                    }

                    break;

                case "--upload-dir":
                    if (i + 1 >= args.Length)
                    {
                        options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode, uploadDirectory);
                        error = $"Не указана папка после {arg}.";
                        return false;
                    }

                    if (!TryParseUploadDirectory(args[++i], out uploadDirectory, out error))
                    {
                        options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode, uploadDirectory);
                        return false;
                    }

                    break;

                default:
                    if (arg.StartsWith("--port=", StringComparison.Ordinal))
                    {
                        if (!TryParsePort(arg["--port=".Length..], out port, out error))
                        {
                            options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode);
                            return false;
                        }
                    }
                    else if (arg.StartsWith("-p=", StringComparison.Ordinal))
                    {
                        if (!TryParsePort(arg["-p=".Length..], out port, out error))
                        {
                            options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode);
                            return false;
                        }
                    }
                    else if (arg.StartsWith("--upload-dir=", StringComparison.Ordinal))
                    {
                        if (!TryParseUploadDirectory(arg["--upload-dir=".Length..], out uploadDirectory, out error))
                        {
                            options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode, uploadDirectory);
                            return false;
                        }
                    }
                    else if (arg.StartsWith('-') && arg.Length > 1)
                    {
                        options = new CliOptions([], port, ShowHelp: false, ConsoleMode: consoleMode, uploadDirectory);
                        error = $"Неизвестный параметр: {arg}.";
                        return false;
                    }
                    else
                    {
                        paths.Add(arg);
                    }

                    break;
            }
        }

        options = new CliOptions(paths, port, ShowHelp: false, ConsoleMode: consoleMode, uploadDirectory, windowMode, noBrowser);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Разбирает строку, введённую в консоль. Проводник Windows при перетаскивании
    /// заключает пути в кавычки; если кавычек нет, считаем всю строку одним путём.
    /// </summary>
    public static IReadOnlyList<string> ParseInteractivePaths(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return [];
        }

        var text = line.Trim();

        if (text.Contains('"'))
        {
            var quoted = Regex.Matches(text, "\"([^\"]+)\"")
                .Select(match => match.Groups[1].Value.Trim())
                .Where(path => path.Length > 0)
                .ToArray();

            if (quoted.Length > 0)
            {
                return quoted;
            }
        }

        return [text.Trim('"')];
    }

    private static bool IsHelpArgument(string arg) => arg is "-h" or "--help" or "-?" or "/?";

    private static bool TryParseUploadDirectory(string value, out string? directory, out string error)
    {
        directory = null;
        var candidate = value?.Trim().Trim('"') ?? string.Empty;
        if (candidate.Length == 0)
        {
            error = "Пустая папка для файлов из браузера.";
            return false;
        }

        try
        {
            directory = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Некорректная папка для файлов из браузера «{value}».";
            return false;
        }

        if (File.Exists(directory))
        {
            directory = null;
            error = $"Папка для файлов из браузера указывает на файл: {value}";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryParsePort(string value, out int port, out string error)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
            port is >= 1 and <= 65535)
        {
            error = string.Empty;
            return true;
        }

        port = DefaultPort;
        error = $"Некорректный порт «{value}». Укажите число от 1 до 65535.";
        return false;
    }
}
