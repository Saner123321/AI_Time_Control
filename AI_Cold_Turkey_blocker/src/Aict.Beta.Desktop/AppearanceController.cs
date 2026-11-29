using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Aict.Beta.Desktop;

internal sealed class AppearanceController : IDisposable
{
    const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    readonly Application app;
    readonly AppearanceStore store;
    AppearanceSettings saved;
    BitmapSource? savedImage;
    (bool Dark, bool HighContrast)? palette;
    (WindowMaterial Material, bool Dark, bool HighContrast)? frame;
    bool systemDark, transparency;
    bool disposed;

    public AppearanceController(Application app, AppearanceStore store)
    {
        this.app = app;
        this.store = store;
        saved = Current = store.Load();
        SystemEvents.UserPreferenceChanged += UserPreferenceChanged;
        SystemParameters.StaticPropertyChanged += SystemParametersChanged;
        ReadSystemAppearance();
        Ready = RestoreWallpaper();
    }

    public static AppearanceController? Instance => (Application.Current as App)?.Appearance;
    public AppearanceSettings Current { get; private set; }
    public BitmapSource? Image { get; private set; }
    public bool HighContrast => palette?.HighContrast == true;
    public WindowMaterial EffectiveMaterial => frame?.Material ?? WindowMaterial.Solid;
    public Task Ready { get; }
    public event Action? Changed;
    event Action? FrameChanged;

    async Task RestoreWallpaper()
    {
        if (saved.WallpaperPath is not { } path) return;
        try { savedImage = await WallpaperImage.LoadAsync(path); }
        catch (Exception error) when (WallpaperImage.IsLoadFailure(error)) { }
        if (!disposed) Preview(saved, savedImage);
    }

    public void Preview(AppearanceSettings settings, BitmapSource? image)
    {
        Current = settings;
        Image = image;
        Apply();
    }

    public void SavePreview()
    {
        store.Save(Current);
        saved = Current;
        savedImage = Image;
    }

    public void RestoreSaved() => Preview(saved, savedImage);

    public void Attach(Window window)
    {
        void UpdateFrame()
        {
            if (PresentationSource.FromVisual(window) is HwndSource source && frame is { } state)
                DesktopBackdrop.Apply(window, source, state.Material, state.Dark, state.HighContrast);
        }
        window.SourceInitialized += (_, _) => UpdateFrame();
        FrameChanged += UpdateFrame;
        window.Closed += (_, _) => FrameChanged -= UpdateFrame;
        UpdateFrame();
    }

    void Apply()
    {
        bool dark = Current.Theme == ColorMode.Dark || Current.Theme == ColorMode.System && systemDark;
        bool highContrast = SystemParameters.HighContrast;
        if (palette != (dark, highContrast))
        {
            palette = (dark, highContrast);
            // WPF owns the Fluent control templates; this class owns window materials.
#pragma warning disable WPF0001
            app.ThemeMode = highContrast ? ThemeMode.System : dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
            var name = highContrast ? "Contrast" : dark ? "Dark" : "Light";
            var colors = new ResourceDictionary { Source = new($"Themes/{name}.xaml", UriKind.Relative) };
            foreach (var key in colors.Keys) app.Resources[key] = colors[key];
        }

        var material = !highContrast && DesktopBackdrop.IsSupported && transparency
            ? Current.Material : WindowMaterial.Solid;
        var nextFrame = (material, dark, highContrast);
        if (frame != nextFrame)
        {
            frame = nextFrame;
            FrameChanged?.Invoke();
        }
        Changed?.Invoke();
    }

    static int ReadPersonalize(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Personalize);
            return key?.GetValue(name) is int value ? value : 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return 1;
        }
    }

    void UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => RefreshSystemAppearance();
    void SystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) RefreshSystemAppearance();
    }

    void ReadSystemAppearance()
    {
        systemDark = ReadPersonalize("AppsUseLightTheme") == 0;
        transparency = ReadPersonalize("EnableTransparency") != 0;
        Apply();
    }

    void RefreshSystemAppearance() => app.Dispatcher.BeginInvoke(() => { if (!disposed) ReadSystemAppearance(); });

    public void Dispose()
    {
        disposed = true;
        SystemEvents.UserPreferenceChanged -= UserPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= SystemParametersChanged;
    }
}
