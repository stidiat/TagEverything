using System.IO;
using System.Windows;
using System.Windows.Controls;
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
            for (var i = 0; i < 3; i++)
            {
                var path = Path.Combine(root, $"duplicate-{i}.png");
                await File.WriteAllBytesAsync(path, i == 2 ? other : bytes);
                records.Add(await new LibraryOperationsService().ImportAsync(root, new FileImportContext
                {
                    FilePath = path, RegisterInPlace = true, Size = new FileInfo(path).Length,
                    FileHash = await new HashService().CalculateSha256Async(path),
                    PHash = i == 2 ? 0xf1UL : 0xf0UL, Thumbnail = i == 2 ? other : bytes,
                    MetadataJson = "{\"Resolution\":\"80x60\"}",
                    CreationTime = File.GetCreationTimeUtc(path), LastWriteTime = File.GetLastWriteTimeUtc(path)
                }, ["duplicate-smoke"]));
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
            var scan = (Button)window.FindName("ScanButton");
            var filter = (ComboBox)window.FindName("KindFilter");
            var delete = (Button)window.FindName("DeleteButton");
            var dismiss = (Button)window.FindName("DismissButton");
            PumpUntil(() => scan.IsEnabled && groups.Items.Count == 3);
            Require(!delete.IsEnabled && !dismiss.IsEnabled, "Duplicate organization never preselects files for deletion");
            Require(files.Items.Count == 205, "Whole-library scan includes the full catalog beyond its first page");
            window.UpdateLayout();
            Require(Descendants<CheckBox>(files).Count() < 10, "Duplicate comparison cards are virtualized for large groups");
            filter.SelectedIndex = 2;
            Require(groups.Items.Count == 1 && files.Items.Count == 3, "Visual group includes both exact copies and similar content");
            window.UpdateLayout();
            PumpUntil(() => Descendants<CheckBox>(files).Count() >= 2);
            var checks = Descendants<CheckBox>(files).ToList();
            checks[0].IsChecked = true;
            PumpUntil(() => delete.IsEnabled);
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
            groups.SelectedItem = groups.Items.Cast<LibraryDuplicateGroup>().Single(g => g.Files.Count == 2);
            window.UpdateLayout();
            PumpUntil(() => Descendants<CheckBox>(files).Count() == 2);
            var pair = Descendants<CheckBox>(files).ToList();
            pair[0].IsChecked = true; pair[1].IsChecked = true;
            Require(!delete.IsEnabled, "At least one file must remain in a group");
            pair[1].IsChecked = false;
            PumpUntil(() => delete.IsEnabled);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) =>
            {
                var prompt = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Title == "确认整理文件");
                if (prompt != null) { timer.Stop(); ((Button)prompt.FindName("ActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            };
            timer.Start();
            try { delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
            finally { timer.Stop(); }
            PumpUntil(() => window.Changed && scan.IsEnabled && groups.Items.Count == 1);
            using (var db = new LibraryDbContext(root))
                Require(db.Files.Count(f => f.OriginalName.StartsWith("duplicate-")) == 2, "Organization removes only the selected copy");
            var recycled = new LibraryOperationsService().ListDeletedFilesPageAsync(root);
            PumpUntil(() => recycled.IsCompleted);
            Require(recycled.Result.TotalFiles == 1, "Removed duplicate can be restored from the existing recycle bin");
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
