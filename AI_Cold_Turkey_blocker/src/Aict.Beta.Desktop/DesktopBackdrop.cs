using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Aict.Beta.Desktop;

internal static class DesktopBackdrop
{
    const int ImmersiveDarkMode = 20;
    const int CornerPreference = 33;
    const int CaptionColor = 35;
    const int TextColor = 36;
    const int SystemBackdropType = 38;
    const int NoBackdrop = 1;
    const int MainWindowBackdrop = 2;
    const int TransientWindowBackdrop = 3;

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    public static void Apply(Window window, HwndSource source, WindowMaterial material, bool dark, bool highContrast)
    {
        if (source.CompositionTarget is not { } target) return;
        IntPtr hwnd = source.Handle;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            Set(hwnd, ImmersiveDarkMode, dark && !highContrast ? 1 : 0);
            Set(hwnd, CornerPreference, highContrast ? 0 : 2);
            Set(hwnd, TextColor, !highContrast && window.TryFindResource("Ink") is SolidColorBrush ink
                ? ColorRef(ink.Color) : -1);
        }

        var backdrop = material switch
        {
            WindowMaterial.Mica => MainWindowBackdrop,
            WindowMaterial.Acrylic => TransientWindowBackdrop,
            _ => NoBackdrop
        };
        bool transparent = false;
        if (IsSupported)
        {
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            transparent = backdrop != NoBackdrop
                && Set(hwnd, SystemBackdropType, backdrop) >= 0
                && DwmExtendFrameIntoClientArea(hwnd, in margins) >= 0;
            if (!transparent)
            {
                margins = default;
                DwmExtendFrameIntoClientArea(hwnd, in margins);
                Set(hwnd, SystemBackdropType, NoBackdrop);
            }
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            Set(hwnd, CaptionColor, !transparent && !highContrast &&
                window.TryFindResource("Canvas") is SolidColorBrush canvas ? ColorRef(canvas.Color) : -1);

        target.BackgroundColor = transparent ? Colors.Transparent : Colors.Black;
        window.SetResourceReference(Window.BackgroundProperty, transparent ? "BackdropVeil" : "Canvas");
    }

    static int ColorRef(Color color) => color.R | color.G << 8 | color.B << 16;
    static int Set(IntPtr hwnd, int attribute, int value) => DwmSetWindowAttribute(hwnd, attribute, in value, sizeof(int));

    [StructLayout(LayoutKind.Sequential)]
    struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, in int value, int size);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, in Margins margins);
}
