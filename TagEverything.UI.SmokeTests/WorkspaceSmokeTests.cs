using System.IO;
using System.Windows;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Controls;
using System.Windows.Media;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.UI;
using TagEverything.UI.Controls;
using TagEverything.UI.Helpers;
using TagEverything.UI.ViewModels;
using TagEverything.UI.Views;

internal static partial class Program
{
    private static void CheckWorkspaceAppearance(MainWindow main, MainViewModel vm, SettingsService settings, string root)
    {
        var switchView = (ViewModeSwitch)main.FindName("ViewSwitch");
        var list = (ListBox)main.FindName("FilesListBox");
        var grid = (DataGrid)main.FindName("FilesDataGrid");
        var inspector = (FileInspector)main.FindName("Inspector");
        var fileName = (TextBlock)inspector.FindName("FileName");
        var light = ((SolidColorBrush)main.Background).Color;
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--appearance-only") && args.Contains("--screenshots"))
            PrepareGallery(main, vm, root);

        void Click(string name)
        {
            var button = (Button)(main.FindName(name) ?? switchView.FindName(name));
            System.Windows.Automation.Provider.IInvokeProvider peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
            peer.Invoke();
            PumpUntil(() => !vm.IsLoading);
            main.UpdateLayout();
        }

        void CheckSortMenu(string field, string direction)
        {
            var menu = ((Button)main.FindName("SortButton")).ContextMenu;
            Click("SortButton");
            PumpUntil(() => menu.IsVisible);
            menu.UpdateLayout();
            var marked = menu.Items.OfType<MenuItem>().Where(item =>
                item.Template.FindName("CheckedDot", item) is Ellipse { IsVisible: true }).Select(item => (string)item.Tag);
            Require(marked.SequenceEqual([field, direction]), "Only the current sort field and direction have dots");
            Capture(menu, $"sort-{field}-{direction}");
            menu.IsOpen = false;
        }

        void CheckSelectedHover()
        {
            // Exercise the WPF mouse-over trigger without moving the user's pointer.
            var button = (Button)switchView.FindName(vm.IsListView ? "ListViewButton" : "CardViewButton");
            var key = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            var previous = button.GetValue(key.DependencyProperty);
            try
            {
                button.SetValue(key, true);
                button.UpdateLayout();
                var surface = (Border)button.Template.FindName("Surface", button);
                var overlay = (Border)button.Template.FindName("Overlay", button);
                var icon = (Control)button.Content;
                Require(overlay.Opacity is > 0 and < 0.2 && icon.IsVisible &&
                    surface.Background == button.FindResource("AccentBrush") && icon.Foreground == button.FindResource("OnAccentBrush"),
                    "Hover keeps the active segment and its icon visible");
                Capture(main, $"switch-{(vm.IsDarkMode ? "dark" : "light")}-{(vm.IsListView ? "list" : "card")}");
            }
            finally { button.SetValue(key, previous); }
        }

        Require(!inspector.IsVisible && !vm.IsDarkMode, "Start with a light workspace and collapsed details");
        CheckSelectedHover();
        CheckSortMenu("AddedAt", "Descending");
        list.SelectedItem = vm.Files[0];
        main.UpdateLayout();
        Capture(main, "workspace-light");
        Click("DetailsButton");
        Require(inspector.IsVisible && fileName.Text == vm.Files[0].OriginalName, "Card selection populates details");
        Click("ListViewButton");
        CheckSelectedHover();
        Require(vm.IsListView && grid.SelectedItem == vm.Files[0], "View switch keeps the inspected file");
        grid.SelectedItem = vm.Files[1];
        PumpUntil(() => fileName.Text == vm.Files[1].OriginalName);
        Capture(main, "workspace-list");
        Click("ThemeButton");
        CheckSelectedHover();
        Require(vm.IsDarkMode && ((SolidColorBrush)main.Background).Color != light && grid.SelectedItem == vm.Files[1],
            "Dark theme updates the live workspace without losing the selection");
        vm.SaveViewSettings();
        var saved = new SettingsService(Path.Combine(root, "test-settings")).Current;
        Require(saved.IsDetailsOpen && saved.IsDarkMode && saved.IsListView, "Appearance persists to settings");
        Capture(main, "workspace-dark-list");
        if (args.Contains("--appearance-only"))
        {
            var dialog = new SettingsWindow { Owner = main };
            dialog.Show();
            PumpUntil(() => dialog.IsLoaded);
            Require(((SolidColorBrush)dialog.Background).Color != light, "New dialogs use the active theme");
            Capture(dialog, "workspace-dark-settings");
            dialog.Close();
            var width = main.Width;
            main.Width = main.MinWidth;
            main.UpdateLayout();
            Capture(main, "workspace-narrow");
            main.Width = width;
        }
        grid.SelectedItems.Add(vm.Files[2]);
        main.UpdateLayout();
        Require(vm.SelectedFilesCount == 2 && !fileName.IsVisible, "Multiple selection hides single-file actions");
        grid.SelectedItems.Remove(vm.Files[2]);
        Click("CardViewButton");
        CheckSelectedHover();
        Require(vm.SelectedFile == vm.Files[1] && fileName.IsVisible, "Switching back restores details");
        Capture(main, "workspace-dark-details");
        Click("DetailsButton");
        Require(!inspector.IsVisible, "Inspector collapses independently of the theme");
        Capture(main, "workspace-dark");
        var sortMenu = ((Button)main.FindName("SortButton")).ContextMenu;
        void SelectSort(string key)
        {
            sortMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, key)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(() => !vm.IsLoading);
        }
        SelectSort("Name");
        SelectSort("Ascending");
        CheckSortMenu("Name", "Ascending");
        SelectSort("AddedAt");
        SelectSort("Descending");
        Click("ThemeButton");
        Require(!vm.IsDarkMode && ((SolidColorBrush)main.Background).Color == light, "Switching back restores light colors");
        list.UnselectAll();
        grid.UnselectAll();
        vm.SaveViewSettings();
        Console.WriteLine("PASS workspace: live theme, inspector, selection across views, multi-select and persistence.");
    }

    // Optional visual check in the isolated gallery run. Never touch the user's library.
    private static void PrepareGallery(MainWindow main, MainViewModel vm, string root)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web", "Wallpaper");
        if (!Directory.Exists(folder)) return;
        var images = Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories)
            .Where(path => new FileInfo(path).Length is > 100000 and < 2000000)
            .OrderBy(path => Path.GetFileName(path)).Where((_, i) => i % 2 == 0).Take(8).ToList();
        if (images.Count == 0) return;
        using var db = new LibraryDbContext(root);
        var files = db.Files.OrderByDescending(f => f.Id).Take(8).ToArray();
        var album = new Tag { Name = "旅行" };
        string[] labels = ["摄影", "风景", "壁纸", "自然", "灵感", "收藏"];
        var tags = labels.Select(name => new Tag { Name = name }).ToArray();
        for (var i = 0; i < files.Length; i++)
        {
            var file = files[i];
            file.RelativePath = file.SavedName = file.OriginalName = $"旅行随拍_{i + 1:00}.jpg";
            file.Thumbnail = File.ReadAllBytes(images[i % images.Count]);
            File.WriteAllBytes(Path.Combine(root, file.RelativePath), file.Thumbnail);
            file.Size = file.Thumbnail.Length;
            file.Hash = $"sample-{i}";
            file.Tags.Add(album);
            file.Tags.Add(tags[i % tags.Length]);
        }
        db.SaveChanges();
        main.Width = 1320;
        main.Height = 830;
        vm.SearchTags.Add(album.Name);
        Reload(vm);
        PumpUntil(() => Descendants<FilePreview>(main).Count(p => p.IsVisible && Descendants<Image>(p).Any(i => i.Source != null)) >= 4);
    }
}
