using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FileShareServer;

public sealed record SmbSettingsDto(
    string? Destination,
    string? Username,
    bool HasPassword,
    bool RememberPassword);

/// <summary>
/// Настройки панели и список загруженных в раздачу файлов, сохраняемые между запусками.
/// Пароль SMB шифруется средствами Windows (DPAPI) и привязан к текущей учётной записи.
/// </summary>
public sealed class AppStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly string _filePath;
    private StateData _data;

    public static AppStateStore Default { get; } = new(GetDefaultPath());

    public AppStateStore(string filePath)
    {
        _filePath = filePath;
        _data = Load(filePath);
    }

    public static string GetDefaultPath()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FileShareServer");
        return Path.Combine(directory, "state.json");
    }

    public SmbSettingsDto GetSmbSettings()
    {
        lock (_gate)
        {
            return new SmbSettingsDto(
                _data.SmbDestination,
                _data.SmbUsername,
                _data.SmbRememberPassword && !string.IsNullOrEmpty(_data.SmbPasswordProtected),
                _data.SmbRememberPassword);
        }
    }

    public void SaveSmbSettings(string? destination, string? username, string? password, bool rememberPassword)
    {
        lock (_gate)
        {
            var newDestination = string.IsNullOrWhiteSpace(destination) ? null : destination.Trim();
            var newUsername = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
            var usernameChanged = !string.Equals(_data.SmbUsername, newUsername, StringComparison.OrdinalIgnoreCase);

            _data.SmbDestination = newDestination;
            _data.SmbUsername = newUsername;
            _data.SmbRememberPassword = rememberPassword;

            if (!rememberPassword)
            {
                _data.SmbPasswordProtected = null;
            }
            else if (!string.IsNullOrEmpty(password))
            {
                _data.SmbPasswordProtected = ProtectPassword(password);
            }
            else if (usernameChanged)
            {
                _data.SmbPasswordProtected = null;
            }

            SaveLocked();
        }
    }

    public string? GetSavedSmbPassword(string? username)
    {
        lock (_gate)
        {
            if (!_data.SmbRememberPassword ||
                string.IsNullOrEmpty(_data.SmbPasswordProtected) ||
                string.IsNullOrWhiteSpace(username) ||
                !string.Equals(username.Trim(), _data.SmbUsername, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return UnprotectPassword(_data.SmbPasswordProtected);
        }
    }

    /// <summary>
    /// Добавляет в каталог файлы из папки приёма. При первом запуске новой версии
    /// в список попадают все уже накопившиеся в папке файлы, дальше список ведётся явно.
    /// </summary>
    public void SyncUploadedShares(ShareCatalog catalog, string directory)
    {
        var normalized = NormalizeDirectory(directory);
        var pathsToAdd = new List<string>();

        lock (_gate)
        {
            var key = FindUploadKeyLocked(normalized);
            UploadShareEntry entry;
            if (key is null)
            {
                entry = new UploadShareEntry { Initialized = true };
                try
                {
                    if (Directory.Exists(normalized))
                    {
                        foreach (var file in Directory.EnumerateFiles(normalized, "*", SearchOption.TopDirectoryOnly))
                        {
                            if (!UploadStore.IsInternalName(Path.GetFileName(file)))
                            {
                                entry.Items.Add(Path.GetFullPath(file));
                            }
                        }

                        foreach (var folder in Directory.EnumerateDirectories(normalized, "*", SearchOption.TopDirectoryOnly))
                        {
                            if (!UploadStore.IsInternalName(Path.GetFileName(folder)))
                            {
                                entry.Items.Add(Path.GetFullPath(folder));
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // Если папку прочитать не удалось, просто начнём с пустого списка.
                }

                _data.UploadShares[normalized] = entry;
            }
            else
            {
                entry = _data.UploadShares[key];
            }

            var originalCount = entry.Items.Count;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            entry.Items = entry.Items
                .Where(path => !string.IsNullOrWhiteSpace(path) &&
                               (File.Exists(path) || Directory.Exists(path)) &&
                               seen.Add(path))
                .ToList();

            if (key is null || entry.Items.Count != originalCount)
            {
                SaveLocked();
            }

            pathsToAdd.AddRange(entry.Items);
        }

        foreach (var path in pathsToAdd)
        {
            catalog.TryAdd(path, out _, out _);
        }
    }

    public void RecordUploadedShare(string directory, string fullPath)
    {
        var normalized = NormalizeDirectory(directory);
        var path = Path.GetFullPath(fullPath);

        lock (_gate)
        {
            var key = FindUploadKeyLocked(normalized);
            if (key is null)
            {
                key = normalized;
                _data.UploadShares[key] = new UploadShareEntry { Initialized = true };
            }

            var entry = _data.UploadShares[key];
            if (!entry.Items.Any(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)))
            {
                entry.Items.Add(path);
                SaveLocked();
            }
        }
    }

    public void RemoveUploadedShare(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        lock (_gate)
        {
            var changed = false;
            foreach (var entry in _data.UploadShares.Values)
            {
                if (entry.Items.RemoveAll(item => string.Equals(item, fullPath, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    changed = true;
                }
            }

            if (changed)
            {
                SaveLocked();
            }
        }
    }

    /// <summary>Убирает из сохранённого списка путь и всё, что находится внутри папки.</summary>
    public void RemoveUploadedSharesUnder(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var normalized = NormalizeDirectory(fullPath);
        var prefix = normalized + Path.DirectorySeparatorChar;
        lock (_gate)
        {
            var changed = false;
            foreach (var entry in _data.UploadShares.Values)
            {
                if (entry.Items.RemoveAll(item =>
                        string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase) ||
                        item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    changed = true;
                }
            }

            if (changed)
            {
                SaveLocked();
            }
        }
    }

    public void ClearUploadedShares(string directory)
    {
        var normalized = NormalizeDirectory(directory);
        lock (_gate)
        {
            var key = FindUploadKeyLocked(normalized);
            if (key is not null)
            {
                _data.UploadShares.Remove(key);
                SaveLocked();
            }
        }
    }

    private string? FindUploadKeyLocked(string directory)
    {
        foreach (var key in _data.UploadShares.Keys)
        {
            if (string.Equals(key, directory, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    private void SaveLocked()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_data, JsonOptions), new UTF8Encoding(false));
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Ошибка сохранения настроек не должна ломать работу сервера.
        }
    }

    private static StateData Load(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return new StateData();
            }

            var json = File.ReadAllText(filePath, Encoding.UTF8);
            var data = JsonSerializer.Deserialize<StateData>(json, JsonOptions);
            if (data is null)
            {
                return new StateData();
            }

            data.UploadShares ??= new Dictionary<string, UploadShareEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in data.UploadShares.Values)
            {
                entry.Items ??= [];
            }

            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new StateData();
        }
    }

    private static string NormalizeDirectory(string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static string? ProtectPassword(string password)
    {
        try
        {
            return Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(password)));
        }
        catch (Exception ex) when (ex is Win32Exception or FormatException or OutOfMemoryException)
        {
            return null;
        }
    }

    private static string? UnprotectPassword(string protectedBase64)
    {
        try
        {
            return Encoding.UTF8.GetString(Unprotect(Convert.FromBase64String(protectedBase64)));
        }
        catch (Exception ex) when (ex is Win32Exception or FormatException or OutOfMemoryException)
        {
            return null;
        }
    }

    private static byte[] Protect(byte[] data) => Transform(data, protect: true);

    private static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        const int CryptProtectUiForbidden = 0x1;

        var input = new DataBlob
        {
            cbData = data.Length,
            pbData = Marshal.AllocHGlobal(Math.Max(1, data.Length)),
        };
        if (data.Length > 0)
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
        }

        DataBlob output = default;
        try
        {
            var ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var result = new byte[output.cbData];
            if (output.cbData > 0)
            {
                Marshal.Copy(output.pbData, result, 0, output.cbData);
            }

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private sealed class StateData
    {
        public string? SmbDestination { get; set; }
        public string? SmbUsername { get; set; }
        public string? SmbPasswordProtected { get; set; }
        public bool SmbRememberPassword { get; set; } = true;
        public Dictionary<string, UploadShareEntry> UploadShares { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class UploadShareEntry
    {
        public bool Initialized { get; set; } = true;
        public List<string> Items { get; set; } = [];
    }
}
