using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Aict.Beta.Desktop;

internal static class WallpaperImage
{
    const int MaxEdge = 2560;
    const long MaxFileSize = 48L * 1024 * 1024;
    const long MaxPixels = 50_000_000;

    public static Task<BitmapSource> LoadAsync(string path) => Task.Run<BitmapSource>(() =>
    {
        // Probe the image through WIC before passing a bounded decode size to BitmapImage.
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFileSize) throw new InvalidDataException("图片超过 48 MB。");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            throw new InvalidDataException("图片尺寸超出支持范围。");
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = stream;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (width >= height && width > MaxEdge) bitmap.DecodePixelWidth = MaxEdge;
        if (height > width && height > MaxEdge) bitmap.DecodePixelHeight = MaxEdge;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    });

    public static bool IsLoadFailure(Exception error) => error is
        IOException or UnauthorizedAccessException or InvalidDataException or FormatException or
        ArgumentException or NotSupportedException or COMException or InvalidOperationException or System.Security.SecurityException;
}

// Only the wallpaper visual is blurred. Text, controls and tables stay on independent layers.
public sealed class WallpaperLayer : Grid
{
    readonly Border picture;
    readonly ImageBrush brush = new() { AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center };
    readonly BlurEffect blur = new() { RenderingBias = RenderingBias.Performance };

    public WallpaperLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;
        picture = new Border { Background = brush };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.Fant);
        Children.Add(picture);
        var tint = new Border();
        tint.SetResourceReference(Border.BackgroundProperty, "BackdropVeil");
        Children.Add(tint);
    }

    internal void Apply(BitmapSource? image, AppearanceSettings appearance, double blurScale = 1)
    {
        brush.ImageSource = image;
        Visibility = image is null || appearance.Opacity == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Visibility != Visibility.Visible)
        {
            picture.Effect = null;
            return;
        }

        brush.Stretch = appearance.Fit switch
        {
            WallpaperFit.Fit => Stretch.Uniform,
            WallpaperFit.Stretch => Stretch.Fill,
            WallpaperFit.Center => Stretch.None,
            _ => Stretch.UniformToFill
        };
        Opacity = appearance.Opacity / 100d;
        blur.Radius = appearance.Blur * blurScale;
        picture.Effect = blur.Radius > 0 ? blur : null;
    }
}
