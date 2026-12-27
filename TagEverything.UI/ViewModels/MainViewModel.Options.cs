using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TagEverything.Core.Services;
using TagEverything.UI.Views;

namespace TagEverything.UI.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] private bool _isDetailsOpen;
    [ObservableProperty] private bool _isDarkMode;

    partial void OnIsDarkModeChanged(bool value)
    {
        Helpers.WorkspaceTheme.Apply(value);
        App.Settings.Current.IsDarkMode = value;
    }

    [RelayCommand]
    private void ToggleDetails() => IsDetailsOpen = !IsDetailsOpen;

    [RelayCommand]
    private void ToggleTheme() => IsDarkMode = !IsDarkMode;

    public string SortLabel => SortField switch
    {
        FileSortField.Name => "文件名",
        FileSortField.Size => "大小",
        FileSortField.FileType => "文件类型",
        FileSortField.CreationTime => "创建时间",
        _ => "入库时间"
    };

    private FileSearchOptions _advancedFilters = new();
    private IReadOnlyList<string>? _extensionSnapshot;
    [ObservableProperty] private IReadOnlyList<string> _availableExtensions = new[] { "全部类型" };
    [ObservableProperty] private string _extensionFilter = "全部类型";
    [ObservableProperty] private string _minimumSizeMb = "";
    [ObservableProperty] private string _maximumSizeMb = "";
    [ObservableProperty] private DateTime? _createdFrom;
    [ObservableProperty] private DateTime? _createdThrough;
    [ObservableProperty] private string _filterError = "";
    [ObservableProperty] private int _untaggedCount;
    [ObservableProperty] private int _missingCount;
    public bool HasAdvancedFilters => (_advancedFilters with { OnlyMissing = false, OnlyUntagged = false }).HasFilters;
    public bool OnlyUntagged => _advancedFilters.OnlyUntagged;
    public bool OnlyMissing => _advancedFilters.OnlyMissing;

    private void SetFilters(FileSearchOptions filters)
    {
        _advancedFilters = filters;
        OnPropertyChanged(nameof(OnlyUntagged));
        OnPropertyChanged(nameof(OnlyMissing));
        OnPropertyChanged(nameof(HasAdvancedFilters));
        OnPropertyChanged(nameof(HasFilters));
    }

    [RelayCommand]
    private async Task ToggleUntaggedAsync()
    {
        SetFilters(_advancedFilters with { OnlyUntagged = !OnlyUntagged });
        CurrentPage = 1;
        await LoadFilesAsync();
    }

    [RelayCommand]
    private async Task ToggleMissingAsync()
    {
        SetFilters(_advancedFilters with { OnlyMissing = !OnlyMissing });
        CurrentPage = 1;
        await LoadFilesAsync();
    }

    private void UpdateAvailableExtensions(IReadOnlyList<string> extensions)
    {
        if (ReferenceEquals(_extensionSnapshot, extensions)) return;
        _extensionSnapshot = extensions;
        // Replacing ItemsSource can change an editable ComboBox's text; preserve the user's filter.
        var currentFilter = ExtensionFilter;
        AvailableExtensions = new[] { "全部类型" }
            .Concat(extensions.Select(e => e.Length == 0 ? "无扩展名" : e)).ToArray();
        ExtensionFilter = currentFilter;
    }

    [RelayCommand]
    private async Task ApplyAdvancedFiltersAsync()
    {
        if (!TrySize(MinimumSizeMb, out var minimum) || !TrySize(MaximumSizeMb, out var maximum))
        { FilterError = "大小请输入非负数，单位为 MB。"; return; }
        if (minimum > maximum || CreatedFrom?.Date > CreatedThrough?.Date)
        { FilterError = "范围起点不能大于终点。"; return; }
        var extension = ExtensionFilter.Trim();
        DateTime? before = CreatedThrough is DateTime through && through.Date < DateTime.MaxValue.Date ? through.Date.AddDays(1).ToUniversalTime() : null;
        SetFilters(new(extension is "" or "全部类型" ? null : extension == "无扩展名" ? "" : extension.TrimStart('.'),
            minimum, maximum, CreatedFrom?.Date.ToUniversalTime(), before, OnlyUntagged, OnlyMissing));
        FilterError = ""; CurrentPage = 1; await LoadFilesAsync();
    }
    private static bool TrySize(string text, out long? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var size) || size < 0 || size > long.MaxValue / 1048576m) return false;
        bytes = (long)(size * 1048576m); return true;
    }
    private void RestoreViewSettings()
    {
        var settings = App.Settings.Current; IsListView = settings.IsListView;
        IsDetailsOpen = settings.IsDetailsOpen;
        IsDarkMode = settings.IsDarkMode;
        SortField = Enum.IsDefined(settings.SortField) ? settings.SortField : FileSortField.AddedAt;
        SortDescending = settings.SortDescending;
    }
    partial void OnIsListViewChanged(bool value) => App.Settings.Current.IsListView = value;
    public void SaveViewSettings()
    {
        App.Settings.Current.IsDetailsOpen = IsDetailsOpen;
        App.Settings.Current.IsListView = IsListView; App.Settings.Current.SortField = SortField;
        App.Settings.Current.SortDescending = SortDescending; App.Settings.Save();
    }
    [RelayCommand(CanExecute = nameof(CanOpenSettings))]
    private async Task OpenTagManagerAsync()
    {
        var window = new TagManagerWindow { Owner = Application.Current.MainWindow }; window.ShowDialog();
        if (!window.Changed) return;
        var names = SearchTags.Select(window.ResolveFilterName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        SearchTags.Clear(); foreach (var name in names) SearchTags.Add(name);
        _loadedView = null; await LoadFilesAsync();
    }
}
