using System.Runtime.InteropServices;
using System.Text;

namespace FileShareServer;

public sealed record UploadedFile(string SavedName, string FullPath, long Bytes);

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

    public async Task<UploadedFile> SaveAsync(string rawFileName, Stream content, CancellationToken cancellationToken = default)
    {
        var fileName = SanitizeFileName(rawFileName);
        var directory = DirectoryPath;

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"не удалось создать папку «{directory}» ({ex.Message})", ex);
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

        var saved = new UploadedFile(Path.GetFileName(path), path, bytes);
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
            catch (IOException) when (File.Exists(path))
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
