using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;
using TagEverything.UI;
using TagEverything.UI.Controls;
using TagEverything.UI.Helpers;
using TagEverything.UI.ViewModels;
using TagEverything.UI.Views;

internal static class Program
{
    private static Exception? _unexpectedPrompt;
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--shell-preview") return ShellPreviewService.RunWorker(args);
        Trace.Listeners.Add(new ConsoleTraceListener());
        var root = Path.Combine(Path.GetTempPath(), "TagEverything-UI-Smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ServiceProvider? provider = null;
        var application = new App();
        application.InitializeComponent();
        // Exercise real views without the production Startup handler opening the user's library.
        var startup = (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application,
            typeof(App).GetMethod("OnStartup", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!);
        application.Startup -= startup;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(application.Dispatcher));
        var errorWatcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        errorWatcher.Tick += (_, _) =>
        {
            foreach (var window in application.Windows.Cast<Window>().Where(w => w.Title is "加载文件失败" or "库监控错误" or "备份预览失败").ToList())
            {
                _unexpectedPrompt = new Exception(window.Title + ": " + ((TextBlock)window.FindName("MessageText")).Text);
                window.Close();
            }
        };
        errorWatcher.Start();
        try
        {
            if (args.Contains("--media"))
            {
                var tools = Environment.GetEnvironmentVariable("TAGEVERYTHING_FFMPEG_DIR") ?? AppContext.BaseDirectory;
                Require(MetadataExtractionService.HasExecutablePair(tools), "Media smoke requires ffmpeg.exe and ffprobe.exe");
                var video = Path.Combine(root, "three-frames.mp4");
                var start = new ProcessStartInfo(Path.Combine(tools, "ffmpeg.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-f", "lavfi", "-i", "testsrc2=size=96x64:rate=5", "-t", "2", "-c:v", "mpeg4", "-y", video }) start.ArgumentList.Add(arg);
                using var conversion = Process.Start(start)!;
                var log = conversion.StandardError.ReadToEnd(); conversion.WaitForExit();
                Require(conversion.ExitCode == 0, "Video fixture generation: " + log);
                var preview = Task.Run(() => new MetadataExtractionService(tools, Path.Combine(root, "ffmpeg-cache"))
                    .ExtractPreviewAsync(video, ".mp4")).GetAwaiter().GetResult();
                Require(preview.Thumbnail != null && preview.DHashes.Count == 3, "Three real video frames extracted");
                Console.WriteLine("PASS FFmpeg media smoke: three-frame dHash and thumbnail.");
            }
            var settings = new SettingsService(Path.Combine(root, "test-settings")); settings.Current.LibraryPath = root;
            using (var db = new LibraryDbContext(root))
            {
                db.Database.Migrate();
                for (var i = 0; i < 205; i++)
                {
                    var name = $"file-{i:D3}.txt"; var path = Path.Combine(root, name); File.WriteAllText(path, "fixture");
                    db.Files.Add(new FileRecord { OriginalName = name, SavedName = name, RelativePath = name, Hash = "fixture", Size = 7,
                        FileCreationTime = File.GetCreationTimeUtc(path), FileModificationTime = File.GetLastWriteTimeUtc(path), Thumbnail = i == 204 ? [1, 2, 3] : null });
                }
                db.SaveChanges();
            }
            var services = new ServiceCollection();
            using (var previews = new ShellPreviewService(async (path, token) =>
            {
                if (Path.GetFileName(path).StartsWith("slow-")) await Task.Delay(Timeout.Infinite, token);
                return new byte[] { 1, 2, 3 };
            }, TimeSpan.FromMilliseconds(100)))
            {
                var slowOne = Path.Combine(root, "TagEverythingData", "slow-one.txt"); File.WriteAllText(slowOne, "one");
                var slowTwo = Path.Combine(root, "TagEverythingData", "slow-two.txt"); File.WriteAllText(slowTwo, "two");
                var fast = Path.Combine(root, "TagEverythingData", "fast.txt"); File.WriteAllText(fast, "fast");
                var requests = new[] { previews.GetPreviewAsync(slowOne), previews.GetPreviewAsync(slowTwo), previews.GetPreviewAsync(fast) };
                PumpUntil(() => requests.All(t => t.IsCompleted));
                Require(requests[0].Exception?.GetBaseException() is PreviewTransientException && requests[1].Exception?.GetBaseException() is PreviewTransientException && requests[2].Result?.Length == 3,
                    "Timed-out preview workers release slots for following requests");
                Require(ShellPreviewService.RunWorker(["--shell-preview", fast, Path.Combine(root, "unsafe.png")]) == 2,
                    "Preview worker refuses arbitrary output destinations");
            }
            services.AddSingleton(settings);
            services.AddDbContext<LibraryDbContext>((sp, o) => o.UseSqlite(LibraryDbContext.CreateConnectionString(
                sp.GetRequiredService<SettingsService>().Current.LibraryPath)), ServiceLifetime.Transient);
            services.AddSingleton<HashService>(); services.AddSingleton<MetadataExtractionService>(); services.AddSingleton<ImportAnalysisService>();
            services.AddSingleton<ImportQueueService>(); services.AddSingleton<SimilarityFeedbackService>(); services.AddSingleton<DuplicateDetectionService>();
            services.AddSingleton<TagService>(); services.AddSingleton<LibraryOperationsService>(); services.AddSingleton<LibrarySwitchService>(); services.AddSingleton<LibraryMaintenanceService>();
            services.AddSingleton<TagSummaryService>();
            services.AddSingleton<FileExtensionSummaryService>();
            services.AddSingleton<ShellPreviewService>(); services.AddSingleton<ThumbnailStoreService>();
            services.AddSingleton(new FileManagementService(root));
            services.AddSingleton(sp => new LibraryMonitorService(root, sp.GetRequiredService<ImportAnalysisService>()));
            services.AddTransient<MainViewModel>(); services.AddTransient<MainWindow>();
            provider = services.BuildServiceProvider();
            typeof(App).GetProperty(nameof(App.ServiceProvider))!.SetValue(null, provider);
            typeof(App).GetProperty(nameof(App.Settings))!.SetValue(null, settings);
            CheckPreviewRecovery(provider, root);
            var main = provider.GetRequiredService<MainWindow>();
            application.MainWindow = main;
            main.Width = 1100; main.Height = 700; main.Show();
            var vm = (MainViewModel)main.DataContext;
            PumpUntil(() => !vm.IsLoading && vm.TotalFiles == 205);
            Require(vm.AvailableExtensions.SequenceEqual(new[] { "全部类型", "TXT" }),
                "Extension choices include only types in the whole library");
            vm.ExtensionFilter = "PDF";
            var filterTask = vm.ApplyAdvancedFiltersCommand.ExecuteAsync(null);
            PumpUntil(() => filterTask.IsCompleted && !vm.IsLoading);
            Require(vm.TotalFiles == 0 && vm.HasFilters, "Advanced type filter applies to the whole catalog");
            vm.ExtensionFilter = ".TXT"; vm.MinimumSizeMb = "0"; vm.MaximumSizeMb = "1";
            vm.CreatedFrom = DateTime.Today; vm.CreatedThrough = DateTime.Today;
            filterTask = vm.ApplyAdvancedFiltersCommand.ExecuteAsync(null);
            PumpUntil(() => filterTask.IsCompleted && !vm.IsLoading);
            Require(vm.TotalFiles == 205 && vm.FilterError.Length == 0, "Type, size and local date range combine");
            ((Expander)main.FindName("AdvancedFilters")).IsExpanded = true;
            var expansion = Stopwatch.StartNew(); PumpUntil(() => expansion.ElapsedMilliseconds > 400);
            var extensionBox = (ComboBox)main.FindName("ExtensionFilterBox");
            Require(extensionBox.Items.Cast<string>().SequenceEqual(vm.AvailableExtensions) && extensionBox.Text == ".TXT",
                "Dynamic extension choices bind without replacing the typed filter");
            CheckDynamicExtensionChoices(vm, extensionBox, root);
            Capture(main, "advanced-filters");
            vm.MinimumSizeMb = "invalid";
            filterTask = vm.ApplyAdvancedFiltersCommand.ExecuteAsync(null); PumpUntil(() => filterTask.IsCompleted);
            Require(vm.FilterError.Length > 0 && vm.TotalFiles == 205, "Invalid size preserves current query results");
            vm.ClearFiltersCommand.Execute(null); PumpUntil(() => !vm.IsLoading && !vm.HasFilters && vm.FilterError.Length == 0);
            ((Expander)main.FindName("AdvancedFilters")).IsExpanded = false;
            using (LibraryWriteLock.AcquireAsync(root).GetAwaiter().GetResult())
            {
                var scan = vm.DeepRefreshCommand.ExecuteAsync(null);
                Require(vm.IsReconciling, "Deep scan exposes progress and cancellation");
                vm.CancelScanCommand.Execute(null);
                PumpUntil(() => scan.IsCompleted);
                scan.GetAwaiter().GetResult();
                Require(!vm.IsReconciling && vm.ScanStatus.Contains("取消"), "Pending deep scan cancels cleanly");
            }
            main.UpdateLayout();
            var list = (ListBox)main.FindName("FilesListBox");
            var card = Descendants<MaterialDesignThemes.Wpf.Card>(list).First(tile => tile.ContextMenu != null);
            CheckFileMenu(card, application);
            Require(!ContextMenuService.GetIsEnabled(list), "The tile background has no menu without a multiple selection");
            list.SelectedItems.Add(list.Items[0]);
            list.SelectedItems.Add(list.Items[1]);
            Require(ContextMenuService.GetIsEnabled(list), "The tile background offers batch actions with a multiple selection");
            CheckFileMenu(list, application);
            list.UnselectAll();
            var record = (FileRecord)card.DataContext;
            var cancelDeletion = application.Dispatcher.InvokeAsync(() =>
            {
                var prompt = application.Windows.Cast<Window>().Single(window => window != main);
                try
                {
                    var cancel = (Button)prompt.FindName("CancelButton");
                    var delete = (Button)prompt.FindName("ActionButton");
                    Require(prompt.Title == "确认删除" && prompt.Owner == main && cancel.IsDefault && !delete.IsDefault,
                        "The deletion prompt is modal to the library and defaults to cancellation");
                    cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally
                {
                    if (prompt.IsVisible) prompt.Close();
                }
            }, DispatcherPriority.ApplicationIdle);
            var deletion = vm.DeleteFileCommand.ExecuteAsync(record);
            PumpUntil(() => deletion.IsCompleted);
            deletion.GetAwaiter().GetResult();
            cancelDeletion.GetAwaiter().GetResult();
            Require(File.Exists(Path.Combine(root, record.RelativePath)), "Cancelling deletion preserves the file");

            var realized = Enumerable.Range(0, list.Items.Count).Count(i => list.ItemContainerGenerator.ContainerFromIndex(i) != null);
            Require(realized > 0 && realized < 100, $"Tile virtualization realized {realized}/100 containers");
            list.ScrollIntoView(list.Items[99]); PumpUntil(() => list.ItemContainerGenerator.ContainerFromIndex(99) != null);
            Require(list.ItemContainerGenerator.ContainerFromIndex(0) == null, "Offscreen tiles are recycled");
            list.SelectedItems.Add(list.Items[98]);
            list.SelectedItems.Add(list.Items[99]);
            var retainedTile = vm.Files[98];
            var tileScroll = Descendants<ScrollViewer>(list).First();
            var tileOffset = tileScroll.VerticalOffset;
            using (var db = new LibraryDbContext(root))
                db.Files.Where(f => f.Id == retainedTile.Id).ExecuteUpdate(s => s.SetProperty(f => f.IsMissing, true));
            Reload(vm);
            main.UpdateLayout();
            Require(ReferenceEquals(vm.Files[98], retainedTile) && retainedTile.IsMissing && retainedTile.DisplayName.Contains("缺失"),
                "Refresh updates metadata on the existing tile object");
            Require(list.SelectedItems.Count == 2 && retainedTile.IsSelected && vm.SelectedFilesCount == 2,
                "Refresh preserves multiple tile selections");
            Require(Math.Abs(tileScroll.VerticalOffset - tileOffset) < 1, "Refresh preserves tile scroll offset");
            using (var db = new LibraryDbContext(root))
                db.Files.Where(f => f.Id == retainedTile.Id).ExecuteUpdate(s => s.SetProperty(f => f.IsMissing, false));
            list.UnselectAll();
            vm.IsListView = true; main.UpdateLayout();
            var grid = (DataGrid)main.FindName("FilesDataGrid");
            grid.SelectedItem = grid.Items[0];
            CheckFileMenu(grid, application);
            var columns = grid.Columns;
            Require(columns.Any(c => Equals(c.Header, "大小")) && columns.Any(c => Equals(c.Header, "文件类型")), "Separate size and file-type columns");
            Require(vm.Files.All(f => f.FileType == "TXT"), "Uppercase file type without leading dot");
            grid.UnselectAll();
            grid.SelectedItems.Add(grid.Items[60]); grid.SelectedItems.Add(grid.Items[61]);
            grid.ScrollIntoView(grid.Items[61]); main.UpdateLayout();
            var gridScroll = Descendants<ScrollViewer>(grid).First();
            PumpUntil(() => gridScroll.VerticalOffset > 0);
            var gridOffset = gridScroll.VerticalOffset;
            var retainedRow = vm.Files[60];
            Reload(vm); main.UpdateLayout();
            Require(grid.SelectedItems.Contains(retainedRow) && grid.SelectedItems.Count == 2 && vm.SelectedFilesCount == 2,
                "Refresh preserves multiple grid selections and object identity");
            Require(Math.Abs(gridScroll.VerticalOffset - gridOffset) < 1, "Refresh preserves grid scroll offset");
            using (var db = new LibraryDbContext(root)) db.Files.Where(f => f.Id == retainedRow.Id).ExecuteDelete();
            Reload(vm);
            Require(!grid.SelectedItems.Contains(retainedRow) && grid.SelectedItems.Count == 1 && vm.SelectedFilesCount == 1,
                "Refresh prunes removed selections while retaining surviving rows");
            using (var db = new LibraryDbContext(root)) { db.Files.Add(retainedRow); db.SaveChanges(); }
            Reload(vm);
            vm.NextPageCommand.Execute(null); PumpUntil(() => vm.CurrentPage == 2 && !vm.IsLoading);
            Require(vm.Files.Count == 100, "Second catalog page");
            Require(vm.SelectedFilesCount == 0 && grid.SelectedItems.Count == 0, "Changing pages clears the previous page selection");
            var nameColumn = columns.Single(c => c.SortMemberPath == nameof(FileRecord.OriginalName));
            var onSorting = typeof(DataGrid).GetMethod("OnSorting", BindingFlags.Instance | BindingFlags.NonPublic)!;
            onSorting.Invoke(grid, [new DataGridSortingEventArgs(nameColumn)]);
            PumpUntil(() => !vm.IsLoading && vm.CurrentPage == 1 && vm.Files[0].OriginalName == "file-000.txt");
            Require(nameColumn.SortDirection == System.ComponentModel.ListSortDirection.Ascending,
                "Header sorting queries the full library and resets to the first page");
            Require(CollectionViewSource.GetDefaultView(vm.Files).SortDescriptions.Count == 0, "No local page sort remains active");
            onSorting.Invoke(grid, [new DataGridSortingEventArgs(nameColumn)]);
            PumpUntil(() => !vm.IsLoading && vm.Files[0].OriginalName == "file-204.txt");
            Require(nameColumn.SortDirection == System.ComponentModel.ListSortDirection.Descending, "Header direction toggles");
            vm.SearchQuery = "file-204"; PumpUntil(() => vm.TotalFiles == 1 && !vm.IsLoading);
            vm.ClearFiltersCommand.Execute(null); PumpUntil(() => vm.TotalFiles == 205 && !vm.IsLoading);
            Require(!vm.PreviousPageCommand.CanExecute(null), "First page button disabled");
            var context = Task.Run(() => provider.GetRequiredService<ImportAnalysisService>().AnalyzeAsync(Path.Combine(root, "file-000.txt"))).GetAwaiter().GetResult();
            context.Thumbnail = [1, 2, 3]; // A corrupt stored image must fall back to the Shell.
            var details = new FileDetailsWindow(context, root); details.Show();
            PumpUntil(() => Descendants<FilePreview>(details).Any(p => Descendants<Image>(p).Any(i => i.Source != null)));
            ((Button)details.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => details.Confirmed);
            using (var db = new LibraryDbContext(root)) Require(db.Files.Count() == 206, "Import dialog commits through operation service");

            var bulkPaths = new[] { "bulk-one.txt", "bulk-missing.txt", "bulk-two.txt" }.Select(name => Path.Combine(root, "TagEverythingData", name)).ToList();
            File.WriteAllText(bulkPaths[0], "unique bulk one"); File.WriteAllText(bulkPaths[2], "unique bulk two");
            var bulkDialog = new BatchImportWindow(bulkPaths) { Owner = main };
            var confirmBulk = application.Dispatcher.InvokeAsync(() =>
            {
                ((TextBox)bulkDialog.FindName("TagsInput")).Text = "bulk shared";
                Capture(bulkDialog, "batch-import");
                ((Button)bulkDialog.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, DispatcherPriority.ApplicationIdle);
            Require(bulkDialog.ShowDialog() == true && !bulkDialog.Options.ReviewEach, "Batch import defaults to shared-tag confirmation");
            confirmBulk.GetAwaiter().GetResult();
            var runImports = typeof(MainWindow).GetMethod("RunImportsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var bulkImport = (Task)runImports.Invoke(main, [bulkPaths, false, bulkDialog.Options])!;
            PumpUntil(() => bulkImport.IsCompleted); bulkImport.GetAwaiter().GetResult();
            Require(vm.FailedImportsCount == 1, "Bulk import keeps successful items and reports failed paths");
            File.WriteAllText(bulkPaths[1], "unique bulk retry");
            typeof(MainWindow).GetMethod("RetryImports_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null, new RoutedEventArgs()]);
            PumpUntil(() => !vm.IsImporting && vm.FailedImportsCount == 0 && vm.TotalFiles == 209);
            List<FileRecord> bulkRecords;
            using (var db = new LibraryDbContext(root))
            {
                bulkRecords = db.Files.Include(f => f.Tags).Where(f => f.OriginalName.StartsWith("bulk-")).ToList();
                Require(bulkRecords.Count == 3 && bulkRecords.All(f => f.Tags.Select(t => t.Name).Order().SequenceEqual(new[] { "bulk", "shared" })),
                    "Bulk import and retry retain shared tags without individual dialogs");
            }
            var deleted = provider.GetRequiredService<LibraryOperationsService>().DeleteAsync(root, bulkRecords.Take(2).ToArray());
            PumpUntil(() => deleted.IsCompleted); deleted.GetAwaiter().GetResult();
            deleted = provider.GetRequiredService<LibraryOperationsService>().DeleteAsync(root, bulkRecords.Skip(2).ToArray());
            PumpUntil(() => deleted.IsCompleted); deleted.GetAwaiter().GetResult();
            var recycle = new RecycleWindow { Owner = main }; recycle.Show();
            var deletedList = (DataGrid)recycle.FindName("DeletedList");
            PumpUntil(() => deletedList.Items.Count == 3);
            CheckRecycleSorting(deletedList);
            Capture(recycle, "recycle");
            deletedList.SelectedItem = deletedList.Items.Cast<RecycledFile>().Single(f => f.RecordId == bulkRecords[0].Id);
            ((Button)recycle.FindName("RestoreButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => recycle.Changed && deletedList.Items.Count == 2);
            using (var db = new LibraryDbContext(root)) Require(db.Files.Count() == 207, "Recycle UI restores only the selected file from a deletion batch");
            deletedList.SelectedItems.Add(deletedList.Items[0]);
            deletedList.SelectedItems.Add(deletedList.Items[1]);
            Require(((Button)recycle.FindName("RestoreButton")).IsEnabled, "Recycle UI supports selecting files from different deletion batches");
            ((Button)recycle.FindName("RestoreButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => recycle.Changed && deletedList.Items.Count == 0);
            recycle.Close();
            using (var db = new LibraryDbContext(root)) Require(db.Files.Count() == 209 && db.Tags.Any(t => t.Name == "shared"), "Recycle UI restores multiple selected files and their tags");
            vm.SearchTags.Add("bulk"); Reload(vm);
            var tagStage = 0;
            var tagTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            tagTimer.Tick += (_, _) =>
            {
                var manager = application.Windows.OfType<TagManagerWindow>().FirstOrDefault();
                if (manager == null) return;
                var tags = (ListBox)manager.FindName("TagsList");
                var input = (TextBox)manager.FindName("NewName");
                var apply = (Button)manager.FindName("RenameButton");
                if (tagStage == 0 && tags.Items.Cast<TagCount>().Any(t => t.Name == "bulk"))
                {
                    tags.SelectedItem = tags.Items.Cast<TagCount>().Single(t => t.Name == "bulk"); input.Text = "renamed-bulk";
                    tagStage = 1; apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (tagStage == 1 && tags.Items.Cast<TagCount>().Any(t => t.Name == "renamed-bulk"))
                {
                    Capture(manager, "tag-manager");
                    tags.SelectedItem = tags.Items.Cast<TagCount>().Single(t => t.Name == "shared"); input.Text = "bulk";
                    tagStage = 2; apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (tagStage == 2 && tags.Items.Cast<TagCount>().Any(t => t.Name == "bulk") && !tags.Items.Cast<TagCount>().Any(t => t.Name == "shared"))
                {
                    tags.SelectedItem = tags.Items.Cast<TagCount>().Single(t => t.Name == "renamed-bulk"); input.Text = "shared";
                    tagStage = 3; apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (tagStage == 3 && !tags.Items.Cast<TagCount>().Any(t => t.Name == "renamed-bulk"))
                {
                    tags.SelectedItem = tags.Items.Cast<TagCount>().Single(t => t.Name == "bulk"); input.Text = "shared";
                    tagStage = 4; apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (tagStage == 4 && !tags.Items.Cast<TagCount>().Any(t => t.Name == "bulk"))
                { tagStage = 5; manager.Close(); }
            };
            tagTimer.Start();
            try
            {
                var manageTags = vm.OpenTagManagerCommand.ExecuteAsync(null); PumpUntil(() => manageTags.IsCompleted);
                manageTags.GetAwaiter().GetResult();
            }
            finally { tagTimer.Stop(); }
            Require(tagStage == 5 && vm.SearchTags.SequenceEqual(new[] { "shared" }) && vm.TotalFiles == 3,
                "Tag name swaps and merges preserve file links and update active tag filters by identity");
            vm.ClearFiltersCommand.Execute(null); PumpUntil(() => !vm.IsLoading && vm.TotalFiles == 209);

            var canceledPaths = new[] { "cancel-failed.txt", "cancel-active.txt", "cancel-later.txt" }
                .Select(name => Path.Combine(root, "TagEverythingData", name)).ToList();
            File.WriteAllText(canceledPaths[1], "canceled active unique content");
            File.WriteAllText(canceledPaths[2], "canceled later unique content");
            using (LibraryWriteLock.AcquireAsync(root).GetAwaiter().GetResult())
            {
                var canceledImport = (Task)runImports.Invoke(main, [canceledPaths, false, new BatchImportOptions(["cancel-tags"], false)])!;
                PumpUntil(() => vm.ImportStatus.Contains("cancel-active.txt"));
                typeof(MainWindow).GetMethod("CancelImport_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null, new RoutedEventArgs()]);
                PumpUntil(() => canceledImport.IsCompleted); canceledImport.GetAwaiter().GetResult();
            }
            Require(vm.FailedImportsCount == 1 && vm.ImportFailures.Contains("cancel-failed.txt") && vm.ImportStatus.Contains("取消 2"),
                "Canceling a batch retains earlier failures and reports remaining canceled files");
            File.WriteAllText(canceledPaths[0], "failed item now available after cancellation");
            typeof(MainWindow).GetMethod("RetryImports_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null, new RoutedEventArgs()]);
            PumpUntil(() => !vm.IsImporting && vm.FailedImportsCount == 0);
            using (var db = new LibraryDbContext(root))
                Require(db.Files.Include(f => f.Tags).Single(f => f.OriginalName == "cancel-failed.txt").Tags.Any(t => t.Name == "cancel-tags"),
                    "Retry after cancellation retains the batch's shared tags");

            var retryPaths = new[] { "retry-first.txt", "retry-second.txt" }.Select(name => Path.Combine(root, "TagEverythingData", name)).ToList();
            for (var i = 0; i < retryPaths.Count; i++)
            {
                var seed = (Task)runImports.Invoke(main, [new[] { retryPaths[i] }, false, new BatchImportOptions([$"group-{i}"], false)])!;
                PumpUntil(() => seed.IsCompleted); seed.GetAwaiter().GetResult();
                File.WriteAllText(retryPaths[i], "retry group unique " + i);
            }
            Require(vm.FailedImportsCount == 2, "Two retry groups have separate saved tag options");
            using (LibraryWriteLock.AcquireAsync(root).GetAwaiter().GetResult())
            {
                typeof(MainWindow).GetMethod("RetryImports_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null, new RoutedEventArgs()]);
                PumpUntil(() => vm.ImportStatus.Contains("retry-first.txt"));
                typeof(MainWindow).GetMethod("CancelImport_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null, new RoutedEventArgs()]);
                PumpUntil(() => !vm.IsImporting);
            }
            Require(vm.FailedImportsCount == 2 && vm.ImportFailures.Contains("retry-second.txt") && vm.ImportStatus.Contains("取消 2") &&
                    vm.ImportStatus.Contains("失败 0") && vm.ImportStatus.Contains("待重试 2"),
                "Canceling a retry retains both the active and not-yet-started failure groups");
            typeof(MainWindow).GetMethod("RetryImports_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null, new RoutedEventArgs()]);
            PumpUntil(() => !vm.IsImporting && vm.FailedImportsCount == 0);
            using (var db = new LibraryDbContext(root))
                for (var i = 0; i < retryPaths.Count; i++)
                {
                    var name = Path.GetFileName(retryPaths[i]);
                    Require(db.Files.Include(f => f.Tags).Single(f => f.OriginalName == name).Tags.Any(t => t.Name == $"group-{i}"),
                        "Each retried group restores its original tags");
                }

            var newLibrary = Path.Combine(root, "switched-library");
            var settingsWindow = new SettingsWindow { Owner = main };
            var settingsClosed = false;
            settingsWindow.Closed += (_, _) => settingsClosed = true;
            settingsWindow.Show();
            CheckBackupCancellation(settingsWindow);
            var maintenance = typeof(SettingsWindow).GetMethod("RunMaintenanceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Task backupTask;
            using (LibraryWriteLock.AcquireAsync(root).GetAwaiter().GetResult())
            {
                Func<Task<string>> backupAction = async () =>
                {
                    await new LibraryBackupService().CreateAsync(root, Path.Combine(root, "TagEverythingData", "..", "smoke.tagbackup"));
                    return "测试备份已完成";
                };
                backupTask = (Task)maintenance.Invoke(settingsWindow, [backupAction])!;
                Require(!((StackPanel)settingsWindow.FindName("SettingsBody")).IsEnabled, "Backup disables conflicting settings changes");
            }
            PumpUntil(() => backupTask.IsCompleted); backupTask.GetAwaiter().GetResult();
            Require(File.Exists(Path.Combine(root, "smoke.tagbackup")), "Settings maintenance creates a valid backup");
            Capture(settingsWindow, "settings");
            var previewChecked = false;
            Exception? previewError = null;
            var dismissPreview = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            dismissPreview.Tick += (_, _) =>
            {
                var prompt = application.Windows.Cast<Window>().FirstOrDefault(w => w != main && w != settingsWindow);
                if (prompt == null) return;
                dismissPreview.Stop();
                try
                {
                    Require(prompt.Title == "恢复库备份", "Restore confirmation follows a successful preview");
                    var message = ((TextBlock)prompt.FindName("MessageText")).Text;
                    Require(message.Contains("来源库：") && message.Contains("内容匹配") && message.Contains("内容不同") && message.Contains("缺失记录"),
                        "Restore preview explains source, content matches and unavailable associations");
                    Capture(prompt, "restore-preview");
                    previewChecked = true;
                }
                catch (Exception ex) { previewError = ex; }
                finally
                {
                    var cancel = (Button)prompt.FindName("CancelButton");
                    (cancel.IsVisible ? cancel : (Button)prompt.FindName("ActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            };
            dismissPreview.Start();
            try
            {
                var previewRestore = (Task)typeof(SettingsWindow).GetMethod("RestoreBackupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(settingsWindow, [Path.Combine(root, "smoke.tagbackup")])!;
                PumpUntil(() => previewRestore.IsCompleted); previewRestore.GetAwaiter().GetResult();
            }
            finally { dismissPreview.Stop(); }
            if (previewError != null) throw previewError;
            Require(previewChecked && !settingsWindow.PathChanged, "Canceling the restore preview leaves the library unchanged");
            // Capture and select the old row before switching: the monitor may refresh the empty new library immediately.
            Reload(vm);
            var previousRow = vm.Files[0];
            grid.SelectedItem = previousRow;
            Require(vm.SelectedFilesCount == 1, "Library-switch test starts with a selected row from the old library");
            // Use the same switch routine as the folder picker without opening the native dialog.
            var switchLibrary = typeof(SettingsWindow).GetMethod("SwitchLibraryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Task switching;
            using (LibraryWriteLock.AcquireAsync(newLibrary).GetAwaiter().GetResult())
            {
                switching = (Task)switchLibrary.Invoke(settingsWindow, [newLibrary])!;
                settingsWindow.Close();
                Require(!settingsClosed, "Settings stay open while the library switch is pending");
            }
            PumpUntil(() => switching.IsCompleted);
            switching.GetAwaiter().GetResult();
            Require(settingsWindow.PathChanged && settings.Current.LibraryPath == newLibrary, "Settings switch to the selected library");
            Require(((Button)settingsWindow.FindName("ChangePathButton")).IsEnabled, "Settings allow another path change");
            Descendants<Button>(settingsWindow).Single(button => Equals(button.Content, "关闭"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(settingsClosed, "Settings close after switching the library path");
            using (var db = new LibraryDbContext(newLibrary))
            {
                File.WriteAllText(Path.Combine(newLibrary, "switched.txt"), "switched");
                db.Files.Add(new FileRecord { Id = previousRow.Id, OriginalName = "switched.txt", RelativePath = "switched.txt" });
                db.SaveChanges();
            }
            Reload(vm);
            Require(vm.TotalFiles == 1 && vm.Files[0].OriginalName == "switched.txt" && !ReferenceEquals(vm.Files[0], previousRow),
                "Switching libraries does not reuse objects with overlapping file IDs");
            Require(vm.SelectedFilesCount == 0 && grid.SelectedItems.Count == 0, "Switching libraries clears the old selection");

            main.Close();
            var savedSettings = new SettingsService(Path.Combine(root, "test-settings"));
            Require(savedSettings.Current.IsListView && savedSettings.Current.SortField == FileSortField.Name && savedSettings.Current.SortDescending,
                "View and sort settings persist on close");
            using (var restoredView = provider.GetRequiredService<MainViewModel>())
                Require(restoredView.IsListView && restoredView.SortField == FileSortField.Name && restoredView.SortDescending,
                    "A new view model restores the saved view and sort");
            provider.GetRequiredService<LibraryMonitorService>().StopAsync().GetAwaiter().GetResult();
            provider.GetRequiredService<LibraryMaintenanceService>().StopAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS WPF smoke: menus, scan cancellation, virtualization ({realized}/100), selection/scroll retention, global sorting, advanced filters/validation, tag rename/merge, preview process fallback, bulk import/cancel/retry/shared tags, recycle restore, backup preview, settings persistence, library switch, shutdown.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            errorWatcher.Stop();
            foreach (Window window in application.Windows.Cast<Window>().ToList()) window.Close();
            provider?.GetService<LibraryMonitorService>()?.StopAsync().GetAwaiter().GetResult();
            provider?.GetService<LibraryMaintenanceService>()?.StopAsync().GetAwaiter().GetResult();
            provider?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
        }
    }

    private static void CheckPreviewRecovery(ServiceProvider original, string root)
    {
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 80, 100, 220, 255 }, 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream(); encoder.Save(png); var bytes = png.ToArray();
        var file = Path.Combine(root, "TagEverythingData", "preview-recovery.txt"); File.WriteAllText(file, "preview");
        foreach (var mode in new[] { "clear", "timeout", "bounded", "unload" })
        {
            var calls = 0;
            using var shell = new ShellPreviewService(async (_, token) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (mode is "bounded" or "unload" || call == 1) await Task.Delay(Timeout.Infinite, token);
                return bytes;
            }, mode == "clear" ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(70));
            using var services = new ServiceCollection().AddSingleton(shell).BuildServiceProvider();
            typeof(App).GetProperty(nameof(App.ServiceProvider))!.SetValue(null, services);
            var preview = new FilePreview { FilePath = file };
            var window = new Window { Width = 200, Height = 150, Content = preview, ShowInTaskbar = false };
            try
            {
                window.Show(); PumpUntil(() => calls >= 1);
                if (mode == "clear") shell.ClearCache();
                if (mode is "clear" or "timeout")
                {
                    PumpUntil(() => Descendants<Image>(preview).Single().Source != null);
                    Require(calls == 2, "Visible previews recover after cache clear or timeout without a binding change");
                }
                else
                {
                    if (mode == "bounded") PumpUntil(() => calls == 4);
                    else window.Close();
                    var before = calls; var clock = Stopwatch.StartNew(); PumpUntil(() => clock.ElapsedMilliseconds > 350);
                    Require(calls == before, "Preview retries are bounded and stop when unloaded");
                }
            }
            finally { window.Close(); typeof(App).GetProperty(nameof(App.ServiceProvider))!.SetValue(null, original); }
        }
        var nullCalls = 0;
        using var noPreview = new ShellPreviewService((_, _) => { nullCalls++; return Task.FromResult<byte[]?>(null); }, TimeSpan.FromSeconds(1));
        noPreview.GetPreviewAsync(file).GetAwaiter().GetResult(); noPreview.GetPreviewAsync(file).GetAwaiter().GetResult();
        Require(nullCalls == 1, "Legitimate absent previews remain cached");
    }

    private static void CheckBackupCancellation(SettingsWindow window)
    {
        var run = typeof(SettingsWindow).GetMethod("RunBackupOperationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cancel = (Button)window.FindName("CancelMaintenanceButton");
        CancellationToken operationToken = default;
        Func<CancellationToken, IProgress<BackupProgress>, Task<string>> action = async (token, progress) =>
        {
            operationToken = token;
            progress.Report(new("核验文件内容", 42, Detail: "1 / 2 · example.mp4 · 1,048,576 / 2,097,152 字节"));
            await Task.Delay(Timeout.Infinite, token); return "unreachable";
        };
        var task = (Task)run.Invoke(window, [action])!;
        PumpUntil(() => ((ProgressBar)window.FindName("MaintenanceProgress")).Value == 42);
        Require(cancel.IsVisible && cancel.IsEnabled, "Cancelable backup phase exposes cancellation and byte progress");
        var renderDelay = Stopwatch.StartNew(); PumpUntil(() => renderDelay.ElapsedMilliseconds >= 300);
        Capture(window, "settings-progress");
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult();
        Require(operationToken.IsCancellationRequested && ((StackPanel)window.FindName("SettingsBody")).IsEnabled && !cancel.IsVisible,
            "Canceling backup restores the settings controls after cleanup");
        var release = new TaskCompletionSource<string>();
        action = (token, progress) => { operationToken = token; progress.Report(new("正在提交恢复，请勿关闭应用", 55, false)); return release.Task; };
        task = (Task)run.Invoke(window, [action])!;
        PumpUntil(() => !cancel.IsEnabled);
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.Close();
        Require(!operationToken.IsCancellationRequested && window.IsVisible, "Critical restore commit blocks close and cancellation");
        release.SetResult("完成"); PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult();
    }

    private static void CheckFileMenu(FrameworkElement target, Application application)
    {
        var menu = target.ContextMenu;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
        try
        {
            PumpUntil(() => menu.IsVisible && menu.ActualWidth > 0);
            Require(menu.Style == application.FindResource("FileContextMenu"), "File menu uses the shared popup style");
            var items = menu.Items.Cast<MenuItem>().Where(item => item.IsVisible).ToList();
            Require(items.Any(item => item.Style == application.FindResource("FileMenuItem")), "Plain file menu items use the shared style");
            Require(items.Count(item => Equals(item.Header, "删除文件")) == 1,
                "Only the applicable deletion action is shown");
            var delete = items.Single(item => Equals(item.Header, "删除文件"));
            Require(Equals(((SolidColorBrush)delete.Foreground).Color, ((SolidColorBrush)application.FindResource("DangerBrush")).Color),
                $"The deletion action uses the danger foreground (actual: {delete.Foreground})");
            if (target is MaterialDesignThemes.Wpf.Card)
                Require(ReferenceEquals(delete.CommandParameter, target.DataContext), "The card menu acts on the file under the pointer");
        }
        finally
        {
            menu.IsOpen = false;
        }
    }

    private static void CheckRecycleSorting(DataGrid grid)
    {
        Require(grid.Columns.Any(c => Equals(c.Header, "清除时间")), "Recycle UI exposes the expiration column");
        Require(grid.Items.Cast<RecycledFile>().All(f => f.ExpiresAt == f.DeletedAtUtc.AddDays(30).ToLocalTime()),
            "Recycle expiration is thirty days after deletion");
        var onSorting = typeof(DataGrid).GetMethod("OnSorting", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var column in grid.Columns)
        {
            for (var click = 0; click < 2; click++)
            {
                var ascending = column.SortDirection != System.ComponentModel.ListSortDirection.Ascending;
                var previous = grid.ItemsSource;
                onSorting.Invoke(grid, [new DataGridSortingEventArgs(column)]);
                PumpUntil(() => !ReferenceEquals(previous, grid.ItemsSource));
                var rows = grid.Items.Cast<RecycledFile>().ToArray();
                Func<RecycledFile, IComparable> key = column.SortMemberPath switch
                {
                    nameof(RecycledFile.OriginalName) => f => f.OriginalName,
                    nameof(RecycledFile.RelativePath) => f => f.RelativePath,
                    nameof(RecycledFile.Size) => f => f.Size,
                    nameof(RecycledFile.ExpiresAt) => f => f.ExpiresAt,
                    _ => f => f.DeletedAtUtc
                };
                var comparer = Comparer<IComparable>.Create((a, b) => a is string text && b is string other
                    ? StringComparer.OrdinalIgnoreCase.Compare(text, other) : a.CompareTo(b));
                var expected = ascending ? rows.OrderBy(key, comparer) : rows.OrderByDescending(key, comparer);
                Require(rows.Select(f => (f.BatchId, f.RecordId)).SequenceEqual(expected.Select(f => (f.BatchId, f.RecordId))),
                    "Recycle column clicks toggle sorting by the actual field values");
                Require(column.SortDirection == (ascending ? System.ComponentModel.ListSortDirection.Ascending : System.ComponentModel.ListSortDirection.Descending),
                    "Recycle headers indicate the active sort direction");
            }
        }
        Require(CollectionViewSource.GetDefaultView(grid.ItemsSource).SortDescriptions.Count == 0,
            "Recycle sorting reloads globally instead of sorting only the displayed page");
    }

    private static void CheckDynamicExtensionChoices(MainViewModel vm, ComboBox extensionBox, string root)
    {
        var fixtures = new[]
        {
            new FileRecord { OriginalName = "extension-fixture.JpG", RelativePath = "extension-fixture.JpG", IsMissing = true },
            new FileRecord { OriginalName = "extension-fixture", RelativePath = "extension-fixture", IsMissing = true }
        };
        using (var db = new LibraryDbContext(root))
        {
            var created = db.Files.First().FileCreationTime;
            foreach (var file in fixtures) file.FileCreationTime = created;
            db.Files.AddRange(fixtures);
            db.SaveChanges();
        }
        Reload(vm);
        Require(extensionBox.Items.Cast<string>().SequenceEqual(new[] { "全部类型", "无扩展名", "JPG", "TXT" })
                && vm.ExtensionFilter == ".TXT" && extensionBox.Text == ".TXT" && vm.TotalFiles == 205,
            "Library changes update choices independently of the active query and preserve typed filters");
        foreach (var type in new[] { "JPG", "无扩展名" })
        {
            extensionBox.SelectedItem = type;
            PumpUntil(() => vm.ExtensionFilter == type);
            var filtering = vm.ApplyAdvancedFiltersCommand.ExecuteAsync(null);
            PumpUntil(() => filtering.IsCompleted && !vm.IsLoading);
            filtering.GetAwaiter().GetResult();
            Require(vm.TotalFiles == 1, "Selecting a dynamic extension or no-extension choice filters correctly");
        }
        using (var db = new LibraryDbContext(root))
        {
            var fixtureIds = fixtures.Select(f => f.Id).ToArray();
            db.Files.Where(f => fixtureIds.Contains(f.Id)).ExecuteDelete();
        }
        Reload(vm);
        Require(extensionBox.Items.Cast<string>().SequenceEqual(new[] { "全部类型", "TXT" })
                && vm.ExtensionFilter == "无扩展名" && extensionBox.Text == "无扩展名" && vm.TotalFiles == 0,
            "Removing the last files of a type removes its choice while preserving the active filter");
        vm.ExtensionFilter = ".TXT";
        var reset = vm.ApplyAdvancedFiltersCommand.ExecuteAsync(null);
        PumpUntil(() => reset.IsCompleted && !vm.IsLoading);
        reset.GetAwaiter().GetResult();
        Require(vm.TotalFiles == 205, "Original catalog and filter are restored after dynamic choice checks");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Capture(Window window, string name)
    {
        if (!Environment.GetCommandLineArgs().Contains("--screenshots")) return;
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory = Path.Combine(Path.GetTempPath(), "TagEverything-QA"); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".png");
        using var output = File.Create(path); encoder.Save(output);
        Console.WriteLine("Screenshot: " + path);
    }
    private static void Reload(MainViewModel vm)
    {
        var reload = vm.LoadFilesAsync();
        PumpUntil(() => reload.IsCompleted && !vm.IsLoading);
        reload.GetAwaiter().GetResult();
    }
    private static void PumpUntil(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start(); Dispatcher.PushFrame(frame);
            if (_unexpectedPrompt != null) throw _unexpectedPrompt;
            if (condition()) return;
        }
        throw new TimeoutException("WPF smoke condition timed out.");
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
