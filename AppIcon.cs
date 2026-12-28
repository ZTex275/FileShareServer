using System.Drawing;
using System.Windows.Forms;

namespace FileShareServer;

/// <summary>
/// Значок приложения (тот же, что у вкладки браузера). Берётся из встроенного ресурса,
/// а если его не удалось загрузить — из значка exe или стандартной иконки Windows.
/// </summary>
internal static class AppIcon
{
    private const string ResourceName = "FileShareServer.app.ico";

    public static Icon LoadTray() => Load(SystemInformation.SmallIconSize);

    public static Icon LoadWindow() => Load(SystemInformation.IconSize);

    private static Icon Load(Size size)
    {
        try
        {
            using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is not null)
            {
                return new Icon(stream, size);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Попробуем взять значок из exe или стандартный.
        }

        try
        {
            var associated = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (associated is not null)
            {
                return associated;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Остаётся стандартная иконка.
        }

        return (Icon)SystemIcons.Application.Clone();
    }
}
