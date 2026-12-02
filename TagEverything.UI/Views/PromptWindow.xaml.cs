using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;

namespace TagEverything.UI.Views;

internal partial class PromptWindow : Window
{
    private enum Tone { Information, Warning, Error, Delete }

    private PromptWindow(string message, string title, Tone tone, string? confirmLabel)
    {
        InitializeComponent();
        Title = Heading.Text = title;
        MessageText.Text = message;

        var (icon, foreground, background) = tone switch
        {
            Tone.Warning => (PackIconKind.AlertOutline, "WarningBrush", "WarningSurfaceBrush"),
            Tone.Error => (PackIconKind.AlertCircleOutline, "DangerBrush", "DangerSurfaceBrush"),
            Tone.Delete => (PackIconKind.DeleteOutline, "DangerBrush", "DangerSurfaceBrush"),
            _ => (PackIconKind.InformationOutline, "AccentBrush", "AccentSurfaceBrush")
        };
        PromptIcon.Kind = icon;
        PromptIcon.Foreground = (Brush)FindResource(foreground);
        IconBadge.Background = (Brush)FindResource(background);

        var confirmation = confirmLabel != null;
        CancelButton.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsDefault = confirmation;
        ActionButton.IsDefault = !confirmation;
        if (confirmation)
        {
            ActionButton.Style = (Style)FindResource(tone == Tone.Delete ? "DangerButton" : "PrimaryButton");
            ActionButton.Content = confirmLabel;
        }
    }

    public static void ShowInfo(string message, string title = "提示", Window? owner = null) =>
        ShowPrompt(message, title, Tone.Information, owner);

    public static void ShowWarning(string message, string title, Window? owner = null) =>
        ShowPrompt(message, title, Tone.Warning, owner);

    public static void ShowError(string message, string title, Window? owner = null) =>
        ShowPrompt(message, title, Tone.Error, owner);

    public static bool ConfirmDelete(string message, string title, string confirmLabel, Window? owner = null) =>
        ShowPrompt(message, title, Tone.Delete, owner, confirmLabel);

    public static bool Confirm(string message, string title, string confirmLabel, Window? owner = null) =>
        ShowPrompt(message, title, Tone.Information, owner, confirmLabel);

    private static bool ShowPrompt(string message, string title, Tone tone, Window? owner = null, string? confirmLabel = null)
    {
        if (tone is Tone.Error or Tone.Warning) System.Diagnostics.Trace.TraceWarning($"{title}: {message}");
        var app = Application.Current;
        owner ??= app.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? app.MainWindow;
        var prompt = new PromptWindow(message, title, tone, confirmLabel);
        if (owner?.IsVisible == true)
        {
            prompt.Owner = owner;
            prompt.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            prompt.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return prompt.ShowDialog() == true;
    }

    private void Window_ContentRendered(object? sender, EventArgs e) =>
        (CancelButton.IsDefault ? CancelButton : ActionButton).Focus();

    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Dismiss_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Title_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
}
