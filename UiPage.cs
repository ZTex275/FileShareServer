using System.Reflection;
using System.Text;

namespace FileShareServer;

/// <summary>Встроенная HTML-страница веб-интерфейса.</summary>
public static class UiPage
{
    private const string ResourceName = "FileShareServer.Web.index.html";

    public static string Html { get; } = LoadHtml();

    private static string LoadHtml()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"В сборке нет встроенного ресурса «{ResourceName}».");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
