using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using TagEverything.UI.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ImageMagick;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;
using TagEverything.UI;
using TagEverything.UI.ViewModels;
using TagEverything.UI.Views;

internal static partial class Program
{
    private static void CheckLibraryDuplicates(MainWindow main, MainViewModel vm, string root)
    {
        using var red = new MagickImage(MagickColors.Red, 80, 60);
        using var blue = new MagickImage(MagickColors.Blue, 120, 90);
        var bytes = red.ToByteArray(MagickFormat.Png);
        var other = blue.ToByteArray(MagickFormat.Png);
        var seed = Task.Run(async () =>
        {
            var records = new List<FileRecord>();
            for (var i = 0; i < 4; i++)
            {
                var path = Path.Combine(root, $"duplicate-{i}.png");
                await File.WriteAllBytesAsync(path, i == 3 ? other : bytes);
                records.Add(await new LibraryOperationsService().ImportAsync(root, new FileImportContext
                {
                    FilePath = path, RegisterInPlace = true, Size = new FileInfo(path).Length,
                    FileHash = await new HashService().CalculateSha256Async(path),
                    PHash = i == 3 ? 0xf1UL : 0xf0UL, Thumbnail = i == 3 ? other : bytes,
                    MetadataJson = "{\"Resolution\":\"80x60\"}",
                    CreationTime = File.GetCreationTimeUtc(path), LastWriteTime = File.GetLastWriteTimeUtc(path)
                }, ["duplicate-smoke", $"duplicate-tag-{i}"]));
            }
            return records;
        });
        PumpUntil(() => seed.IsCompleted); seed.GetAwaiter().GetResult();
        var threshold = App.Settings.Current.SimilarityThreshold;
        App.Settings.Current.SimilarityThreshold = 1;
        var window = new LibraryDuplicatesWindow { Owner = main };
        try
        {
            window.Show();
            var groups = (ListBox)window.FindName("GroupList");
            var files = (ListBox)window.FindName("FileList");
            var table = (DataGrid)window.FindName("FileTable");
            var switchView = (ViewModeSwitch)window.FindName("ViewSwitch");
            void SelectView(bool list)
            {
                var button = (Button)switchView.FindName(list ? "ListViewButton" : "CardViewButton");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Require(switchView.IsListView == list && table.IsVisible == list && files.IsVisible != list,
                    "Duplicate view follows the selected segment");
            }
            var scan = (Button)window.FindName("ScanButton");
            var filter = (ComboBox)window.FindName("KindFilter");
            var recycle = (Button)window.FindName("RecycleButton");
            var merge = (Button)window.FindName("MergeButton");
            var dismiss = (Button)window.FindName("DismissButton");
            bool HasFilledTag(DependencyObject view) => Descendants<Border>(view).Any(border =>
                border.DataContext is Tag { Name: "duplicate-tag-2" } &&
                border.Background is SolidColorBrush fill && fill.Color != Colors.Transparent &&
                border.BorderBrush is SolidColorBrush edge && edge.Color == fill.Color && border.CornerRadius.TopLeft > 0 &&
                border.Child is TextBlock { Foreground: SolidColorBrush text } && text.Color == Colors.White);

            void Confirm(Button button, string label)
            {
                string? actualLabel = null;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
                timer.Tick += (_, _) =>
                {
                    var prompt = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Title == "确认整理文件");
                    if (prompt == null) return;
                    timer.Stop();
                    var confirm = (Button)prompt.FindName("ActionButton");
                    actualLabel = confirm.Content?.ToString();
                    confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                timer.Start();
                try { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                finally { timer.Stop(); }
                Require(actualLabel == label, "The confirmation describes the chosen recycle action");
            }
            PumpUntil(() => scan.IsEnabled && groups.Items.Count == 3);
            Require(!recycle.IsEnabled && !merge.IsEnabled && !dismiss.IsEnabled, "Duplicate organization never preselects files for deletion");
            Require(files.Items.Count == 205, "Whole-library scan includes the full catalog beyond its first page");
            window.UpdateLayout();
            Require(switchView.IsListView && table.IsVisible && !files.IsVisible && table.Items.Count == 205, "Duplicate organization opens in list view");
            Require(Descendants<DataGridRow>(table).Count() is > 0 and < 40, "Duplicate table virtualizes large groups");
            var originalGroup = groups.SelectedItem;
            var listCheck = Descendants<CheckBox>(table).First(c => c.DataContext is DuplicateFileView);
            var selectedItem = (DuplicateFileView)listCheck.DataContext;
            ((IToggleProvider)new CheckBoxAutomationPeer(listCheck).GetPattern(PatternInterface.Toggle)!).Toggle();
            Require(listCheck.IsChecked == true && selectedItem.Record.IsSelected && recycle.IsEnabled,
                $"List checks update the file and its actions (check: {listCheck.IsChecked}, record: {selectedItem.Record.IsSelected}, recycle: {recycle.IsEnabled})");
            SelectView(false);
            SelectView(false);
            Require(files.IsVisible && !table.IsVisible && ReferenceEquals(groups.SelectedItem, originalGroup),
                "Switching to cards preserves the active group");
            PumpUntil(() => Descendants<CheckBox>(files).Any(c => ReferenceEquals(c.DataContext, selectedItem) && c.IsChecked == true));
            Require(Descendants<CheckBox>(files).Count() < 10, "Duplicate comparison cards are virtualized for large groups");
            SelectView(true);
            Require(table.IsVisible && !files.IsVisible && selectedItem.Record.IsSelected && recycle.IsEnabled,
                "Switching back to the list preserves file checks and available actions");
            SelectView(false);
            filter.SelectedIndex = 2;
            Require(groups.Items.Count == 1 && files.Items.Count == 4 && !merge.IsVisible, "Visual group includes exact copies and similar content with plain recycling");
            window.UpdateLayout();
            PumpUntil(() => Descendants<CheckBox>(files).Count() >= 2);
            var checks = Descendants<CheckBox>(files).ToList();
            checks[0].IsChecked = true;
            PumpUntil(() => recycle.IsEnabled);
            Require(!dismiss.IsEnabled, "Feedback requires exactly two distinct hashes");
            var first = ((DuplicateFileView)checks[0].DataContext).Record;
            var otherItem = files.Items.Cast<DuplicateFileView>().Single(f => f.Record.Hash != first.Hash);
            files.ScrollIntoView(otherItem); window.UpdateLayout();
            PumpUntil(() => Descendants<CheckBox>(files).Any(c => ((DuplicateFileView)c.DataContext).Record.Id == otherItem.Record.Id));
            Descendants<CheckBox>(files).Single(c => ((DuplicateFileView)c.DataContext).Record.Id == otherItem.Record.Id).IsChecked = true;
            PumpUntil(() => dismiss.IsEnabled);
            Capture(window, "library-duplicates");
            dismiss.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => scan.IsEnabled && groups.Items.Count == 0);
            filter.SelectedIndex = 1;
            Require(groups.Items.Count == 2, "Dismissing visual feedback preserves SHA-256 groups");
            groups.SelectedItem = groups.Items.Cast<LibraryDuplicateGroup>().Single(g => g.Files.Count == 3);
            var plainCopy = files.Items.Cast<DuplicateFileView>().Single(v => v.Record.OriginalName == "duplicate-2.png");
            files.ScrollIntoView(plainCopy);
            window.UpdateLayout();
            PumpUntil(() => Descendants<CheckBox>(files).Any(c => ReferenceEquals(c.DataContext, plainCopy)));
            Descendants<CheckBox>(files).Single(c => ReferenceEquals(c.DataContext, plainCopy)).IsChecked = true;
            PumpUntil(() => recycle.IsEnabled && merge.IsEnabled);
            Require(HasFilledTag(files), "Comparison cards show filled, rounded tags with white text");
            Capture(window, "library-duplicates-recycle-options");
            SelectView(true);
            PumpUntil(() => Descendants<CheckBox>(table).Any(c => ReferenceEquals(c.DataContext, plainCopy) && c.IsChecked == true));
            Require(HasFilledTag(table), "List view uses the same filled tag style");
            if (Environment.GetCommandLineArgs().Contains("--screenshots"))
            {
                var transition = System.Diagnostics.Stopwatch.StartNew();
                PumpUntil(() => transition.ElapsedMilliseconds >= 350);
                Capture(window, "library-duplicates-list");
            }
            Confirm(recycle, "仅回收副本");
            PumpUntil(() => window.Changed && scan.IsEnabled && groups.Items.Cast<LibraryDuplicateGroup>().Any(g => g.Files.Count == 2));
            using (var db = new LibraryDbContext(root))
            {
                Require(!db.Files.Any(f => f.Id == plainCopy.Record.Id), "Plain recycling removes the selected exact copy");
                Require(!db.Files.Any(f => f.Tags.Any(t => t.Name == "duplicate-tag-2")), "Plain recycling does not transfer a copy's tags");
            }
            groups.SelectedItem = groups.Items.Cast<LibraryDuplicateGroup>().Single(g => g.Files.Count == 2);
            window.UpdateLayout();
            PumpUntil(() => Descendants<CheckBox>(table).Count(c => c.DataContext is DuplicateFileView) == 2);
            var pair = Descendants<CheckBox>(table).Where(c => c.DataContext is DuplicateFileView).ToList();
            pair[0].IsChecked = true; pair[1].IsChecked = true;
            Require(!recycle.IsEnabled && !merge.IsEnabled, "At least one file must remain in a group");
            pair[1].IsChecked = false;
            PumpUntil(() => merge.IsEnabled);
            var keeper = (FileRecord)((ComboBox)window.FindName("KeeperFile")).SelectedItem;
            Require(keeper.Id == ((DuplicateFileView)pair[1].DataContext).Record.Id, "Only unselected exact copies can receive tags");
            Confirm(merge, "合并并移入回收站");
            PumpUntil(() => window.Changed && scan.IsEnabled && groups.Items.Count == 1);
            using (var db = new LibraryDbContext(root))
            {
                Require(db.Files.Count(f => f.OriginalName.StartsWith("duplicate-")) == 2, "Organization removes only the selected copy");
                var tags = db.Files.Include(f => f.Tags).Single(f => f.Id == keeper.Id).Tags.Select(t => t.Name).ToHashSet();
                Require(tags.SetEquals(["duplicate-smoke", "duplicate-tag-0", "duplicate-tag-1"]), "Exact duplicate cleanup combines the labels on the keeper");
            }
            var recycled = new LibraryOperationsService().ListDeletedFilesPageAsync(root);
            PumpUntil(() => recycled.IsCompleted);
            Require(recycled.Result.TotalFiles == 2, "Both recycling actions place files in the existing recycle bin");
            var plainEntry = recycled.Result.Files.Single(f => f.RecordId == plainCopy.Record.Id);
            var restore = new LibraryOperationsService().RestoreDeletedFilesAsync(root, plainEntry.BatchId, [plainEntry.RecordId]);
            PumpUntil(() => restore.IsCompleted);
            restore.GetAwaiter().GetResult();
            using (var db = new LibraryDbContext(root))
            {
                var tags = db.Files.Include(f => f.Tags).Single(f => f.Id == plainEntry.RecordId).Tags.Select(t => t.Name).ToHashSet();
                Require(tags.SetEquals(["duplicate-smoke", "duplicate-tag-2"]), "Plain recycling preserves original tags for recovery");
            }
            window.Close();
            // Exercise the actual sidebar command and owner/modal wiring after organization.
            var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            closeTimer.Tick += (_, _) =>
            {
                var opened = Application.Current.Windows.OfType<LibraryDuplicatesWindow>().FirstOrDefault();
                if (opened != null && ((Button)opened.FindName("ScanButton")).IsEnabled) { closeTimer.Stop(); opened.Close(); }
            };
            closeTimer.Start();
            try
            {
                var open = vm.OpenLibraryDuplicatesCommand.ExecuteAsync(null);
                PumpUntil(() => open.IsCompleted); open.GetAwaiter().GetResult();
            }
            finally { closeTimer.Stop(); }
        }
        finally { App.Settings.Current.SimilarityThreshold = threshold; window.Close(); }
    }
}
