using System.Reflection;
using System.Text;

namespace FileShareServer;

/// <summary>Встроенные HTML-страницы веб-интерфейса.</summary>
public static class UiPage
{
    private const string ResourceName = "FileShareServer.Web.index.html";
    private const string AdminResourceName = "FileShareServer.Web.admin.html";

    public static string Html { get; } = LoadHtml(ResourceName);

    public static string AdminHtml { get; } = LoadHtml(AdminResourceName);

    private static string LoadHtml(string resourceName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"В сборке нет встроенного ресурса «{resourceName}».");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
