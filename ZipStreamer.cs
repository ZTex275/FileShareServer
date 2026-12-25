using System.IO.Compression;

namespace FileShareServer;

/// <summary>
/// Упаковывает папку в ZIP прямо в поток ответа: без временных файлов и без ожидания,
/// пока весь архив будет готов. Браузер начинает скачивание сразу.
/// </summary>
public static class ZipStreamer
{
    private const int CopyBufferSize = 128 * 1024;

    // Сжатые форматы (фото, видео, архивы) повторно не сжимаем: так архив собирается быстрее.
    private static readonly HashSet<string> AlreadyCompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".heif", ".avif", ".jxl",
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".mpg", ".mpeg", ".3gp",
        ".mp3", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wma",
        ".zip", ".rar", ".7z", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".iso", ".cab",
        ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub",
        ".apk", ".exe", ".dll", ".msi", ".woff", ".woff2",
    };

    private static readonly EnumerationOptions EnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        // Символические ссылки и junction-точки пропускаем, чтобы не зациклиться.
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>Имя корневой папки внутри архива и имя самого ZIP-файла (без расширения).</summary>
    public static string GetArchiveName(ShareItem item)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(item.FullPath);
        var name = Path.GetFileName(trimmed);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        // Корень диска (C:\, D:\) или UNC-корень.
        var root = Path.GetPathRoot(item.FullPath) ?? "files";
        var label = new string(root.Where(char.IsLetterOrDigit).ToArray());
        return label.Length > 0 ? "disk-" + label : "files";
    }

    public static async Task WriteDirectoryAsync(
        string rootPath,
        string rootEntryName,
        Stream output,
        CancellationToken cancellationToken)
    {
        await using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        var rootInfo = new DirectoryInfo(rootPath);
        var rootEntry = archive.CreateEntry(rootEntryName + "/");
        SetLastWriteTime(rootEntry, rootInfo.LastWriteTime);

        // Обход в глубину без рекурсии: глубокие деревья папок не переполнят стек.
        var pending = new Stack<(DirectoryInfo Directory, string EntryPrefix)>();
        pending.Push((rootInfo, rootEntryName));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (directory, prefix) = pending.Pop();
            List<FileSystemInfo> children;
            try
            {
                children = directory.EnumerateFileSystemInfos("*", EnumerationOptions).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Предупреждение: не удалось прочитать папку «{directory.FullName}»: {ex.Message}");
                continue;
            }

            var subdirectories = new List<(DirectoryInfo Directory, string EntryPrefix)>();

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entryName = prefix + "/" + child.Name;
                if (child is DirectoryInfo subdirectory)
                {
                    subdirectories.Add((subdirectory, entryName));
                }
                else if (child is FileInfo file)
                {
                    await AddFileAsync(archive, file, entryName, cancellationToken);
                }
            }

            // Кладём в стек в обратном порядке, чтобы папки обходились в исходном порядке.
            for (var i = subdirectories.Count - 1; i >= 0; i--)
            {
                var (subdirectory, entryPrefix) = subdirectories[i];

                // Пустые папки тоже должны попасть в архив.
                var directoryEntry = archive.CreateEntry(entryPrefix + "/");
                SetLastWriteTime(directoryEntry, subdirectory.LastWriteTime);
                pending.Push((subdirectory, entryPrefix));
            }
        }
    }

    private static async Task AddFileAsync(
        ZipArchive archive,
        FileInfo file,
        string entryName,
        CancellationToken cancellationToken)
    {
        FileStream source;
        try
        {
            source = new FileStream(
                file.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл занят или исчез — пропускаем его, но сообщаем в консоль сервера.
            Console.Error.WriteLine($"Предупреждение: файл «{file.FullName}» пропущен: {ex.Message}");
            return;
        }

        await using (source)
        {
            var entry = archive.CreateEntry(entryName, GetCompressionLevel(file.Name));
            SetLastWriteTime(entry, file.LastWriteTime);

            await using var target = entry.Open();
            await source.CopyToAsync(target, CopyBufferSize, cancellationToken);
        }
    }

    private static CompressionLevel GetCompressionLevel(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Length > 0 && AlreadyCompressedExtensions.Contains(extension)
            ? CompressionLevel.NoCompression
            : CompressionLevel.Fastest;
    }

    private static void SetLastWriteTime(ZipArchiveEntry entry, DateTime localTime)
    {
        // ZIP хранит время в формате DOS (1980–2107). Файлы вне диапазона не должны ломать архив.
        if (localTime.Year < 1980)
        {
            localTime = new DateTime(1980, 1, 1, 0, 0, 0, localTime.Kind);
        }
        else if (localTime.Year > 2107)
        {
            localTime = new DateTime(2107, 12, 31, 23, 59, 58, localTime.Kind);
        }

        try
        {
            entry.LastWriteTime = new DateTimeOffset(localTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            // Некорректная дата файловой системы — оставляем время по умолчанию.
        }
    }
}
