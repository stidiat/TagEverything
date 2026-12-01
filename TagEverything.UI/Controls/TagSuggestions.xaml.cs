using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Services;

namespace TagEverything.UI.Controls;

public partial class TagSuggestions : UserControl
{
    private TextBox? _input;
    private Window? _owner;
    private Func<string, bool> _isUnavailable = _ => false;
    private Action<string>? _addTag;
    private IReadOnlyList<TagCount> _tags = [];
    private CancellationTokenSource? _loading;

    public TagSuggestions() => InitializeComponent();

    public void Attach(TextBox input, Func<string, bool> isUnavailable, Action<string> addTag)
    {
        _input = input;
        _isUnavailable = isUnavailable;
        _addTag = addTag;
        SuggestionsPopup.PlacementTarget = input;
        input.TextChanged += (_, _) => Refresh();
        input.GotKeyboardFocus += (_, _) => Refresh();
        input.PreviewMouseLeftButtonUp += (_, _) => Refresh();
        input.LostKeyboardFocus += Control_LostKeyboardFocus;
        input.PreviewKeyDown += Input_PreviewKeyDown;
        input.SizeChanged += (_, _) => SuggestionsPopup.Width = input.ActualWidth;
    }

    private async void Control_Loaded(object sender, RoutedEventArgs e)
    {
        _owner = Window.GetWindow(this);
        if (_owner != null)
        {
            _owner.Deactivated += Owner_Deactivated;
            _owner.PreviewMouseDown += Owner_PreviewMouseDown;
        }
        var loading = _loading = new CancellationTokenSource();
        try
        {
            _tags = await App.ServiceProvider.GetRequiredService<TagSummaryService>()
                .ReadAsync(App.Settings.Current.LibraryPath, loading.Token);
            Refresh();
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLog.Default.Write("edit-tag-suggestions", App.Settings.Current.LibraryPath, ex); }
    }

    public void Refresh()
    {
        if (_input == null || !IsLoaded) return;
        var query = _input.Text.Trim();
        SuggestionsList.ItemsSource = _tags.Where(t => !_isUnavailable(t.Name)
            && t.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(t => t.Name).ToArray();
        SuggestionsPopup.Width = _input.ActualWidth;
        SuggestionsPopup.IsOpen = (_input.IsKeyboardFocusWithin || SuggestionsList.IsKeyboardFocusWithin)
            && SuggestionsList.Items.Count > 0;
    }

    private void Suggestion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string tag }) Choose(tag);
    }

    private void Choose(string tag)
    {
        if (_isUnavailable(tag)) return;
        _addTag?.Invoke(tag);
        _input!.Clear();
        _input.Focus();
        Refresh();
    }

    private void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SuggestionsPopup.IsOpen)
        {
            SuggestionsPopup.IsOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Down && SuggestionsPopup.IsOpen)
        {
            SuggestionsList.SelectedIndex = 0;
            SuggestionsList.UpdateLayout();
            (SuggestionsList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
    }

    private void Suggestions_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SuggestionsList.SelectedItem is string tag)
        {
            Choose(tag);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _input!.Focus();
            SuggestionsPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void Control_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_input?.IsKeyboardFocusWithin != true && !SuggestionsList.IsKeyboardFocusWithin)
                SuggestionsPopup.IsOpen = false;
        }));

    private void Owner_Deactivated(object? sender, EventArgs e) => SuggestionsPopup.IsOpen = false;

    private void Owner_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_input?.IsMouseOver != true && !SuggestionsList.IsMouseOver) SuggestionsPopup.IsOpen = false;
    }

    private void Control_Unloaded(object sender, RoutedEventArgs e)
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
        SuggestionsPopup.IsOpen = false;
        if (_owner == null) return;
        _owner.Deactivated -= Owner_Deactivated;
        _owner.PreviewMouseDown -= Owner_PreviewMouseDown;
        _owner = null;
    }
}
