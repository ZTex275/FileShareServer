using System.Net;
using System.Text;

namespace FileShareServer;

public sealed record SmbEntryInfo(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long? Size,
    DateTime? Modified);

public sealed record SmbListOutcome(
    bool Ok,
    string Message,
    string? FolderUnc,
    string? RelativePath,
    IReadOnlyList<SmbEntryInfo> Entries,
    bool NeedsCredentials = false,
    string? Detail = null);

public sealed record SmbTextOutcome(
    bool Ok,
    string Message,
    string? Content = null,
    string? Encoding = null,
    bool NeedsCredentials = false,
    string? Detail = null);

public sealed record SmbOperationOutcome(
    bool Ok,
    string Message,
    bool NeedsCredentials = false,
    string? Detail = null);

/// <summary>
/// Просмотр и управление файлами в сетевой папке SMB: список, переименование,
/// удаление и редактирование текстовых файлов. Подключение выполняется теми же
/// учётными данными, что и отправка.
/// </summary>
public static class SmbBrowser
{
    public const int MaxEditableBytes = 2 * 1024 * 1024;

    private static readonly EnumerationOptions EnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    static SmbBrowser()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
            // Кодировка Windows-1251 может быть недоступна — останется только UTF-8.
        }
    }

    public static SmbListOutcome List(
        IPAddress host,
        string? destination,
        string? username,
        string? password,
        string? relativePath,
        CancellationToken cancellationToken)
    {
        var connection = Connect(host, destination, username, password, cancellationToken);
        if (!connection.Ok || connection.Target is null)
        {
            return new SmbListOutcome(
                false,
                connection.Message,
                null,
                null,
                [],
                connection.NeedsCredentials,
                connection.Detail);
        }

        if (!TryResolvePath(connection.Target.Unc, relativePath, out var folder, out var normalized, out var pathError))
        {
            return new SmbListOutcome(false, pathError!, null, null, []);
        }

        if (!Directory.Exists(folder))
        {
            return new SmbListOutcome(
                false,
                $"Папка «{(normalized.Length == 0 ? folder : normalized)}» не найдена.",
                connection.Target.Unc,
                normalized,
                []);
        }

        try
        {
            var entries = new List<SmbEntryInfo>();
            foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", EnumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entryRelative = normalized.Length == 0 ? info.Name : normalized + "\\" + info.Name;
                if (info is DirectoryInfo directory)
                {
                    entries.Add(new SmbEntryInfo(directory.Name, entryRelative, true, null, directory.LastWriteTimeUtc));
                }
                else if (info is FileInfo file)
                {
                    long? size = null;
                    try
                    {
                        size = file.Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }

                    entries.Add(new SmbEntryInfo(file.Name, entryRelative, false, size, file.LastWriteTimeUtc));
                }
            }

            entries.Sort((left, right) =>
            {
                var byKind = right.IsDirectory.CompareTo(left.IsDirectory);
                return byKind != 0
                    ? byKind
                    : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            });

            return new SmbListOutcome(true, string.Empty, connection.Target.Unc, normalized, entries);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbListOutcome(
                false,
                $"Нет доступа к папке «{folder}». Укажите логин и пароль с правами чтения.",
                connection.Target.Unc,
                normalized,
                [],
                true,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return new SmbListOutcome(
                false,
                $"Не удалось прочитать папку «{folder}»: {ex.Message}",
                connection.Target.Unc,
                normalized,
                [],
                false,
                ex.Message);
        }
    }

    public static SmbOperationOutcome Delete(
        IPAddress host,
        string? destination,
        string? username,
        string? password,
        string? relativePath,
        CancellationToken cancellationToken)
    {
        var connection = Connect(host, destination, username, password, cancellationToken);
        if (!connection.Ok || connection.Target is null)
        {
            return new SmbOperationOutcome(false, connection.Message, connection.NeedsCredentials, connection.Detail);
        }

        if (!TryResolvePath(connection.Target.Unc, relativePath, out var fullPath, out var normalized, out var pathError))
        {
            return new SmbOperationOutcome(false, pathError!);
        }

        if (normalized.Length == 0)
        {
            return new SmbOperationOutcome(false, "Нельзя удалить саму папку назначения — удаляйте файлы и вложенные папки внутри неё.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
                return new SmbOperationOutcome(true, $"Папка «{normalized}» удалена.");
            }

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                return new SmbOperationOutcome(true, $"Файл «{normalized}» удалён.");
            }

            return new SmbOperationOutcome(false, $"«{normalized}» уже не существует.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbOperationOutcome(
                false,
                $"Нет прав на удаление «{normalized}». Нужны права записи на том ПК.",
                true,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return new SmbOperationOutcome(false, $"Не удалось удалить «{normalized}»: {ex.Message}", false, ex.Message);
        }
    }

    public static SmbOperationOutcome Rename(
        IPAddress host,
        string? destination,
        string? username,
        string? password,
        string? relativePath,
        string? newName,
        CancellationToken cancellationToken)
    {
        var connection = Connect(host, destination, username, password, cancellationToken);
        if (!connection.Ok || connection.Target is null)
        {
            return new SmbOperationOutcome(false, connection.Message, connection.NeedsCredentials, connection.Detail);
        }

        if (!TryResolvePath(connection.Target.Unc, relativePath, out var fullPath, out var normalized, out var pathError))
        {
            return new SmbOperationOutcome(false, pathError!);
        }

        if (normalized.Length == 0)
        {
            return new SmbOperationOutcome(false, "Нельзя переименовать саму папку назначения.");
        }

        var trimmedName = newName?.Trim() ?? string.Empty;
        if (!TryValidateEntryName(trimmedName, out var nameError))
        {
            return new SmbOperationOutcome(false, nameError!);
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
        {
            return new SmbOperationOutcome(false, "Не удалось определить папку файла.");
        }

        var targetPath = Path.Combine(parent, trimmedName);
        if (string.Equals(Path.GetFileName(fullPath), trimmedName, StringComparison.Ordinal))
        {
            return new SmbOperationOutcome(true, "Имя не изменилось.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var isDirectory = Directory.Exists(fullPath);
            var isFile = !isDirectory && File.Exists(fullPath);
            if (!isDirectory && !isFile)
            {
                return new SmbOperationOutcome(false, $"«{normalized}» уже не существует.");
            }

            if (!string.Equals(Path.GetFileName(fullPath), trimmedName, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(targetPath) || Directory.Exists(targetPath))
                {
                    return new SmbOperationOutcome(false, $"«{trimmedName}» уже существует в этой папке.");
                }
            }

            if (isDirectory)
            {
                Directory.Move(fullPath, targetPath);
            }
            else
            {
                File.Move(fullPath, targetPath);
            }

            return new SmbOperationOutcome(true, $"Переименовано в «{trimmedName}».");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbOperationOutcome(
                false,
                $"Нет прав на переименование «{normalized}». Нужны права записи на том ПК.",
                true,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return new SmbOperationOutcome(false, $"Не удалось переименовать «{normalized}»: {ex.Message}", false, ex.Message);
        }
    }

    public static SmbTextOutcome ReadText(
        IPAddress host,
        string? destination,
        string? username,
        string? password,
        string? relativePath,
        CancellationToken cancellationToken)
    {
        var connection = Connect(host, destination, username, password, cancellationToken);
        if (!connection.Ok || connection.Target is null)
        {
            return new SmbTextOutcome(false, connection.Message, null, null, connection.NeedsCredentials, connection.Detail);
        }

        if (!TryResolvePath(connection.Target.Unc, relativePath, out var fullPath, out var normalized, out var pathError))
        {
            return new SmbTextOutcome(false, pathError!);
        }

        if (normalized.Length == 0 || !File.Exists(fullPath))
        {
            return new SmbTextOutcome(false, $"Файл «{normalized}» не найден.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaxEditableBytes)
            {
                return new SmbTextOutcome(
                    false,
                    $"Файл больше {MaxEditableBytes / (1024 * 1024)} МБ — редактировать его в панели нельзя. Доступны переименование и удаление.");
            }

            var bytes = File.ReadAllBytes(fullPath);
            if (!TryDecodeText(bytes, out var text, out var encoding, out var decodeError))
            {
                return new SmbTextOutcome(false, decodeError!);
            }

            return new SmbTextOutcome(true, string.Empty, text, encoding);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbTextOutcome(
                false,
                $"Нет доступа к файлу «{normalized}». Укажите логин и пароль с правами чтения.",
                null,
                null,
                true,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return new SmbTextOutcome(false, $"Не удалось прочитать «{normalized}»: {ex.Message}", null, null, false, ex.Message);
        }
    }

    public static SmbOperationOutcome WriteText(
        IPAddress host,
        string? destination,
        string? username,
        string? password,
        string? relativePath,
        string? content,
        string? encodingName,
        CancellationToken cancellationToken)
    {
        var connection = Connect(host, destination, username, password, cancellationToken);
        if (!connection.Ok || connection.Target is null)
        {
            return new SmbOperationOutcome(false, connection.Message, connection.NeedsCredentials, connection.Detail);
        }

        if (!TryResolvePath(connection.Target.Unc, relativePath, out var fullPath, out var normalized, out var pathError))
        {
            return new SmbOperationOutcome(false, pathError!);
        }

        if (normalized.Length == 0 || !File.Exists(fullPath))
        {
            return new SmbOperationOutcome(false, $"Файл «{normalized}» не найден.");
        }

        var text = content ?? string.Empty;
        if (!TryEncodeText(text, encodingName, out var bytes, out var header, out var encodeError))
        {
            return new SmbOperationOutcome(false, encodeError!);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(fullPath);
        var tempPath = string.Empty;
        try
        {
            if (!string.IsNullOrEmpty(directory))
            {
                tempPath = Path.Combine(
                    directory,
                    "." + Path.GetFileName(fullPath) + ".fs-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            }

            if (string.IsNullOrEmpty(tempPath))
            {
                return new SmbOperationOutcome(false, "Не удалось определить папку файла.");
            }

            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.None))
            {
                if (header.Length > 0)
                {
                    stream.Write(header, 0, header.Length);
                }

                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = string.Empty;
            return new SmbOperationOutcome(true, $"Файл «{normalized}» сохранён.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbOperationOutcome(
                false,
                $"Нет прав на запись «{normalized}». Нужны права записи на том ПК.",
                true,
                ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return new SmbOperationOutcome(false, $"Не удалось сохранить «{normalized}»: {ex.Message}", false, ex.Message);
        }
        finally
        {
            if (tempPath.Length > 0)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static SmbConnectionOutcome Connect(
        IPAddress host,
        string? destination,
        string? username,
        string? password,
        CancellationToken cancellationToken) =>
        SmbSender.ResolveAndConnect(
            host,
            destination,
            username,
            password,
            createDirectoryIfMissing: false,
            onPhase: null,
            cancellationToken);

    private static bool TryResolvePath(
        string baseUnc,
        string? relativePath,
        out string fullPath,
        out string normalizedRelative,
        out string? error)
    {
        fullPath = string.Empty;
        normalizedRelative = string.Empty;
        error = null;

        var root = baseUnc.TrimEnd('\\');
        var segments = new List<string>();
        var raw = relativePath?.Replace('/', '\\').Trim('\\') ?? string.Empty;
        if (raw.Length > 0)
        {
            foreach (var segment in raw.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TryValidateEntryName(segment, out var segmentError))
                {
                    error = segmentError;
                    return false;
                }

                segments.Add(segment);
            }
        }

        normalizedRelative = string.Join('\\', segments);
        fullPath = segments.Count == 0 ? root : root + "\\" + normalizedRelative;
        var rootWithSlash = root + "\\";
        if (segments.Count > 0 && !fullPath.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase))
        {
            error = "Недопустимый путь внутри сетевой папки.";
            return false;
        }

        return true;
    }

    private static bool TryValidateEntryName(string name, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            error = "Недопустимое имя файла или папки.";
            return false;
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('\\') ||
            name.Contains('/') ||
            name.EndsWith(' ') ||
            name.EndsWith('.'))
        {
            error = "Имя не должно содержать путь или недопустимые символы.";
            return false;
        }

        return true;
    }

    private static bool TryDecodeText(byte[] bytes, out string text, out string encodingName, out string? error)
    {
        text = string.Empty;
        encodingName = "utf-8";
        error = null;

        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                encodingName = "utf-8-bom";
                text = new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
                return true;
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                encodingName = "utf-16le";
                text = new UnicodeEncoding(false, false, true).GetString(bytes, 2, bytes.Length - 2);
                return true;
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                encodingName = "utf-16be";
                text = new UnicodeEncoding(true, false, true).GetString(bytes, 2, bytes.Length - 2);
                return true;
            }

            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                error = "Файл выглядит двоичным — редактировать его в панели нельзя. Доступны переименование и удаление.";
                return false;
            }

            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
                encodingName = "utf-8";
                return true;
            }
            catch (DecoderFallbackException)
            {
            }

            try
            {
                var cp1251 = Encoding.GetEncoding(1251);
                var candidate = cp1251.GetString(bytes);
                if (LooksLikeText(candidate))
                {
                    text = candidate;
                    encodingName = "windows-1251";
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
            }

            error = "Файл не является текстом в поддерживаемой кодировке (UTF-8, UTF-16, Windows-1251). Доступны переименование и удаление.";
            return false;
        }
        catch (DecoderFallbackException)
        {
            error = "Не удалось декодировать текст файла.";
            return false;
        }
    }

    private static bool LooksLikeText(string text)
    {
        var controls = 0;
        foreach (var ch in text)
        {
            if (ch < 32 && ch is not ('\r' or '\n' or '\t' or '\f'))
            {
                controls++;
            }
        }

        return text.Length == 0 || controls * 50 <= text.Length;
    }

    private static bool TryEncodeText(
        string text,
        string? encodingName,
        out byte[] bytes,
        out byte[] header,
        out string? error)
    {
        bytes = [];
        header = [];
        error = null;

        Encoding encoding;
        switch ((encodingName ?? "utf-8").Trim().ToLowerInvariant())
        {
            case "utf-8-bom":
                encoding = new UTF8Encoding(true, true);
                break;
            case "utf-16le":
                encoding = new UnicodeEncoding(false, true, true);
                break;
            case "utf-16be":
                encoding = new UnicodeEncoding(true, true, true);
                break;
            case "windows-1251":
                try
                {
                    encoding = Encoding.GetEncoding(1251);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    error = "Кодировка Windows-1251 недоступна в этой системе.";
                    return false;
                }

                break;
            default:
                encoding = new UTF8Encoding(false, true);
                break;
        }

        try
        {
            header = encoding.GetPreamble();
            bytes = encoding.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            error = "Текст содержит символы, которые нельзя сохранить в исходной кодировке. Переключите кодировку или уберите такие символы.";
            return false;
        }

        if (bytes.Length + header.Length > MaxEditableBytes * 2)
        {
            error = "Текст слишком большой для сохранения через панель.";
            return false;
        }

        return true;
    }
}
