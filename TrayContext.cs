using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FileShareServer;

/// <summary>
/// Фоновый режим без окна: сервер работает, значок в области уведомлений позволяет
/// снова открыть локальную веб-панель или остановить сервер.
/// </summary>
public sealed class WebTrayContext : ApplicationContext
{
    private const uint CtrlCEvent = 0;
    private const uint CtrlBreakEvent = 1;
    private const uint CtrlCloseEvent = 2;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;

    private readonly ShareServer _server;
    private readonly string _url;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Icon _icon;
    private readonly TrayMessageWindow _invoker;
    private readonly ConsoleCtrlHandler _consoleCtrlHandler;
    private readonly object _openGate = new();
    private long _lastOpenTicks;
    private int _exitRequested;
    private int _cleaned;

    private delegate bool ConsoleCtrlHandler(uint ctrlType);

    public WebTrayContext(ShareServer server, string url)
    {
        _server = server;
        _url = url;
        _icon = AppIcon.LoadTray();

        // Скрытое окно создаёт оконный хэндл на UI-потоке, через который можно
        // безопасно вызвать остановку сервера из HTTP-потока или меню значка,
        // а также принять запрос от повторно запущенной копии программы.
        _invoker = new TrayMessageWindow(OpenPanel, RequestExit, CleanupTray)
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
        };
        _ = _invoker.Handle;

        _menu = new ContextMenuStrip();
        _menu.Items.Add("Открыть панель управления", null, (_, _) => OpenPanel());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Остановить сервер и выйти", null, (_, _) => RequestExit());

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "FileShareServer — сервер запущен",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _notifyIcon.DoubleClick += (_, _) => OpenPanel();

        Application.ApplicationExit += OnApplicationExit;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        _consoleCtrlHandler = OnConsoleCtrl;
        SetConsoleCtrlHandler(_consoleCtrlHandler, add: true);
    }

    public void OpenPanel()
    {
        var now = Environment.TickCount64;
        lock (_openGate)
        {
            // Не открываем несколько вкладок подряд от двойного клика или повторного запуска.
            if (now - _lastOpenTicks < 1500)
            {
                return;
            }

            _lastOpenTicks = now;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Не удалось открыть браузер — пользователь может открыть адрес вручную.
        }
    }

    public void RequestExit()
    {
        if (Interlocked.Exchange(ref _exitRequested, 1) != 0)
        {
            return;
        }

        try
        {
            _invoker.BeginInvoke(new Action(ExitNow));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            ExitNow();
        }
    }

    private async void ExitNow()
    {
        CleanupTray();
        try
        {
            await _server.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
        finally
        {
            ExitThread();
        }
    }

    private void OnApplicationExit(object? sender, EventArgs e) => CleanupTray();

    private void OnProcessExit(object? sender, EventArgs e) => CleanupTrayFromAnyThread();

    private bool OnConsoleCtrl(uint ctrlType)
    {
        if (ctrlType is not (CtrlCEvent or CtrlBreakEvent or CtrlCloseEvent or CtrlLogoffEvent or CtrlShutdownEvent))
        {
            return false;
        }

        // Консоль закрывают или завершают процесс: убираем значок до того,
        // как Windows убьёт процесс, чтобы в трее не осталось «призрака».
        CleanupTrayFromAnyThread();
        return false;
    }

    private void CleanupTrayFromAnyThread()
    {
        if (Volatile.Read(ref _cleaned) != 0)
        {
            return;
        }

        try
        {
            if (_invoker.IsHandleCreated && !_invoker.IsDisposed)
            {
                if (_invoker.InvokeRequired)
                {
                    _invoker.Invoke(new Action(CleanupTray));
                }
                else
                {
                    CleanupTray();
                }

                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        CleanupTray();
    }

    private void CleanupTray()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) != 0)
        {
            return;
        }

        Application.ApplicationExit -= OnApplicationExit;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        SetConsoleCtrlHandler(_consoleCtrlHandler, add: false);

        try
        {
            _notifyIcon.Visible = false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        try
        {
            _notifyIcon.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        try
        {
            _menu.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        _icon.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CleanupTray();
            _invoker.Dispose();
        }

        base.Dispose(disposing);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler? handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);

    private sealed class TrayMessageWindow : Form
    {
        private readonly Action _showPanelRequested;
        private readonly Action _exitRequested;
        private readonly Action _cleanupTray;

        public TrayMessageWindow(Action showPanelRequested, Action exitRequested, Action cleanupTray)
        {
            _showPanelRequested = showPanelRequested;
            _exitRequested = exitRequested;
            _cleanupTray = cleanupTray;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == SingleInstanceLock.ShowPanelRequestMessage)
            {
                _showPanelRequested();
                return;
            }

            if (m.Msg == WmQueryEndSession)
            {
                _cleanupTray();
                m.Result = new IntPtr(1);
                return;
            }

            if (m.Msg == WmEndSession)
            {
                _cleanupTray();
                return;
            }

            if (m.Msg == 0x0010) // WM_CLOSE
            {
                _exitRequested();
                return;
            }

            base.WndProc(ref m);
        }
    }
}
