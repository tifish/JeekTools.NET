using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace JeekTools.Agents.Avalonia;

/// <summary>
/// Provides theme-aware fallback brushes for semantic resource keys used by
/// <see cref="AcpChatView"/> and <see cref="AgentConfigView"/> when a host application
/// does not define them in its own <c>App.axaml</c>. Host-defined resources always win.
/// </summary>
internal static class AgentThemeDefaults
{
    private static readonly (string Key, string DarkHex, string LightHex)[] Palette =
    [
        ("SurfaceAltBrush", "#FF16181C", "#FFF6F8FB"),
        ("SurfaceBrush", "#FF1F232A", "#FFFFFFFF"),
        ("SubtleSurfaceBrush", "#FF262B34", "#FFEFF3F8"),
        ("BorderBrushSoft", "#FF323844", "#FFD5DCE6"),
        ("TextMutedBrush", "#FF9DA5B4", "#FF5B6472"),
        ("AccentBrush", "#FF4CC2FF", "#FF0067C0"),
        ("SuccessBrush", "#FF34D399", "#FF16A34A"),
        ("WarningBrush", "#FFF59E0B", "#FFD97706"),
        ("DangerBrush", "#FFEF4444", "#FFDC2626"),
        ("DangerSoftBrush", "#24EF4444", "#1ADC2626"),
    ];

    public static void EnsureFallbacks(Control control)
    {
        var app = Application.Current;
        var darkDict = new ResourceDictionary();
        var lightDict = new ResourceDictionary();
        var addedAny = false;

        foreach (var (key, darkHex, lightHex) in Palette)
        {
            if (app != null && HasResource(app, key))
                continue;

            darkDict[key] = new SolidColorBrush(Color.Parse(darkHex));
            lightDict[key] = new SolidColorBrush(Color.Parse(lightHex));
            addedAny = true;
        }

        if (!addedAny)
            return;

        var fallback = new ResourceDictionary();
        fallback.ThemeDictionaries[ThemeVariant.Dark] = darkDict;
        fallback.ThemeDictionaries[ThemeVariant.Light] = lightDict;
        control.Resources.MergedDictionaries.Add(fallback);
    }

    private static bool HasResource(Application app, string key) =>
        app.TryFindResource(key, ThemeVariant.Dark, out _)
        || app.TryFindResource(key, ThemeVariant.Light, out _);
}
