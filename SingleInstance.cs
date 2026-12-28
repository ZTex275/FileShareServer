using System.Runtime.InteropServices;

namespace FileShareServer;

/// <summary>
/// Не даёт запустить несколько фоновых копий с несколькими значками в трее.
/// Повторный запуск просит уже работающую копию открыть панель управления.
/// </summary>
internal sealed class SingleInstanceLock : IDisposable
{
    private const string MutexName = @"Local\FileShareServer.WebTray";
    private const uint HwndBroadcast = 0xFFFF;

    private static readonly int ShowPanelMessage =
        RegisterWindowMessage("FileShareServer.ShowPanel.7D3F6C1A");

    private readonly Mutex _mutex;
    private bool _released;

    private SingleInstanceLock(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static int ShowPanelRequestMessage => ShowPanelMessage;

    public static SingleInstanceLock? TryAcquire()
    {
        var mutex = new Mutex(initiallyOwned: false, MutexName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(0, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // Предыдущая копия завершилась аварийно — блокировка перешла к нам.
            acquired = true;
        }

        if (!acquired)
        {
            mutex.Dispose();
            return null;
        }

        return new SingleInstanceLock(mutex);
    }

    public static void NotifyExistingInstance()
    {
        if (ShowPanelMessage == 0)
        {
            return;
        }

        // Повторяем несколько раз: уже работающая копия могла ещё создавать скрытое окно.
        // Повторные открытия гасятся защитой от дублей в WebTrayContext.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(400);
            }

            PostMessage(new IntPtr(HwndBroadcast), ShowPanelMessage, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Мьютекс уже не принадлежит этому потоку.
        }

        _mutex.Dispose();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
