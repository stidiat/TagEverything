using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;
using TagEverything.UI;
using TagEverything.UI.Views;

internal static partial class Program
{
    private static void CheckEmptyRecycleBin(MainWindow main, string root)
    {
        var operations = new LibraryOperationsService();
        var seed = Task.Run(async () =>
        {
            using var db = new LibraryDbContext(root);
            var activeCount = await db.Files.CountAsync();
            var source = Path.Combine(root, "TagEverythingData", "empty-recycle-source.txt");
            await File.WriteAllTextAsync(source, "recycle cleanup fixture");
            var context = await new ImportAnalysisService(new HashService(), new MetadataExtractionService()).AnalyzeAsync(source);
            var actual = await operations.ImportAsync(root, context, ["empty-recycle-fixture"]);
            var records = Enumerable.Range(0, 51).Select(i => new FileRecord
            {
                OriginalName = $"empty-recycle-{i:D2}.txt", RelativePath = $"empty-recycle-{i:D2}.txt", IsMissing = true
            }).ToList();
            db.Files.AddRange(records); await db.SaveChangesAsync();
            records.Add(actual);
            await operations.DeleteAsync(root, records.Take(26).ToArray());
            await operations.DeleteAsync(root, records.Skip(26).ToArray());
            return (ActiveCount: activeCount, Staged: Directory.GetFiles(Path.Combine(root, "TagEverythingData", ".trash")).Single());
        });
        PumpUntil(() => seed.IsCompleted);
        var fixture = seed.GetAwaiter().GetResult();
        var window = new RecycleWindow { Owner = main };
        try
        {
            window.Show();
            var files = (DataGrid)window.FindName("DeletedList");
            var empty = (Button)window.FindName("EmptyButton");
            var next = (Button)window.FindName("NextButton");
            var page = (TextBlock)window.FindName("PageText");
            PumpUntil(() => files.Items.Count == 50 && empty.IsEnabled && next.IsEnabled);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => files.Items.Count == 2 && empty.IsEnabled && page.Text.StartsWith("2/2"));
            Capture(window, "recycle-empty");
            RespondToEmptyConfirmation(window, empty, fixture.Staged, confirm: false);
            PumpUntil(() => empty.IsEnabled);
            Require(!window.Changed && File.Exists(fixture.Staged) && files.Items.Count == 2,
                "Canceling empty recycle bin preserves every file and the current page");
            RespondToEmptyConfirmation(window, empty, fixture.Staged, confirm: true);
            PumpUntil(() => files.Items.Count == 0 && !empty.IsEnabled &&
                ((TextBlock)window.FindName("StatusText")).Text.Contains("已清除 52 个文件"));
            Require(window.Changed && !File.Exists(fixture.Staged) && page.Text.Contains("共 0 个文件"),
                "Confirming empties all pages and removes the actual recycled file");
            Require(!((Button)window.FindName("RestoreButton")).IsEnabled && !next.IsEnabled,
                "An empty recycle bin disables clear, restore and pagination actions");
            using var db = new LibraryDbContext(root);
            Require(db.Files.Count() == fixture.ActiveCount, "Emptying recycle bin preserves the active library");
            Console.WriteLine("PASS empty recycle bin: all pages, owned confirmation, default cancel, cancellation preserves files, permanent cleanup and empty state.");
        }
        finally { window.Close(); }
    }

    private static void RespondToEmptyConfirmation(Window owner, Button empty, string staged, bool confirm)
    {
        var handled = false;
        Exception? error = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var prompt = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Title == "确认清空回收站");
            if (prompt == null) return;
            timer.Stop();
            try
            {
                var cancel = (Button)prompt.FindName("CancelButton");
                var action = (Button)prompt.FindName("ActionButton");
                var message = ((TextBlock)prompt.FindName("MessageText")).Text;
                Require(prompt.Owner == owner && cancel.IsDefault && !action.IsDefault,
                    "Empty recycle bin confirmation belongs to the recycle window and defaults to cancel");
                Require(message.Contains("全部 52 个文件") && message.Contains("永久删除") && message.Contains("无法恢复"),
                    "Confirmation counts every page and explains irreversible deletion");
                Require(File.Exists(staged), "No recycled file is deleted before explicit confirmation");
                Capture(prompt, "recycle-empty-confirmation");
                (confirm ? action : cancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception ex) { error = ex; prompt.Close(); }
            finally { handled = true; }
        };
        timer.Start();
        try { empty.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); PumpUntil(() => handled); }
        finally { timer.Stop(); }
        if (error != null) throw error;
    }
}
