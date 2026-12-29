namespace FileShareServer;

public sealed record FolderFileEntry(string Path, long Size);

public sealed record FolderManifest(
    int Id,
    string Name,
    long TotalSize,
    int TotalFiles,
    IReadOnlyList<string> Directories,
    IReadOnlyList<FolderFileEntry> Files);

/// <summary>
/// Список файлов и папок внутри общей папки для скачивания по отдельности
/// (без упаковки в ZIP) и безопасное разрешение пути отдельного файла.
/// </summary>
public static class FolderListing
{
    private static readonly EnumerationOptions EnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        // Символические ссылки и junction-точки пропускаем, чтобы не зациклиться.
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    public static FolderManifest Build(ShareItem item, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(item.FullPath);
        var directories = new List<string>();
        var files = new List<FolderFileEntry>();
        long totalSize = 0;

        var pending = new Stack<(DirectoryInfo Directory, string Prefix)>();
        pending.Push((new DirectoryInfo(root), string.Empty));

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

            var subdirectories = new List<(DirectoryInfo Directory, string Prefix)>();
            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var relativePath = prefix.Length == 0 ? child.Name : prefix + "/" + child.Name;
                if (child is DirectoryInfo subdirectory)
                {
                    directories.Add(relativePath);
                    subdirectories.Add((subdirectory, relativePath));
                }
                else if (child is FileInfo file)
                {
                    long size;
                    try
                    {
                        size = file.Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"Предупреждение: файл «{file.FullName}» пропущен: {ex.Message}");
                        continue;
                    }

                    files.Add(new FolderFileEntry(relativePath, size));
                    totalSize += size;
                }
            }

            // Кладём в стек в обратном порядке, чтобы папки обходились в исходном порядке.
            for (var i = subdirectories.Count - 1; i >= 0; i--)
            {
                pending.Push(subdirectories[i]);
            }
        }

        return new FolderManifest(item.Id, item.Name, totalSize, files.Count, directories, files);
    }

    /// <summary>Разрешает относительный путь файла внутри общей папки и запрещает выход за её пределы.</summary>
    public static bool TryResolveFile(string rootPath, string? relativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\0'))
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
        {
            return false;
        }

        var segments = normalized.Split('/');
        var root = Path.GetFullPath(rootPath);
        var current = Path.TrimEndingDirectorySeparator(root);

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }

            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return false;
            }

            current = Path.Combine(current, segment);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                if (i < segments.Length - 1)
                {
                    if ((attributes & FileAttributes.Directory) == 0)
                    {
                        return false;
                    }
                }
                else if ((attributes & FileAttributes.Directory) != 0)
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        var rootWithSeparator = Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!current.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        fullPath = current;
        return true;
    }
}
