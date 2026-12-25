using System.Globalization;
using System.Text.RegularExpressions;

namespace FileShareServer;

/// <summary>Один файл или папка, открытые для скачивания.</summary>
public sealed record ShareItem(int Id, string FullPath, string Name, bool IsDirectory);

public sealed record CliOptions(IReadOnlyList<string> Paths, int Port, bool ShowHelp);

public static class CliParser
{
    public const int DefaultPort = 8080;

    public const string Usage = """
        FileShareServer — быстрая передача файлов и папок по локальной сети.

        Использование:
          FileShareServer.exe [путь ...] [--port <порт>]

        Параметры:
          путь            Файл или папка для передачи. Можно указать несколько.
                          Файлы и папки можно просто перетащить на FileShareServer.exe.
          -p, --port      Порт HTTP-сервера (по умолчанию 8080).
          -h, --help      Показать эту справку.

        Примеры:
          FileShareServer.exe "C:\Downloads\Photos"
          FileShareServer.exe report.pdf "C:\Video" --port 9000

        Если запустить без пути, программа предложит перетащить файл или папку в окно.
        На втором компьютере откройте показанный адрес в браузере — устанавливать ничего не нужно.
        """;

    public static bool TryParse(string[] args, out CliOptions options, out string error)
    {
        if (args.Any(IsHelpArgument))
        {
            options = new CliOptions([], DefaultPort, ShowHelp: true);
            error = string.Empty;
            return true;
        }

        var paths = new List<string>();
        var port = DefaultPort;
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

                case "-p":
                case "--port":
                    if (i + 1 >= args.Length)
                    {
                        options = new CliOptions([], port, ShowHelp: false);
                        error = $"Не указан номер порта после {arg}.";
                        return false;
                    }

                    if (!TryParsePort(args[++i], out port, out error))
                    {
                        options = new CliOptions([], port, ShowHelp: false);
                        return false;
                    }

                    break;

                default:
                    if (arg.StartsWith("--port=", StringComparison.Ordinal))
                    {
                        if (!TryParsePort(arg["--port=".Length..], out port, out error))
                        {
                            options = new CliOptions([], port, ShowHelp: false);
                            return false;
                        }
                    }
                    else if (arg.StartsWith("-p=", StringComparison.Ordinal))
                    {
                        if (!TryParsePort(arg["-p=".Length..], out port, out error))
                        {
                            options = new CliOptions([], port, ShowHelp: false);
                            return false;
                        }
                    }
                    else if (arg.StartsWith('-') && arg.Length > 1)
                    {
                        options = new CliOptions([], port, ShowHelp: false);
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

        options = new CliOptions(paths, port, ShowHelp: false);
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
