using System.Net;
using System.Net.Sockets;

namespace FileShareServer;

/// <summary>Итог отправки файла или папки на другой компьютер по SMB.</summary>
public sealed record SmbSendOutcome(
    bool Ok,
    string Message,
    string? DestinationUnc,
    string? TargetPath,
    int FilesCopied,
    long BytesCopied,
    IReadOnlyList<string> Skipped,
    string? Detail);

/// <summary>
/// Копирует файл или папку на другой компьютер Windows через встроенный SMB-доступ.
/// Устанавливать что-либо на получателе не нужно; используются права текущей учётной записи Windows.
/// </summary>
public static class SmbSender
{
    private const int BufferSize = 1024 * 1024;
    private const int SmbPort = 445;
    private static readonly TimeSpan SmbProbeTimeout = TimeSpan.FromSeconds(2.5);

    private static readonly EnumerationOptions EnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private static readonly HashSet<string> ExcludedProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public", "Default", "Default User", "All Users", "WDAGUtilityAccount",
        "defaultuser0", "systemprofile", "LocalService", "NetworkService",
    };

    private sealed record Destination(string Unc, string? LocalPath);

    public static async Task<SmbSendOutcome> SendAsync(
        ShareItem item,
        IPAddress host,
        string? customDestination,
        CancellationToken cancellationToken)
    {
        var hostText = host.ToString();

        if (item.IsDirectory)
        {
            if (!Directory.Exists(item.FullPath))
            {
                return Failure("Папка больше не существует на этом компьютере.");
            }
        }
        else if (!File.Exists(item.FullPath))
        {
            return Failure("Файл больше не существует на этом компьютере.");
        }

        if (!await IsSmbReachableAsync(host, cancellationToken))
        {
            return Failure(
                $"Компьютер {hostText} не отвечает по SMB (порт 445). " +
                "Проверьте, что на нём включён общий доступ к файлам и порт разрешён в брандмауэре.");
        }

        var destination = ResolveDestination(hostText, customDestination, cancellationToken, out var destinationError);
        if (destination is null)
        {
            return Failure(destinationError!);
        }

        var sourceName = item.IsDirectory ? ZipStreamer.GetArchiveName(item) : GetFileName(item);

        try
        {
            if (item.IsDirectory)
            {
                var destinationFolder = GetUniquePath(destination.Unc, sourceName, isDirectory: true);
                var (files, bytes, skipped) = await CopyDirectoryAsync(item.FullPath, destinationFolder, cancellationToken);
                var message = $"Папка «{sourceName}» отправлена на {hostText}.";
                if (skipped.Count > 0)
                {
                    message += $" Часть файлов пропущена ({skipped.Count}).";
                }

                return new SmbSendOutcome(
                    true,
                    message,
                    destinationFolder,
                    CombineTarget(destination.LocalPath, Path.GetFileName(destinationFolder)),
                    files,
                    bytes,
                    skipped,
                    null);
            }
            else
            {
                FileStream source;
                try
                {
                    source = OpenSource(item.FullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    return Failure($"Не удалось прочитать файл «{item.Name}»: {ex.Message}");
                }

                await using (source)
                {
                    var destinationFile = GetUniquePath(destination.Unc, sourceName, isDirectory: false);
                    long bytes;
                    await using (var target = OpenDestination(destinationFile))
                    {
                        await source.CopyToAsync(target, BufferSize, cancellationToken);
                        bytes = target.Length;
                    }

                    TrySetLastWriteTime(destinationFile, item.FullPath);

                    return new SmbSendOutcome(
                        true,
                        $"Файл «{sourceName}» отправлен на {hostText}.",
                        destinationFile,
                        CombineTarget(destination.LocalPath, Path.GetFileName(destinationFile)),
                        1,
                        bytes,
                        [],
                        null);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbSendOutcome(
                false,
                $"Нет прав на запись в папку «{destination.Unc}». Нужны права администратора на компьютере {hostText} " +
                "или общая папка с правом записи — укажите её вручную.",
                destination.Unc, null, 0, 0, [], ex.Message);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException)
        {
            return new SmbSendOutcome(
                false,
                $"Не удалось скопировать на компьютер {hostText}: {ex.Message} Часть файлов могла успеть скопироваться.",
                destination.Unc, null, 0, 0, [], ex.Message);
        }
    }

    private static Destination? ResolveDestination(
        string host,
        string? customDestination,
        CancellationToken cancellationToken,
        out string? error)
    {
        error = null;

        if (!string.IsNullOrWhiteSpace(customDestination))
        {
            var segments = customDestination.Trim().TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (!customDestination.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) || segments.Length < 2)
            {
                error = @"Укажите сетевую папку полностью, например \\ПК\Share.";
                return null;
            }

            var unc = @"\\" + string.Join('\\', segments);
            try
            {
                if (!Directory.Exists(unc))
                {
                    Directory.CreateDirectory(unc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
            {
                error = $"Не удалось открыть или создать папку «{unc}»: {ex.Message}";
                return null;
            }

            return new Destination(unc, DeriveLocalPath(unc));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return FindAutoDestination(host, cancellationToken, out error);
    }

    private static Destination? FindAutoDestination(string host, CancellationToken cancellationToken, out string? error)
    {
        error = null;

        // 1. Папка «Загрузки» активного пользователя на том ПК (через административную сетевую папку C$).
        var usersRoot = $@"\\{host}\C$\Users";
        var profiles = new List<(string Name, string Downloads, DateTime Activity)>();
        try
        {
            if (Directory.Exists(usersRoot))
            {
                foreach (var profile in Directory.EnumerateDirectories(usersRoot, "*", EnumerationOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(profile);
                    if (ExcludedProfiles.Contains(name))
                    {
                        continue;
                    }

                    var downloads = Path.Combine(profile, "Downloads");
                    if (Directory.Exists(downloads))
                    {
                        profiles.Add((name, downloads, GetLastActivity(profile, downloads)));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Нет доступа к C$ — попробуем общую папку ниже.
        }

        foreach (var profile in profiles.OrderByDescending(item => item.Activity))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CanWrite(profile.Downloads, cancellationToken))
            {
                return new Destination(profile.Downloads, $@"C:\Users\{profile.Name}\Downloads");
            }
        }

        // 2. Общая папка Users (если она опубликована на том ПК), затем C$ -> Users\Public\Downloads.
        var publicCandidates = new[]
        {
            (Unc: $@"\\{host}\Users\Public\Downloads", Local: @"C:\Users\Public\Downloads"),
            (Unc: $@"\\{host}\C$\Users\Public\Downloads", Local: @"C:\Users\Public\Downloads"),
        };

        foreach (var candidate in publicCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(candidate.Unc))
                {
                    Directory.CreateDirectory(candidate.Unc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            if (CanWrite(candidate.Unc, cancellationToken))
            {
                return new Destination(candidate.Unc, candidate.Local);
            }
        }

        error = $"Не удалось найти папку с правом записи на ПК {host}. " +
                "Нужны права администратора на том ПК (для папки «Загрузки») или общая папка с правом записи — " +
                $@"укажите её вручную, например \\{host}\Share.";
        return null;
    }

    private static bool CanWrite(string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var probe = Path.Combine(directory, ".fileshare-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            try
            {
                File.Delete(probe);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Временный файл мог не создаться.
            }

            return false;
        }
    }

    private static DateTime GetLastActivity(string profile, string downloads)
    {
        var latest = Directory.GetLastWriteTimeUtc(downloads);
        try
        {
            var hive = File.GetLastWriteTimeUtc(Path.Combine(profile, "NTUSER.DAT"));
            if (hive > latest)
            {
                latest = hive;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            var profileTime = Directory.GetLastWriteTimeUtc(profile);
            if (profileTime > latest)
            {
                latest = profileTime;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return latest;
    }

    private static async Task<(int Files, long Bytes, List<string> Skipped)> CopyDirectoryAsync(
        string sourceRoot,
        string destinationRoot,
        CancellationToken cancellationToken)
    {
        var skipped = new List<string>();
        var files = 0;
        long bytes = 0;

        Directory.CreateDirectory(destinationRoot);
        var pending = new Stack<(DirectoryInfo Source, string Destination)>();
        pending.Push((new DirectoryInfo(sourceRoot), destinationRoot));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, destinationDirectory) = pending.Pop();

            List<FileSystemInfo> children;
            try
            {
                children = directory.EnumerateFileSystemInfos("*", EnumerationOptions).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                skipped.Add($"{GetRelativeName(sourceRoot, directory.FullName)} — не удалось прочитать папку: {ex.Message}");
                continue;
            }

            var subdirectories = new List<(DirectoryInfo Source, string Destination)>();
            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (child is DirectoryInfo subdirectory)
                {
                    var subdirectoryDestination = Path.Combine(destinationDirectory, subdirectory.Name);
                    Directory.CreateDirectory(subdirectoryDestination);
                    subdirectories.Add((subdirectory, subdirectoryDestination));
                }
                else if (child is FileInfo file)
                {
                    FileStream source;
                    try
                    {
                        source = OpenSource(file.FullName);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        skipped.Add($"{GetRelativeName(sourceRoot, file.FullName)} — {ex.Message}");
                        continue;
                    }

                    var destinationFile = Path.Combine(destinationDirectory, file.Name);
                    await using (source)
                    {
                        await using var target = OpenDestination(destinationFile);
                        await source.CopyToAsync(target, BufferSize, cancellationToken);
                        bytes += target.Length;
                    }

                    TrySetLastWriteTime(destinationFile, file.FullName);
                    files++;
                }
            }

            for (var i = subdirectories.Count - 1; i >= 0; i--)
            {
                pending.Push(subdirectories[i]);
            }
        }

        return (files, bytes, skipped);
    }

    private static async Task<bool> IsSmbReachableAsync(IPAddress host, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SmbProbeTimeout);
        try
        {
            await client.ConnectAsync(host, SmbPort, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static FileStream OpenSource(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static FileStream OpenDestination(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string GetUniquePath(string directory, string name, bool isDirectory)
    {
        var candidate = Path.Combine(directory, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var baseName = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        var extension = isDirectory ? string.Empty : Path.GetExtension(name);
        for (var i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{baseName} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("Не удалось подобрать свободное имя для файла или папки.");
    }

    private static string GetFileName(ShareItem item)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(item.FullPath);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? item.Name : name;
    }

    private static string GetRelativeName(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        return relative == "." ? new DirectoryInfo(fullPath).Name : relative;
    }

    private static string? DeriveLocalPath(string unc)
    {
        var parts = unc[2..].Split('\\', 3);
        if (parts.Length < 2)
        {
            return null;
        }

        var share = parts[1];
        var rest = parts.Length == 3 ? parts[2] : string.Empty;

        if (share.Length == 2 && share[1] == '$' && char.IsAsciiLetter(share[0]))
        {
            return $"{char.ToUpperInvariant(share[0])}:\\" + rest;
        }

        if (share.Equals("Users", StringComparison.OrdinalIgnoreCase))
        {
            return @"C:\Users" + (rest.Length > 0 ? "\\" + rest : string.Empty);
        }

        return null;
    }

    private static string? CombineTarget(string? localDirectory, string name)
    {
        if (string.IsNullOrEmpty(localDirectory))
        {
            return null;
        }

        return Path.Combine(localDirectory, name);
    }

    private static void TrySetLastWriteTime(string destinationFile, string sourceFile)
    {
        try
        {
            File.SetLastWriteTimeUtc(destinationFile, File.GetLastWriteTimeUtc(sourceFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // Время изменения не критично для передачи.
        }
    }

    private static SmbSendOutcome Failure(string message, string? detail = null) =>
        new(false, message, null, null, 0, 0, [], detail);
}
