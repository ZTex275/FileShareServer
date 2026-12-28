using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace FileShareServer;

/// <summary>
/// Фоновый режим без окна: сервер работает, значок в области уведомлений позволяет
/// снова открыть локальную веб-панель или остановить сервер.
/// </summary>
public sealed class WebTrayContext : ApplicationContext
{
    private readonly ShareServer _server;
    private readonly string _url;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _icon;
    private readonly Form _invoker;
    private int _exitRequested;

    public WebTrayContext(ShareServer server, string url)
    {
        _server = server;
        _url = url;
        _icon = LoadIcon();

        // Скрытая форма создаёт оконный хэндл на UI-потоке, через который можно
        // безопасно вызвать остановку сервера из HTTP-потока или меню значка.
        _invoker = new Form
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
        };
        _ = _invoker.Handle;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть панель управления", null, (_, _) => OpenPanel());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Остановить сервер и выйти", null, (_, _) => RequestExit());

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "FileShareServer — сервер запущен",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _notifyIcon.DoubleClick += (_, _) => OpenPanel();
    }

    public void OpenPanel()
    {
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
            _notifyIcon.Visible = false;
            try
            {
                await _server.DisposeAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }
        finally
        {
            _notifyIcon.Dispose();
            _icon.Dispose();
            ExitThread();
        }
    }

    private static Icon LoadIcon()
    {
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.Security.SecurityException)
        {
            return SystemIcons.Application;
        }
    }
}
