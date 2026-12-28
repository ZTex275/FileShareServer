using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FileShareServer;

/// <summary>
/// Фоновый режим без окна и без значка в трее: сервер работает, локальная веб-панель
/// открывается в браузере. Скрытое окно нужно только для запроса от повторного запуска
/// программы и для остановки сервера из веб-панели.
/// </summary>
public sealed class BackgroundContext : ApplicationContext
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
    private readonly MessageWindow _invoker;
    private readonly ConsoleCtrlHandler _consoleCtrlHandler;
    private readonly object _openGate = new();
    private long _lastOpenTicks;
    private int _exitRequested;

    private delegate bool ConsoleCtrlHandler(uint ctrlType);

    public BackgroundContext(ShareServer server, string url)
    {
        _server = server;
        _url = url;

        // Скрытое окно создаёт оконный хэндл на UI-потоке, через который можно
        // безопасно остановить сервер из HTTP-потока, а также принять запрос
        // от повторно запущенной копии программы.
        _invoker = new MessageWindow(OpenPanel, RequestExit)
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
        };
        _ = _invoker.Handle;

        _consoleCtrlHandler = OnConsoleCtrl;
        SetConsoleCtrlHandler(_consoleCtrlHandler, add: true);
    }

    public void OpenPanel()
    {
        var now = Environment.TickCount64;
        lock (_openGate)
        {
            // Не открываем несколько вкладок подряд от повторного запуска.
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

    private bool OnConsoleCtrl(uint ctrlType)
    {
        if (ctrlType is not (CtrlCEvent or CtrlBreakEvent or CtrlCloseEvent or CtrlLogoffEvent or CtrlShutdownEvent))
        {
            return false;
        }

        // Консоль закрывают или завершают процесс: сразу выходим, чтобы не
        // оставался висеть фоновый процесс и можно было запустить сервер снова.
        ExitProcess(0);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _invoker.Dispose();
        }

        base.Dispose(disposing);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler? handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("kernel32.dll")]
    private static extern void ExitProcess(uint uExitCode);

    private sealed class MessageWindow : Form
    {
        private readonly Action _showPanelRequested;
        private readonly Action _exitRequested;

        public MessageWindow(Action showPanelRequested, Action exitRequested)
        {
            _showPanelRequested = showPanelRequested;
            _exitRequested = exitRequested;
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
                m.Result = new IntPtr(1);
                return;
            }

            if (m.Msg == WmEndSession)
            {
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
