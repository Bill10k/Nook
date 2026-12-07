using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiveShelf;

internal enum DockThemeKind
{
    SmokedObsidian,
    TransparentGlass
}

// User preferences. Dock position and orientation stay in DockLayoutPersistence.
internal sealed record NookSettings
{
    public DockThemeKind Theme { get; init; } = DockThemeKind.SmokedObsidian;
    public double DockOpacity { get; init; } = 1.0;
    public double IconSize { get; init; } = 40;
    public double TileSpacing { get; init; } = 8;
    public double CornerRadius { get; init; } = 20;
    public double AccentIntensity { get; init; } = 1.0;
    public bool ShowBorder { get; init; } = true;
    public double ShadowIntensity { get; init; } = 0.5;
    public int HoverDelayMs { get; init; } = 1000;
    public int DismissDelayMs { get; init; } = 250;
    public bool PeekEnabled { get; init; } = true;
    public double PreviewScale { get; init; } = 1.0;

    internal NookSettings Sanitized()
    {
        var defaults = new NookSettings();
        static double Clamp(double value, double min, double max, double fallback) =>
            double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

        return this with
        {
            Theme = Enum.IsDefined(Theme) ? Theme : defaults.Theme,
            DockOpacity = Clamp(DockOpacity, 0.4, 1.0, defaults.DockOpacity),
            IconSize = Clamp(IconSize, 24, 56, defaults.IconSize),
            TileSpacing = Clamp(TileSpacing, 2, 16, defaults.TileSpacing),
            CornerRadius = Clamp(CornerRadius, 0, 32, defaults.CornerRadius),
            AccentIntensity = Clamp(AccentIntensity, 0, 1, defaults.AccentIntensity),
            ShadowIntensity = Clamp(ShadowIntensity, 0, 1, defaults.ShadowIntensity),
            HoverDelayMs = Math.Clamp(HoverDelayMs, 200, 3000),
            DismissDelayMs = Math.Clamp(DismissDelayMs, 100, 1500),
            PreviewScale = Clamp(PreviewScale, 0.75, 1.5, defaults.PreviewScale)
        };
    }
}

internal static class NookSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LiveShelf",
        "settings.json");

    // A missing, unreadable or corrupt file means defaults; out-of-range values are clamped.
    internal static NookSettings Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? (JsonSerializer.Deserialize<NookSettings>(File.ReadAllText(path), JsonOptions) ?? new()).Sanitized()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal static bool Save(NookSettings settings, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(settings.Sanitized(), JsonOptions));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
