using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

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
    string? Detail,
    bool NeedsCredentials = false,
    bool Cancelled = false);

/// <summary>Текущее состояние отправки по SMB для отображения прогресса в панели.</summary>
public sealed record SmbProgress(
    string Phase,
    string? Message,
    long BytesCopied,
    long TotalBytes,
    int FilesCopied,
    int TotalFiles,
    int FilesSkipped,
    string? CurrentFile);

internal sealed record SmbConnectionTarget(string Unc, string? LocalPath);

internal sealed record SmbConnectionOutcome(
    bool Ok,
    string Message,
    string? Detail,
    bool NeedsCredentials,
    SmbConnectionTarget? Target)
{
    public static SmbConnectionOutcome Fail(string message, string? detail = null, bool needsCredentials = false) =>
        new(false, message, detail, needsCredentials, null);
}

/// <summary>
/// Копирует файл или папку на другой компьютер Windows через встроенный SMB-доступ.
/// Может подключаться к сетевой папке с указанными логином и паролем через WNetAddConnection2,
/// поэтому предварительно открывать её в Проводнике не требуется.
/// </summary>
public static class SmbSender
{
    private const int BufferSize = 1024 * 1024;
    private const int SmbPort = 445;
    private const int ResourceTypeDisk = 1;
    private const int ConnectTemporary = 0x00000004;
    private const int ErrorSessionCredentialConflict = 1219;
    private const int ErrorOperationAborted = 995;
    private const int ErrorRequestAborted = 1235;
    private const uint CopyProgressContinue = 0;
    private const uint CopyProgressCancel = 1;
    private const uint CopyFileFailIfExists = 0x00000001;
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

    private sealed record ConnectionResult(
        bool Ok,
        int ErrorCode,
        string Message,
        string? Detail,
        bool NeedsCredentials);

