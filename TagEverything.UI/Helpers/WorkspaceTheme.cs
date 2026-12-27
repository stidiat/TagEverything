using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;

namespace TagEverything.UI.Helpers;

internal static class WorkspaceTheme
{
    private static bool _dark;

    public static void Apply(bool dark)
    {
        if (_dark == dark) return;
        var resources = Application.Current.Resources.MergedDictionaries;
        var palette = resources.Single(d => d.Source?.OriginalString.EndsWith("Themes/Light.xaml", StringComparison.Ordinal) == true
            || d.Source?.OriginalString.EndsWith("Themes/Dark.xaml", StringComparison.Ordinal) == true);
        resources[resources.IndexOf(palette)] = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TagEverything;component/Themes/" + (dark ? "Dark" : "Light") + ".xaml")
        };
        var helper = new PaletteHelper();
        var theme = helper.GetTheme();
        theme.SetBaseTheme(dark ? BaseTheme.Dark : BaseTheme.Light);
        theme.SetPrimaryColor(((SolidColorBrush)Application.Current.FindResource("AccentBrush")).Color);
        helper.SetTheme(theme);
        _dark = dark;
        foreach (Window window in Application.Current.Windows) UpdateCaption(window);
    }

    public static void UpdateCaption(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        int enabled = _dark ? 1 : 0;
        // DWMWA_USE_IMMERSIVE_DARK_MODE uses attribute 19 on early Windows 10 releases.
        DwmSetWindowAttribute(handle, OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? 20 : 19, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
