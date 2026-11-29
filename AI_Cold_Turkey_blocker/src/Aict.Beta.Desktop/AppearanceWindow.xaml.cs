using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Aict.Beta.Desktop;

public partial class AppearanceWindow : Window
{
    readonly AppearanceController appearance;
    string? imagePath;
    BitmapSource? image;
    bool initialized, updating, closed;

    internal AppearanceWindow(AppearanceController appearance)
    {
        this.appearance = appearance;
        InitializeComponent();
        appearance.Attach(this);
        appearance.Changed += RenderPreview;
        WriteControls(appearance.Current, appearance.Image);
        initialized = true;
        RenderPreview();
        Closed += (_, _) =>
        {
            closed = true;
            appearance.Changed -= RenderPreview;
            appearance.RestoreSaved();
        };
    }

    void WriteControls(AppearanceSettings settings, BitmapSource? bitmap)
    {
        updating = true;
        ThemeChoice.SelectedIndex = (int)settings.Theme;
        MaterialChoice.SelectedIndex = (int)settings.Material;
        FitChoice.SelectedIndex = (int)settings.Fit;
        ScopeChoice.SelectedIndex = (int)settings.Scope;
        ImageOpacity.Value = settings.Opacity;
        ImageBlur.Value = settings.Blur;
        imagePath = settings.WallpaperPath;
        image = bitmap;
        updating = false;
    }

    void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAppearance();
    void SliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateAppearance();

    void UpdateAppearance()
    {
        if (!initialized || updating) return;
        appearance.Preview(new AppearanceSettings
        {
            Theme = (ColorMode)ThemeChoice.SelectedIndex,
            Material = (WindowMaterial)MaterialChoice.SelectedIndex,
            WallpaperPath = imagePath,
            Fit = (WallpaperFit)FitChoice.SelectedIndex,
            Scope = (WallpaperScope)ScopeChoice.SelectedIndex,
            Opacity = (int)ImageOpacity.Value,
            Blur = (int)ImageBlur.Value
        }, image);
    }

    void RenderPreview()
    {
        var settings = appearance.Current;
        var visible = appearance.HighContrast ? null : image;
        WholePreview.Apply(settings.Scope == WallpaperScope.WholeWindow ? visible : null, settings);
        WorkspacePreview.Apply(settings.Scope == WallpaperScope.Workspace ? visible : null, settings);
        SidebarPreview.Apply(settings.Scope == WallpaperScope.Sidebar ? visible : null, settings);
        ImageLabel.Text = imagePath is null ? "未选择图片" : Path.GetFileName(imagePath) + (image is null ? "（无法读取）" : "");
        ImageLabel.ToolTip = imagePath;
        ClearButton.Visibility = imagePath is null ? Visibility.Collapsed : Visibility.Visible;
        WallpaperOptions.IsEnabled = image is not null;
        PreviewHint.Text = appearance.HighContrast ? "Windows 对比度主题已开启，壁纸与材质暂时隐藏。"
            : settings.Material != appearance.EffectiveMaterial ? "当前 Windows 使用纯色窗体材质。壁纸仍会同步到主窗口。"
            : "调整会同步显示在主窗口中。";
    }

    async void ChooseImage(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "选择本地壁纸",
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.gif;*.webp|所有文件|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == true) await SelectWallpaperAsync(picker.FileName);
    }

    internal async Task SelectWallpaperAsync(string path)
    {
        ChooseButton.IsEnabled = ClearButton.IsEnabled = SaveButton.IsEnabled = ResetButton.IsEnabled = false;
        ShowStatus("");
        try
        {
            var bitmap = await WallpaperImage.LoadAsync(path);
            if (closed) return;
            imagePath = path;
            image = bitmap;
            UpdateAppearance();
        }
        catch (Exception error) when (WallpaperImage.IsLoadFailure(error))
        {
            if (!closed) ShowStatus(error is InvalidDataException ? error.Message : "无法打开这张图片，请选择可读取的图片文件。");
        }
        finally
        {
            if (!closed) ChooseButton.IsEnabled = ClearButton.IsEnabled = SaveButton.IsEnabled = ResetButton.IsEnabled = true;
        }
    }

    void ClearImage(object sender, RoutedEventArgs e)
    {
        imagePath = null;
        image = null;
        ShowStatus("");
        UpdateAppearance();
    }

    void Reset(object sender, RoutedEventArgs e)
    {
        WriteControls(new(), null);
        ShowStatus("");
        UpdateAppearance();
    }

    void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            appearance.SavePreview();
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus("无法保存外观设置。请检查本地用户资料夹的写入权限后重试。");
        }
    }

    void ShowStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
