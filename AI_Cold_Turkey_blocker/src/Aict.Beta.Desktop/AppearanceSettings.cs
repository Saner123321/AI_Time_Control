using System.IO;
using System.Text.Json;
using Aict.Beta;

namespace Aict.Beta.Desktop;

internal enum ColorMode { System, Light, Dark }
internal enum WindowMaterial { Solid, Mica, Acrylic }
internal enum WallpaperFit { Fill, Fit, Stretch, Center }
internal enum WallpaperScope { WholeWindow, Workspace, Sidebar }

internal sealed record AppearanceSettings
{
    public ColorMode Theme { get; init; }
    public WindowMaterial Material { get; init; } = WindowMaterial.Mica;
    public string? WallpaperPath { get; init; }
    public WallpaperFit Fit { get; init; }
    public WallpaperScope Scope { get; init; }
    public int Opacity { get; init; } = 70;
    public int Blur { get; init; } = 8;
}

internal sealed class AppearanceStore(string path)
{
    public static string UserPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AICT", "appearance.json");

    // Use the same serializer as AtomicJsonFile.
    public AppearanceSettings Load()
    {
        try
        {
            if (!File.Exists(path)) return new();
            using var input = File.OpenRead(path);
            if (input.Length > 32 * 1024) return new();
            using var reader = new StreamReader(input);
            var value = Aict.Core.PolicyJson.Parse<AppearanceSettings>(reader.ReadToEnd());
            return value with
            {
                Theme = Enum.IsDefined(value.Theme) ? value.Theme : ColorMode.System,
                Material = Enum.IsDefined(value.Material) ? value.Material : WindowMaterial.Mica,
                Fit = Enum.IsDefined(value.Fit) ? value.Fit : WallpaperFit.Fill,
                Scope = Enum.IsDefined(value.Scope) ? value.Scope : WallpaperScope.WholeWindow,
                Opacity = Math.Clamp(value.Opacity, 0, 100),
                Blur = Math.Clamp(value.Blur, 0, 32),
                WallpaperPath = string.IsNullOrWhiteSpace(value.WallpaperPath) ? null : value.WallpaperPath
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new();
        }
    }

    public void Save(AppearanceSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicJsonFile.Save(path, settings);
    }
}
