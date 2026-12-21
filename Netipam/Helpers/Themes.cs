namespace Netipam.Helpers;

/// <summary>
/// Theme names that can be stored in AppSettings.ThemeName. These are the names the retired Blazor UI
/// offered, kept so existing settings and backups stay valid.
/// </summary>
public static class Themes
{
    public sealed record ThemeOption(string Name, string DisplayName);

    private static readonly IReadOnlyList<ThemeOption> Options = new ThemeOption[]
    {
        new("Default", "Default"),
        new("Graphite", "Graphite"),
        new("Harbor", "Harbor"),
        new("HighContrast", "HighContrast"),
        new("Saffron", "Saffron"),
    };

    public static IReadOnlyList<ThemeOption> GetThemeOptions() => Options;

    public static string NormalizeThemeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Default";
        var match = Options.FirstOrDefault(o => o.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        return match?.Name ?? "Default";
    }
}
