using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using TagEverything.Core.Data;
using TagEverything.UI;
using TagEverything.UI.ViewModels;
using TagEverything.UI.Views;

internal static partial class Program
{
    private static void CheckFolderImport(MainWindow main, MainViewModel vm, string root)
    {
        var source = root + "-source";
        var nested = Directory.CreateDirectory(Path.Combine(source, "nested"));
        var first = Path.Combine(source, "folder-one.txt");
        var second = Path.Combine(nested.FullName, "folder-two.txt");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        var confirmed = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var batch = Application.Current.Windows.OfType<BatchImportWindow>().FirstOrDefault(w => w.IsVisible);
            if (batch == null) return;
            timer.Stop();
            var summary = (TextBlock)batch.FindName("SummaryText");
            confirmed = summary.Text == "导入 2 个文件 · 6 B" &&
                ((ListBox)batch.FindName("FilesList")).Items.Cast<string>().ToHashSet().SetEquals([first, second]);
            ((TextBox)batch.FindName("TagsInput")).Text = "folder-smoke";
            ((Button)batch.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        try
        {
            timer.Start();
            var run = typeof(MainWindow).GetMethod("RunImportsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var import = (Task)run.Invoke(main, [new[] { source, nested.FullName }, false, null, true])!;
            PumpUntil(() => import.IsCompleted);
            import.GetAwaiter().GetResult();
            Require(confirmed && vm.FailedImportsCount == 0, "Folder confirmation includes nested files once and displays the total size");
            using var db = new LibraryDbContext(root);
            var imported = db.Files.Include(f => f.Tags).Where(f => f.OriginalName.StartsWith("folder-")).ToList();
            Require(imported.Count == 2 && imported.All(f => f.Tags.Single().Name == "folder-smoke" &&
                File.Exists(Path.Combine(root, f.RelativePath))), "Folder imports use the existing copy and tag workflow");
            Require(File.Exists(first) && File.Exists(second), "Folder import preserves the source files");
        }
        finally
        {
            timer.Stop();
            Directory.Delete(source, recursive: true);
        }
    }
}