    public static async Task<SmbSendOutcome> SendAsync(
        ShareItem item,
        IPAddress host,
        string? customDestination,
        string? username,
        string? password,
        Action<SmbProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        var reporter = new ProgressReporter(onProgress);
        var hostText = host.ToString();

        reporter.SetPhase("prepare", $"Проверяю «{item.Name}»…");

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

        reporter.SetPhase("connecting", $"Проверяю доступность {hostText} по SMB…");
        if (!await IsSmbReachableAsync(host, cancellationToken))
        {
            return Failure(
                $"Компьютер {hostText} не отвечает по SMB (порт 445). " +
                "Проверьте, что на нём включён общий доступ к файлам и порт разрешён в брандмауэре.");
        }

        var connection = ResolveAndConnect(
            host,
            customDestination,
            username,
            password,
            createDirectoryIfMissing: true,
            onPhase: (phase, message) => reporter.SetPhase(phase, message ?? string.Empty),
            cancellationToken);
        if (!connection.Ok || connection.Target is null)
        {
            return Failure(connection.Message, connection.Detail, connection.NeedsCredentials);
        }

        var destination = connection.Target;
        var sourceName = item.IsDirectory ? ZipStreamer.GetArchiveName(item) : GetFileName(item);

        try
        {
            if (item.IsDirectory)
            {
                reporter.SetPhase("prepare", $"Считаю файлы в папке «{sourceName}»…");
                var (totalFiles, totalBytes) = MeasureDirectory(item.FullPath, cancellationToken);
                reporter.SetTotals(totalBytes, totalFiles);
                reporter.SetPhase("copy", $"Копирую папку «{sourceName}»…");

                // Сначала копируем во временную папку на том же диске, и только после успеха
                // переименовываем в итоговую: при ошибке или отмене не остаётся битой папки.
                var stagingFolder = Path.Combine(destination.Unc, ".~fs-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var (files, bytes, skipped) = await CopyDirectoryAsync(
                        item.FullPath, stagingFolder, reporter, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    var destinationFolder = MoveToUniquePath(stagingFolder, destination.Unc, sourceName, isDirectory: true);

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
                finally
                {
                    // После успешного переноса временной папки уже нет, а при ошибке или
                    // отмене удаляем её вместе с недокопированными файлами.
                    TryDeleteDirectory(stagingFolder);
                }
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

                long sourceLength;
                try
                {
                    sourceLength = source.Length;
                }
                finally
                {
                    await source.DisposeAsync();
                }

                reporter.SetTotals(sourceLength, 1);
                reporter.SetPhase("copy", $"Копирую файл «{sourceName}»…");
                reporter.SetCurrentFile(sourceName);

                // Файл пишется во временное имя и переименовывается только после полного копирования,
                // поэтому при обрыве или отмене итоговый файл на том ПК не остаётся повреждённым.
                var tempFile = Path.Combine(destination.Unc, ".~fs-" + Guid.NewGuid().ToString("N") + ".part");
                string destinationFile;
                long bytes;
                try
                {
                    bytes = await CopyFileExAsync(item.FullPath, tempFile, reporter, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    destinationFile = MoveToUniquePath(tempFile, destination.Unc, sourceName, isDirectory: false);
                }
                catch
                {
                    TryDeleteFile(tempFile);
                    throw;
                }

                reporter.FileCompleted();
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SmbSendOutcome(
                false,
                $"Нет прав на запись в папку «{destination.Unc}». Нужны права администратора на компьютере {hostText} " +
                "или общая папка с правом записи — укажите логин и пароль с нужными правами.",
                destination.Unc, null, 0, reporter.BytesCopied, [], ex.Message, NeedsCredentials: true);
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException)
        {
            return new SmbSendOutcome(
                false,
                $"Не удалось скопировать на компьютер {hostText}: {ex.Message} Часть файлов могла успеть скопироваться.",
                destination.Unc, null, 0, reporter.BytesCopied, [], ex.Message);
        }
    }

    private static bool TryParseCustomDestination(
        string raw,
        out string unc,
        out string shareRoot,
        out string? error)
    {
        unc = string.Empty;
        shareRoot = string.Empty;
        error = null;

        var trimmed = raw.Trim().Trim('"');
        if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            error = @"Укажите сетевую папку полностью, например \\ПК\Share.";
            return false;
        }

        var segments = trimmed[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || segments.Any(segment => segment is "." or ".."))
        {
            error = @"Укажите сетевую папку полностью, например \\ПК\Share.";
            return false;
        }

        shareRoot = $@"\\{segments[0]}\{segments[1]}";
        unc = $@"\\{string.Join('\\', segments)}";
        return true;
    }

    private static ConnectionResult ConnectToShare(string shareRoot, string? username, string? password)
    {
        var resource = new NetResource
        {
            dwType = ResourceTypeDisk,
            lpRemoteName = shareRoot,
        };

        var errorCode = WNetAddConnection2W(ref resource, password, username, ConnectTemporary);
        if (errorCode == ErrorSessionCredentialConflict && !string.IsNullOrWhiteSpace(username))
        {
            // Пользователь мог ранее подключиться к этому ПК под другой учётной записью.
            WNetCancelConnection2W(shareRoot, 0, true);
            var serverRoot = GetServerRoot(shareRoot);
            if (!string.Equals(serverRoot, shareRoot, StringComparison.OrdinalIgnoreCase))
            {
                WNetCancelConnection2W(serverRoot, 0, true);
            }

            errorCode = WNetAddConnection2W(ref resource, password, username, ConnectTemporary);
        }

        if (errorCode == 0)
        {
            return new ConnectionResult(true, 0, string.Empty, null, false);
        }

        var systemMessage = new Win32Exception(errorCode).Message;
        return new ConnectionResult(
            false,
            errorCode,
            DescribeConnectionError(errorCode, shareRoot),
            systemMessage,
            IsCredentialError(errorCode));
    }

    private static string DescribeConnectionError(int code, string remoteName)
    {
        var system = new Win32Exception(code).Message;
        return code switch
        {
            86 or 1326 => $"Не удалось войти на {remoteName}: неверный логин или пароль. Укажите логин и пароль учётной записи этого компьютера в блоке «Отправка по SMB».",
            5 => $"Нет доступа к {remoteName}. Укажите логин и пароль учётной записи с правами записи на том компьютере.",
            1219 => $"К {remoteName} уже есть подключение под другой учётной записью. Укажите другой логин или отключите старую сетевую папку в Проводнике.",
            53 or 67 or 1203 => $"Сетевая папка {remoteName} не найдена. Проверьте имя компьютера и название общей папки.",
            1327 or 1328 or 1329 or 1330 or 1331 or 1909 => $"Учётная запись не может войти на {remoteName}: {system}",
            _ => $"Не удалось подключиться к {remoteName}: {system} (код {code}).",
        };
    }

    private static bool IsCredentialError(int code) =>
        code is 5 or 86 or 1219 or 1326 or 1327 or 1328 or 1329 or 1330 or 1331 or 1909 or 2202;

    private static bool IsNameResolutionError(int code) => code is 53 or 67 or 1203;

    private static string GetServerName(string unc)
    {
        var trimmed = unc.TrimStart('\\');
        var slash = trimmed.IndexOf('\\');
        return slash < 0 ? trimmed : trimmed[..slash];
    }

    private static string GetShareName(string shareRoot)
    {
        var parts = shareRoot.TrimStart('\\').Split('\\', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[1] : shareRoot;
    }

    private static string RewriteServerName(string unc, string server)
    {
        var trimmed = unc.TrimStart('\\');
        var slash = trimmed.IndexOf('\\');
        return slash < 0 ? $@"\\{server}" : $@"\\{server}{trimmed[slash..]}";
    }

    private static string GetServerRoot(string shareRoot)
    {
        var trimmed = shareRoot.TrimStart('\\');
        var slash = trimmed.IndexOf('\\');
        return slash < 0 ? shareRoot : @"\\" + trimmed[..slash];
    }

    internal static SmbConnectionOutcome ResolveAndConnect(
        IPAddress host,
        string? customDestination,
        string? username,
        string? password,
        bool createDirectoryIfMissing,
        Action<string, string?>? onPhase,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hostText = host.ToString();
        var authUser = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        var authPassword = authUser is null ? null : password ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(customDestination))
        {
            if (!TryParseCustomDestination(customDestination, out var unc, out var shareRoot, out var parseError))
            {
                return SmbConnectionOutcome.Fail(parseError!);
            }

            onPhase?.Invoke("connecting", $"Подключаюсь к {shareRoot}…");
            var connection = ConnectToShare(shareRoot, authUser, authPassword);
            if (!connection.Ok && IsNameResolutionError(connection.ErrorCode))
            {
                // Имя компьютера может не находиться в сети (NetBIOS/DNS), хотя выбранный
                // в панели компьютер доступен по IP. Пробуем тот же ресурс по его адресу.
                var destinationServer = GetServerName(shareRoot);
                if (!string.Equals(destinationServer, hostText, StringComparison.OrdinalIgnoreCase) &&
                    !IPAddress.TryParse(destinationServer, out _))
                {
                    var ipShareRoot = $@"\\{hostText}\{GetShareName(shareRoot)}";
                    onPhase?.Invoke("connecting", $"Подключаюсь к {ipShareRoot}…");
                    var ipConnection = ConnectToShare(ipShareRoot, authUser, authPassword);
                    if (ipConnection.Ok || ipConnection.ErrorCode != connection.ErrorCode)
                    {
                        connection = ipConnection;
                        shareRoot = ipShareRoot;
                        unc = RewriteServerName(unc, hostText);
                    }
                }
            }

            if (!connection.Ok)
            {
                return SmbConnectionOutcome.Fail(connection.Message, connection.Detail, connection.NeedsCredentials);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (createDirectoryIfMissing)
            {
                try
                {
                    if (!Directory.Exists(unc))
                    {
                        Directory.CreateDirectory(unc);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
                {
                    return SmbConnectionOutcome.Fail(
                        $"Нет доступа к сетевой папке «{unc}». Укажите логин и пароль учётной записи с правами записи на том ПК.",
                        ex.Message,
                        needsCredentials: true);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
                {
                    return SmbConnectionOutcome.Fail($"Не удалось открыть или создать папку «{unc}»: {ex.Message}", ex.Message);
                }
            }
            else
            {
                try
                {
                    if (!Directory.Exists(unc))
                    {
                        return SmbConnectionOutcome.Fail($"Сетевая папка «{unc}» не найдена на компьютере {hostText}.");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
                {
                    return SmbConnectionOutcome.Fail($"Не удалось открыть сетевую папку «{unc}»: {ex.Message}", ex.Message);
                }
            }

            return new SmbConnectionOutcome(
                true,
                string.Empty,
                null,
                false,
                new SmbConnectionTarget(unc, DeriveLocalPath(unc)));
        }

        ConnectionResult? autoConnection = null;
        if (authUser is not null)
        {
            // Сначала устанавливаем сеанс с учётными данными пользователя, чтобы работали C$ и общие папки.
            onPhase?.Invoke("connecting", $"Подключаюсь к \\\\{hostText}\\C$…");
            autoConnection = ConnectToShare($@"\\{hostText}\C$", authUser, authPassword);
        }

        onPhase?.Invoke("prepare", $"Ищу папку для сохранения на {hostText}…");
        cancellationToken.ThrowIfCancellationRequested();
        var destination = FindAutoDestination(hostText, cancellationToken, out var destinationError);
        if (destination is null)
        {
            if (autoConnection is { Ok: false } && autoConnection.NeedsCredentials)
            {
                return SmbConnectionOutcome.Fail(autoConnection.Message, autoConnection.Detail, needsCredentials: true);
            }

            return SmbConnectionOutcome.Fail(destinationError!, null, needsCredentials: true);
        }

        return new SmbConnectionOutcome(true, string.Empty, null, false, destination);
    }

    private static SmbConnectionTarget? FindAutoDestination(string host, CancellationToken cancellationToken, out string? error)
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
                return new SmbConnectionTarget(profile.Downloads, $@"C:\Users\{profile.Name}\Downloads");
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
                return new SmbConnectionTarget(candidate.Unc, candidate.Local);
            }
        }

        error = $"Не удалось найти папку с правом записи на ПК {host}. " +
                "Если на том ПК используется другая учётная запись, укажите её логин и пароль в блоке «Отправка по SMB». " +
                $@"Либо укажите общую папку вручную, например \\{host}\Share.";
        return null;
    }

    private static (int Files, long Bytes) MeasureDirectory(string root, CancellationToken cancellationToken)
    {
        var files = 0;
        long bytes = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();

            List<FileSystemInfo> children;
            try
            {
                children = directory.EnumerateFileSystemInfos("*", EnumerationOptions).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (child is DirectoryInfo subdirectory)
                {
                    pending.Push(subdirectory);
                }
                else if (child is FileInfo file)
                {
                    try
                    {
                        bytes += file.Length;
                        files++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        return (files, bytes);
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
            TryDeleteFile(probe);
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
        ProgressReporter reporter,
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
                    var relativeName = GetRelativeName(sourceRoot, file.FullName);
                    reporter.SetCurrentFile(relativeName);

                    // Проверяем, что исходный файл можно открыть на чтение: занятые файлы
                    // пропускаем, как и раньше, не прерывая копирование всей папки.
                    try
                    {
                        await using var probe = OpenSource(file.FullName);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        skipped.Add($"{relativeName} — {ex.Message}");
                        reporter.FileSkipped();
                        continue;
                    }

                    var destinationFile = Path.Combine(destinationDirectory, file.Name);
                    bytes += await CopyFileExAsync(file.FullName, destinationFile, reporter, cancellationToken);
                    TrySetLastWriteTime(destinationFile, file.FullName);
                    files++;
                    reporter.FileCompleted();
                }
            }

            for (var i = subdirectories.Count - 1; i >= 0; i--)
            {
                pending.Push(subdirectories[i]);
            }
        }

        return (files, bytes, skipped);
    }

    /// <summary>
    /// Копирует файл средствами Windows (CopyFileEx) — так же быстро, как Проводник, с прогрессом
    /// и отменой. Файл назначения должен ещё не существовать (CopyFileFailIfExists).
    /// </summary>
    internal static Task<long> CopyFileExWithProgressAsync(
        string sourcePath,
        string destinationPath,
        Action<long>? onBytes,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cancelFlag = new int[1];
            var cancelPin = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
            long lastTransferred = 0;
            CopyProgressRoutine callback = (_, totalBytesTransferred, _, _, _, _, _, _, _) =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return CopyProgressCancel;
                }

                var delta = totalBytesTransferred - lastTransferred;
                if (delta > 0)
                {
                    lastTransferred = totalBytesTransferred;
                    if (onBytes is not null)
                    {
                        try
                        {
                            onBytes(delta);
                        }
                        catch
                        {
                            // Ошибка подписчика прогресса не должна прерывать копирование.
                        }
                    }
                }

                return CopyProgressContinue;
            };

            try
            {
                using var registration = cancellationToken.Register(static state =>
                {
                    var flag = (int[])state!;
                    Volatile.Write(ref flag[0], 1);
                }, cancelFlag);

                var ok = CopyFileExW(
                    sourcePath,
                    destinationPath,
                    callback,
                    IntPtr.Zero,
                    cancelPin.AddrOfPinnedObject(),
                    CopyFileFailIfExists);
                if (!ok)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    var error = Marshal.GetLastWin32Error();
                    if (error is ErrorRequestAborted or ErrorOperationAborted)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    var systemMessage = new Win32Exception(error).Message;
                    throw new IOException(
                        $"Не удалось скопировать файл: {systemMessage} (код {error}).",
                        new Win32Exception(error));
                }

                long actual;
                try
                {
                    actual = new FileInfo(destinationPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    actual = lastTransferred;
                }

                if (actual > lastTransferred && onBytes is not null)
                {
                    try
                    {
                        onBytes(actual - lastTransferred);
                    }
                    catch
                    {
                    }
                }

                return actual;
            }
            finally
            {
                cancelPin.Free();
                GC.KeepAlive(callback);
            }
        }, cancellationToken);
    }

    private static Task<long> CopyFileExAsync(
        string sourcePath,
        string destinationPath,
        ProgressReporter reporter,
        CancellationToken cancellationToken) =>
        CopyFileExWithProgressAsync(sourcePath, destinationPath, reporter.AddBytes, cancellationToken);

    private static string MoveToUniquePath(string tempPath, string destinationDirectory, string sourceName, bool isDirectory)
    {
        IOException? lastError = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var destination = GetUniquePath(destinationDirectory, sourceName, isDirectory);
            try
            {
                if (isDirectory)
                {
                    Directory.Move(tempPath, destination);
                }
                else
                {
                    File.Move(tempPath, destination);
                }

                return destination;
            }
            catch (IOException ex) when (File.Exists(destination) || Directory.Exists(destination))
            {
                // Имя успели занять параллельно — пробуем следующее свободное.
                lastError = ex;
            }
        }

        throw lastError ?? new IOException("Не удалось подобрать свободное имя для файла или папки.");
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

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
            }

            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
    }

    private static SmbSendOutcome Failure(string message, string? detail = null, bool needsCredentials = false) =>
        new(false, message, null, null, 0, 0, [], detail, needsCredentials);

    private sealed class ProgressReporter
    {
        private readonly Action<SmbProgress>? _sink;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _lastEmitMs = -1000;
        private string _phase = "prepare";
        private string? _message;
        private string? _currentFile;

        public ProgressReporter(Action<SmbProgress>? sink)
        {
            _sink = sink;
        }

        public long BytesCopied { get; private set; }
        public long TotalBytes { get; private set; }
        public int FilesCopied { get; private set; }
        public int TotalFiles { get; private set; }
        public int FilesSkipped { get; private set; }

        public void SetPhase(string phase, string? message)
        {
            _phase = phase;
            _message = message;
            Emit(force: true);
        }

        public void SetCurrentFile(string? file)
        {
            _currentFile = file;
        }

        public void SetTotals(long totalBytes, int totalFiles)
        {
            TotalBytes = Math.Max(0, totalBytes);
            TotalFiles = Math.Max(0, totalFiles);
            Emit(force: true);
        }

        public void AddBytes(long count)
        {
            var first = BytesCopied == 0;
            BytesCopied += count;
            if (BytesCopied > TotalBytes)
            {
                TotalBytes = BytesCopied;
            }

            Emit(force: first);
        }

        public void FileCompleted()
        {
            FilesCopied++;
            Emit(force: true);
        }

        public void FileSkipped()
        {
            FilesSkipped++;
            Emit(force: true);
        }

        private void Emit(bool force)
        {
            if (_sink is null)
            {
                return;
            }

            var now = _clock.ElapsedMilliseconds;
            if (!force && now - _lastEmitMs < 120)
            {
                return;
            }

            _lastEmitMs = now;
            try
            {
                _sink(new SmbProgress(
                    _phase,
                    _message,
                    BytesCopied,
                    TotalBytes,
                    FilesCopied,
                    TotalFiles,
                    FilesSkipped,
                    _currentFile));
            }
            catch
            {
                // Ошибка подписчика прогресса не должна прерывать копирование.
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint CopyProgressRoutine(
        long totalFileSize,
        long totalBytesTransferred,
        long streamSize,
        long streamBytesTransferred,
        uint streamNumber,
        uint callbackReason,
        IntPtr sourceFile,
        IntPtr destinationFile,
        IntPtr data);

    [DllImport("kernel32.dll", EntryPoint = "CopyFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExW(
        string existingFileName,
        string newFileName,
        CopyProgressRoutine progressRoutine,
        IntPtr data,
        IntPtr cancel,
        uint copyFlags);

    [DllImport("mpr.dll", EntryPoint = "WNetAddConnection2W", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(
        ref NetResource lpNetResource,
        string? lpPassword,
        string? lpUsername,
        int dwFlags);

    [DllImport("mpr.dll", EntryPoint = "WNetCancelConnection2W", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(
        string lpName,
        int dwFlags,
        [MarshalAs(UnmanagedType.Bool)] bool fForce);
}
