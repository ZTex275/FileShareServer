namespace FileShareServer;

public enum AddShareStatus
{
    Added,
    Duplicate,
    Invalid,
}

/// <summary>
/// Потокобезопасный список файлов и папок, открытых для скачивания.
/// Пополняется из окна программы и читается HTTP-обработчиками без перезапуска сервера.
/// </summary>
public sealed class ShareCatalog
{
    private readonly object _gate = new();
    private readonly List<ShareItem> _items = [];
    private int _nextId;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public IReadOnlyList<ShareItem> Snapshot()
    {
        lock (_gate)
        {
            return _items.ToArray();
        }
    }

    public ShareItem? Find(int id)
    {
        lock (_gate)
        {
            foreach (var item in _items)
            {
                if (item.Id == id)
                {
                    return item;
                }
            }

            return null;
        }
    }

    public AddShareStatus TryAdd(string rawPath, out ShareItem? item, out string? error)
    {
        item = null;
        error = null;

        var candidate = rawPath?.Trim().Trim('"') ?? string.Empty;
        if (candidate.Length == 0)
        {
            error = "пустой путь";
            return AddShareStatus.Invalid;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"{candidate} — некорректный путь";
            return AddShareStatus.Invalid;
        }

        var isDirectory = Directory.Exists(fullPath);
        if (!isDirectory && !File.Exists(fullPath))
        {
            error = $"{fullPath} — путь не найден";
            return AddShareStatus.Invalid;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        var name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(name))
        {
            name = Path.GetPathRoot(fullPath) ?? fullPath;
        }

        lock (_gate)
        {
            foreach (var existing in _items)
            {
                if (string.Equals(existing.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    item = existing;
                    error = $"Путь уже добавлен: {fullPath}";
                    return AddShareStatus.Duplicate;
                }
            }

            item = new ShareItem(_nextId++, fullPath, name, isDirectory);
            _items.Add(item);
            return AddShareStatus.Added;
        }
    }

    public bool Remove(int id)
    {
        lock (_gate)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Id == id)
                {
                    _items.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
        }
    }
}
