using System.Runtime.InteropServices;
using System.Text;

namespace FileShareServer;

public sealed record UploadedFile(
    string SavedName,
    string FullPath,
    long Bytes,
    string RelativePath,
    string TopLevelPath,
    bool InFolder);

/// <summary>
/// Приём файлов, загруженных из браузера. Файлы потоково пишутся в выбранную папку
/// под уникальными именами, существующие файлы не перезаписываются.
/// </summary>
public sealed class UploadStore
{
    private const int BufferSize = 81920;
    private const int MaxNameLength = 180;

    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    private readonly object _gate = new();
    private string _directory;

    public UploadStore(string directory)
    {
        _directory = NormalizeDirectory(directory);
    }

    public event Action<UploadedFile>? FileUploaded;

    public string DirectoryPath
    {
        get
        {
            lock (_gate)
            {
                return _directory;
            }
        }
    }

    public void SetDirectory(string path)
    {
        var normalized = NormalizeDirectory(path);
        lock (_gate)
        {
            _directory = normalized;
        }
    }

    /// <summary>Папка по умолчанию: «Загрузки\FileShareServer».</summary>
    public static string GetDefaultDirectory()
    {
        var downloads = GetDownloadsFolder();
        return Path.Combine(downloads, "FileShareServer");
    }

    /// <summary>Очищает имя файла от путей и недопустимых символов, сохраняя расширение.</summary>
    public static string SanitizeFileName(string? rawName)
    {
        var name = rawName ?? string.Empty;

        var lastSeparator = name.LastIndexOfAny(['\\', '/']);
        if (lastSeparator >= 0)
        {
            name = name[(lastSeparator + 1)..];
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 32 || Array.IndexOf(invalid, ch) >= 0)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }
        }

        name = builder.ToString().Trim().TrimEnd(['.', ' ']);
        if (name.Length == 0 || name is "." or "..")
        {
            name = "file";
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        if (IsReservedDeviceName(stem))
        {
            name = "_" + name;
        }

        if (name.Length > MaxNameLength)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 30)
            {
                extension = extension[..30];
            }

            var keep = Math.Max(1, MaxNameLength - extension.Length);
            name = string.Concat(name.AsSpan(0, keep).TrimEnd(['.', ' ']), extension);
        }

        return name;
    }

    /// <summary>
    /// Сохраняет файл в папку приёма. rawName может быть именем файла или относительным
    /// путём вида «Папка\Вложенная\файл.txt»: промежуточные папки создаются автоматически,
    /// а существующие файлы не перезаписываются (к имени добавляется номер).
    /// </summary>
    public async Task<UploadedFile> SaveAsync(string rawName, Stream content, CancellationToken cancellationToken = default)
    {
        var segments = SplitUploadPath(rawName);
        if (segments.Count == 0)
        {
            segments.Add("file");
        }

        var fileName = segments[^1];
        var root = DirectoryPath;

        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"не удалось создать папку «{root}» ({ex.Message})", ex);
        }

        var directory = root;
        if (segments.Count > 1)
        {
            // Последний сегмент — имя файла, в путь папки он не входит.
            var directoryParts = new string[segments.Count];
            directoryParts[0] = root;
            for (var i = 1; i < directoryParts.Length; i++)
            {
                directoryParts[i] = segments[i - 1];
            }

            directory = Path.GetFullPath(Path.Combine(directoryParts));
            if (!IsInsideDirectory(root, directory))
            {
                throw new InvalidOperationException("недопустимый путь загрузки");
            }

            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"не удалось создать папку «{directory}» ({ex.Message})", ex);
            }
        }

        var path = CreateUniqueFile(directory, fileName, out var output);
        long bytes = 0;

        try
        {
            await using (output)
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    bytes += read;
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // При обрыве связи или ошибке записи не оставляем недописанный файл.
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }

        var relativePath = Path.GetRelativePath(root, path).Replace('\\', '/');
        var inFolder = segments.Count > 1;
        var topLevelPath = inFolder
            ? Path.GetFullPath(Path.Combine(root, segments[0]))
            : path;
        var saved = new UploadedFile(Path.GetFileName(path), path, bytes, relativePath, topLevelPath, inFolder);
        try
        {
            FileUploaded?.Invoke(saved);
        }
        catch
        {
            // Ошибка подписчика (например, окна) не должна портить результат загрузки.
        }

        return saved;
    }

    private static List<string> SplitUploadPath(string? rawPath)
    {
        var segments = new List<string>();
        var normalized = (rawPath ?? string.Empty).Replace('\\', '/');
        foreach (var rawSegment in normalized.Split('/'))
        {
            var trimmed = rawSegment.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed is "." or "..")
            {
                throw new InvalidOperationException("недопустимый путь загрузки");
            }

            segments.Add(SanitizeFileName(trimmed));
        }

        if (segments.Count > 64)
        {
            throw new InvalidOperationException("слишком глубоко вложены папки");
        }

        return segments;
    }

    private static bool IsInsideDirectory(string root, string path)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string CreateUniqueFile(string directory, string fileName, out FileStream stream)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        for (var index = 0; index < 100000; index++)
        {
            var candidate = index == 0 ? fileName : $"{stem} ({index}){extension}";
            var path = Path.Combine(directory, candidate);

            try
            {
                stream = new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return path;
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                // Имя уже занято — пробуем следующий номер.
            }
        }

        throw new IOException("не удалось подобрать свободное имя файла");
    }

    private static bool IsReservedDeviceName(string stem)
    {
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }

    private static string NormalizeDirectory(string? rawPath)
    {
        var candidate = rawPath?.Trim().Trim('"') ?? string.Empty;
        if (candidate.Length == 0)
        {
            throw new ArgumentException("не указана папка для приёма файлов", nameof(rawPath));
        }

        var fullPath = Path.GetFullPath(candidate);
        if (File.Exists(fullPath))
        {
            throw new IOException($"путь «{fullPath}» указывает на файл, а не на папку");
        }

        return fullPath;
    }

    private static string GetDownloadsFolder()
    {
        try
        {
            var id = DownloadsFolderId;
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var pointer) == 0 && pointer != IntPtr.Zero)
            {
                try
                {
                    var path = Marshal.PtrToStringUni(pointer);
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    {
                        return path;
                    }
                }
                finally
                {
                    CoTaskMemFree(pointer);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var downloads = Path.Combine(profile, "Downloads");
            if (Directory.Exists(downloads))
            {
                return downloads;
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);
}
