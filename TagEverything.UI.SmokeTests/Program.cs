using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
using Xabe.FFmpeg;
using ImageMagick;

internal static partial class Program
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
            CheckLabelMeasurement();
            if (args.Contains("--text-measurement-only")) return 0;
            string? mediaVideo = null;
            if (args.Contains("--media"))
            {
                var tools = Environment.GetEnvironmentVariable("TAGEVERYTHING_FFMPEG_DIR") ?? AppContext.BaseDirectory;
                Require(MetadataExtractionService.HasExecutablePair(tools), "Media smoke requires ffmpeg.exe and ffprobe.exe");
                var video = Path.Combine(root, "TagEverythingData", "three-frames.mp4");
                Directory.CreateDirectory(Path.GetDirectoryName(video)!);
                mediaVideo = video;
                var start = new ProcessStartInfo(Path.Combine(tools, "ffmpeg.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (var arg in new[] { "-f", "lavfi", "-i", "color=c=red:s=160x90:d=2:r=10",
                    "-f", "lavfi", "-i", "color=c=green:s=160x90:d=2:r=10", "-f", "lavfi", "-i", "color=c=blue:s=160x90:d=2:r=10",
                    "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]", "-map", "[v]", "-c:v", "mpeg4", "-q:v", "2", "-y", video }) start.ArgumentList.Add(arg);
                using var conversion = Process.Start(start)!;
                var log = conversion.StandardError.ReadToEnd(); conversion.WaitForExit();
                Require(conversion.ExitCode == 0, "Video fixture generation: " + log);
                var media = new CountingVideoMetadata(tools, Path.Combine(root, "ffmpeg-cache"));
                var analyzed = Task.Run(() => new ImportAnalysisService(new(), media).AnalyzeAsync(video)).GetAwaiter().GetResult();
                Require(analyzed.Thumbnail != null && DuplicateDetectionService.ReadHashes(analyzed.MetadataJson, analyzed.PHash).Count == 3,
                    "Three real video frames extracted");
                Require(media.Probes == 1, "Video metadata and preview share one media probe");
                var gallery = PreviewImagePack.Decode(analyzed.PreviewImagesData);
                Require(gallery.Count == 1 && Math.Abs(gallery[0].TimeSeconds!.Value - 3) < .01 && DominantChannel(gallery[0].Data) == 1,
                    "Default single video preview captures the middle green segment");
                Console.WriteLine("PASS FFmpeg media smoke: shared media probe, three-frame dHash and thumbnail.");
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
            services.AddSingleton<AppUpdateService>();
            services.AddDbContext<LibraryDbContext>((sp, o) => o.UseSqlite(LibraryDbContext.CreateConnectionString(
                sp.GetRequiredService<SettingsService>().Current.LibraryPath)), ServiceLifetime.Transient);
            services.AddSingleton<HashService>();
            services.AddSingleton(_ => mediaVideo == null ? new MetadataExtractionService() : new MetadataExtractionService(
                Environment.GetEnvironmentVariable("TAGEVERYTHING_FFMPEG_DIR") ?? AppContext.BaseDirectory, Path.Combine(root, "TagEverythingData", "ffmpeg-cache")));
            services.AddSingleton(sp => new ImportAnalysisService(sp.GetRequiredService<HashService>(),
                sp.GetRequiredService<MetadataExtractionService>(), () => settings.Current.VideoPreviewImageCount));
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
            if (mediaVideo != null) CheckVideoPreviewGeneration(provider, settings, root, mediaVideo);
            CheckPreviewRecovery(provider, root);
            var main = provider.GetRequiredService<MainWindow>();
            application.MainWindow = main;
            main.Width = 1100; main.Height = 700; main.Show();
            var vm = (MainViewModel)main.DataContext;
            PumpUntil(() => !vm.IsLoading && vm.TotalFiles == 205);
            if (args.Contains("--duplicates-only"))
            {
                CheckLibraryDuplicates(main, vm, root);
                main.Close();
                Console.WriteLine("PASS library duplicate organization smoke.");
                return 0;
            }
            if (args.Contains("--folder-import-only"))
            {
                CheckFolderImport(main, vm, root);
                main.Close();
                Console.WriteLine("PASS folder import: recursive discovery, confirmation and shared tags.");
                return 0;
            }
            if (args.Contains("--updates-only"))
            {
                CheckApplicationUpdates(main);
                main.Close();
                return 0;
            }
            if (args.Contains("--recycle-only"))
            {
                CheckEmptyRecycleBin(main, root);
                main.Close();
                return 0;
            }
            if (args.Contains("--preview-only"))
            {
                CheckResultsPreview(vm);
                CheckQuickPreview(main, vm, root);
                main.Close();
                return 0;
            }
            if (args.Contains("--selection-only"))
            {
                CheckTileCentering(main, vm);
                CheckDragSelectionBounds(main, vm);
                CheckDragSelectionScrolling(main, vm);
                var selectionTiles = (ListBox)main.FindName("FilesListBox");
                selectionTiles.ScrollIntoView(selectionTiles.Items[99]);
                main.UpdateLayout();
                PumpUntil(() => selectionTiles.ItemContainerGenerator.ContainerFromIndex(99) != null
                    && selectionTiles.ItemContainerGenerator.ContainerFromIndex(0) == null);
                main.Close();
                Console.WriteLine("PASS selection-only smoke.");
                return 0;
            }
            CheckWorkspaceAppearance(main, vm, settings, root);
            if (args.Contains("--appearance-only"))
            {
                main.Close();
                return 0;
            }
            CheckStatusFilters(main, vm);
            CheckResultsPreview(vm);
            CheckTagVirtualization(main, vm, root);
            CheckEditTagSuggestions(main, root);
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
            CheckApplicationUpdates(main);
            CheckSettingsLibraryMaintenance(main, vm, root);
            CheckQuickPreview(main, vm, root);
            CheckDuplicatePreviews(main, vm, root);
            CheckTileCentering(main, vm);
            CheckDragSelectionBounds(main, vm);
            CheckDragSelectionScrolling(main, vm);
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
            var markedSort = ((Button)main.FindName("SortButton")).ContextMenu.Items.OfType<MenuItem>()
                .Where(item => item.IsChecked).Select(item => (string)item.Tag);
            Require(markedSort.SequenceEqual(["Name", "Ascending"]), "Sorting by a column also updates the sort menu");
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
            var bulkImport = (Task)runImports.Invoke(main, [bulkPaths, false, bulkDialog.Options, false])!;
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
            CheckEmptyRecycleBin(main, root);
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
            using (AcquireLibraryWriteLock(root))
            {
                var canceledImport = (Task)runImports.Invoke(main, [canceledPaths, false, new BatchImportOptions(["cancel-tags"], false), false])!;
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
                var seed = (Task)runImports.Invoke(main, [new[] { retryPaths[i] }, false, new BatchImportOptions([$"group-{i}"], false), false])!;
                PumpUntil(() => seed.IsCompleted); seed.GetAwaiter().GetResult();
                File.WriteAllText(retryPaths[i], "retry group unique " + i);
            }
            Require(vm.FailedImportsCount == 2, "Two retry groups have separate saved tag options");
            using (AcquireLibraryWriteLock(root))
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
            using (AcquireLibraryWriteLock(root))
            {
                Func<Task<string>> backupAction = async () =>
                {
                    await new LibraryBackupService().CreateAsync(root, Path.Combine(root, "TagEverythingData", "..", "smoke.tagbackup"));
                    return "测试备份已完成";
                };
                backupTask = (Task)maintenance.Invoke(settingsWindow, [backupAction])!;
                Require(!((StackPanel)settingsWindow.FindName("SettingsBody")).IsEnabled, "Backup disables conflicting settings changes");
            }
            PumpUntil(() => backupTask.IsCompleted, TimeSpan.FromMinutes(2)); backupTask.GetAwaiter().GetResult();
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
            Task? previewRestore = null;
            try
            {
                previewRestore = (Task)typeof(SettingsWindow).GetMethod("RestoreBackupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(settingsWindow, [Path.Combine(root, "smoke.tagbackup")])!;
                // This verifies every file in the backup; shared CI disks can take longer than a UI transition.
                PumpUntil(() => previewRestore.IsCompleted, TimeSpan.FromMinutes(2)); previewRestore.GetAwaiter().GetResult();
            }
            finally
            {
                dismissPreview.Stop();
                if (previewRestore is { IsCompleted: false })
                {
                    // Closing requests cancellation. Drain the operation before fixture deletion so
                    // an open verification stream cannot hide the original failure with a sharing violation.
                    settingsWindow.Close();
                    PumpUntil(() => previewRestore.IsCompleted, TimeSpan.FromSeconds(30));
                }
            }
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
            using (AcquireLibraryWriteLock(newLibrary))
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
            Console.WriteLine($"PASS WPF smoke: menus, settings library maintenance/cancellation, virtualization ({realized}/100), selection/scroll retention, global sorting, advanced filters/validation, tag rename/merge, preview process fallback, bulk import/cancel/retry/shared tags, recycle restore, backup preview, settings persistence, library switch, shutdown.");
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

    private static int DominantChannel(ReadOnlyMemory<byte> data)
    {
        using var image = new MagickImage(data.ToArray());
        using var pixels = image.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.RGB)!;
        return Enumerable.Range(0, 3).MaxBy(i => rgb[i]);
    }

    private static void CheckVideoPreviewGeneration(ServiceProvider provider, SettingsService settings, string root, string source)
    {
        var original = settings.Current.VideoPreviewImageCount;
        try
        {
            Task.Run(async () =>
            {
                var library = Path.Combine(root, "TagEverythingData", "video-gallery-library");
                await new LibrarySwitchService(new()).InitializeAsync(library);
                var analysis = provider.GetRequiredService<ImportAnalysisService>();
                settings.Current.VideoPreviewImageCount = 1;
                var context = await analysis.AnalyzeAsync(source);
                var operations = new LibraryOperationsService();
                var imported = await operations.ImportAsync(library, context, ["video"]);
                Require(PreviewImagePack.Decode(imported.PreviewImagesData).Count == 1, "Import uses the configured single preview");
                var visual = DuplicateDetectionService.ReadHashes(context.MetadataJson, context.PHash).ToArray();
                using var monitor = new LibraryMonitorService(library, analysis);
                try
                {
                    settings.Current.VideoPreviewImageCount = 2;
                    await monitor.ReconcileAsync(true, null);
                    await using (var db = new LibraryDbContext(library))
                    {
                        var file = await db.Files.Include(f => f.Tags).SingleAsync();
                        var frames = PreviewImagePack.Decode(file.PreviewImagesData);
                        Require(frames.Count == 2 && Math.Abs(frames[0].TimeSeconds!.Value - 2) < .01 && Math.Abs(frames[1].TimeSeconds!.Value - 4) < .01,
                            "Deep check uses one-third and two-thirds for two previews");
                        Require(DominantChannel(frames[0].Data) == 1 && DominantChannel(frames[1].Data) == 2 && DominantChannel(file.Thumbnail!) == 1,
                            "Actual captured frame colors and catalog cover match the requested video positions");
                        Require(DuplicateDetectionService.ReadHashes(file.MetadataJson, file.PHash).SequenceEqual(visual), "Preview count does not change similarity features");
                        var metadata = Newtonsoft.Json.Linq.JObject.Parse(file.MetadataJson);
                        metadata["PreviewStatus"] = "Failed";
                        metadata["PreviewError"] = Newtonsoft.Json.Linq.JObject.FromObject(new MediaPreviewError("DecodeFailed", "retry video", true));
                        file.MetadataJson = metadata.ToString(); file.PreviewImagesData = null; file.Thumbnail = null;
                        await db.SaveChangesAsync();
                    }
                    settings.Current.VideoPreviewImageCount = 3;
                    await monitor.RetryFailedPreviewsAsync();
                    await using (var db = new LibraryDbContext(library))
                    {
                        var file = await db.Files.Include(f => f.Tags).SingleAsync();
                        var frames = PreviewImagePack.Decode(file.PreviewImagesData);
                        Require(frames.Count == 3 && frames.Select(f => f.TimeSeconds!.Value).SequenceEqual(new[] { 1.5, 3, 4.5 })
                            && frames.Select(f => DominantChannel(f.Data)).SequenceEqual(new[] { 0, 1, 2 }),
                            "Preview repair uses the current setting and captures all three actual video segments");
                        Require(DominantChannel(file.Thumbnail!) == 0 && file.Tags.Single().Name == "video", "The catalog cover is the first repaired preview and tags survive");
                        Require(DuplicateDetectionService.ReadHashes(file.MetadataJson, file.PHash).SequenceEqual(visual), "Repair retains stable similarity samples");
                    }
                }
                finally { await monitor.StopAsync(); }
                Console.WriteLine("PASS video gallery: setting-driven import/deep check/repair, exact sample times, first-image cover, stable similarity.");
            }).GetAwaiter().GetResult();
        }
        finally { settings.Current.VideoPreviewImageCount = original; }
    }

    private static byte[] PreviewFixture(byte red, byte green, byte blue)
    {
        var pixels = new byte[320 * 180 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = blue; pixels[i + 1] = green; pixels[i + 2] = red; pixels[i + 3] = 255; }
        var bitmap = BitmapSource.Create(320, 180, 96, 96, PixelFormats.Bgra32, null, pixels, 320 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream(); encoder.Save(output); return output.ToArray();
    }

    private static void CheckStatusFilters(MainWindow main, MainViewModel vm)
    {
        void InvokeChip(Button chip)
        {
            System.Windows.Automation.Provider.IInvokeProvider peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(chip);
            peer.Invoke();
            PumpUntil(() => !chip.IsVisible && !vm.IsLoading);
        }

        var untagged = (System.Windows.Controls.Primitives.ToggleButton)main.FindName("UntaggedFilterButton");
        var missing = (System.Windows.Controls.Primitives.ToggleButton)main.FindName("MissingFilterButton");
        var untaggedChip = (Button)main.FindName("UntaggedFilterChip");
        var missingChip = (Button)main.FindName("MissingFilterChip");
        var untaggedCount = (TextBlock)main.FindName("UntaggedFilterCount");
        var missingCount = (TextBlock)main.FindName("MissingFilterCount");
        Require(!untaggedChip.IsVisible && !missingChip.IsVisible, "Inactive status filters take no space in the search box");
        Require(untaggedCount.Text == "205" && missingCount.Text == "0", "Status filters display counts for the whole library");
        var filter = vm.ToggleMissingCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        Require(missing.IsChecked == true && missingChip.IsVisible && !untaggedChip.IsVisible && vm.TotalFiles == 0,
            "Missing filter shows only its own chip and excludes available files");
        filter = vm.ToggleUntaggedCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        Require(untagged.IsChecked == true && missing.IsChecked == true && untaggedChip.IsVisible && missingChip.IsVisible,
            "Status filters can be active together");
        vm.SearchTags.Add("22");
        Reload(vm);
        Capture(main, "sidebar-status-filters");
        InvokeChip(missingChip);
        Require(missing.IsChecked == false && untagged.IsChecked == true && untaggedChip.IsVisible && vm.SearchTags.SequenceEqual(["22"]),
            "Removing the missing chip preserves the other filter and ordinary tags");
        vm.RemoveSearchTagCommand.Execute("22");
        PumpUntil(() => !vm.IsLoading);
        Require(untaggedChip.IsVisible && vm.TotalFiles == 205, "Removing an ordinary tag preserves the untagged filter");
        InvokeChip(untaggedChip);
        Require(untagged.IsChecked == false && !vm.HasFilters, "Removing the last chip clears its sidebar toggle");
        filter = vm.ToggleMissingCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        filter = vm.ToggleMissingCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        Require(!missingChip.IsVisible && vm.TotalFiles == 205, "Toggling off from the sidebar removes the chip");
        filter = vm.ToggleMissingCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        filter = vm.ToggleUntaggedCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        filter = vm.ClearFiltersCommand.ExecuteAsync(null);
        PumpUntil(() => filter.IsCompleted && !vm.IsLoading);
        Require(!vm.HasFilters && untagged.IsChecked == false && missing.IsChecked == false &&
            !untaggedChip.IsVisible && !missingChip.IsVisible && vm.TotalFiles == 205,
            "Clear filters removes both chips and restores the toggles and catalog");
    }

    private static void CheckResultsPreview(MainViewModel vm)
    {
        var firstFile = vm.Files[^1];
        var load = vm.NextPageCommand.ExecuteAsync(null);
        PumpUntil(() => load.IsCompleted && !vm.IsLoading);
        var secondFile = vm.Files[0];
        load = vm.PreviousPageCommand.ExecuteAsync(null);
        PumpUntil(() => load.IsCompleted && !vm.IsLoading);
        Exception? failure = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var preview = Application.Current.Windows.OfType<QuickPreviewWindow>().FirstOrDefault();
            if (preview == null || preview.FindName("NextFileButton") is not Button { IsEnabled: true } next) return;
            timer.Stop();
            try
            {
                var fileName = (TextBlock)preview.FindName("FileNameText");
                Require(fileName.Text == firstFile.DisplayName, "Preview begins on the selected result");
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => next.IsEnabled && fileName.Text == secondFile.DisplayName);
                var previous = (Button)preview.FindName("PreviousFileButton");
                previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => next.IsEnabled && fileName.Text == firstFile.DisplayName);
            }
            catch (Exception ex) { failure = ex; }
            finally { ClosePreviewCompletely(preview); }
        };
        timer.Start();
        try { vm.PreviewFileCommand.Execute(vm.Files.Single(f => f.Id == firstFile.Id)); }
        finally { timer.Stop(); }
        if (failure != null) throw failure;
        Require(vm.CurrentPage == 1, "Preview navigation keeps the catalog's current page");
    }

    private static void CheckQuickPreview(MainWindow main, MainViewModel vm, string root)
    {
        var target = vm.Files[0];
        var first = PreviewFixture(220, 70, 70);
        var gallery = PreviewImagePack.Encode([new(first, 1), new(PreviewFixture(60, 180, 90), 2), new(PreviewFixture(70, 100, 220), 3)]);
        byte[]? previousThumbnail; byte[]? previousGallery; string previousMetadata; bool wasMissing;
        using (var db = new LibraryDbContext(root))
        {
            var stored = db.Files.Single(f => f.Id == target.Id);
            previousThumbnail = stored.Thumbnail; previousGallery = stored.PreviewImagesData; previousMetadata = stored.MetadataJson; wasMissing = stored.IsMissing;
            stored.Thumbnail = first; stored.PreviewImagesData = gallery; stored.MetadataJson = "{\"PreviewImageCount\":3}";
            db.SaveChanges();
        }
        var list = (ListBox)main.FindName("FilesListBox"); var grid = (DataGrid)main.FindName("FilesDataGrid");
        try
        {
            Reload(vm); list.SelectedItem = target; main.UpdateLayout();
            Require(vm.SelectedFilesCount == 1, "Quick preview begins with one selected card");
            var checkedNavigation = false;
            void RunAndCheck(Action open, int expectedCount = 3, Action<QuickPreviewWindow>? closeSingle = null)
            {
                Exception? failure = null;
                var inspection = main.Dispatcher.InvokeAsync(() =>
                {
                    var window = Application.Current.Windows.OfType<QuickPreviewWindow>().Single();
                    try
                    {
                        var overview = (ListBox)window.FindName("OverviewImages");
                        var image = (Image)window.FindName("PreviewImageView");
                        PumpUntil(() => window.PreviewCount == expectedCount && overview.Items.Count == expectedCount);
                        Require(window.Title.StartsWith("预览 · ", StringComparison.Ordinal), "The preview window uses the shortened name");
                        if (expectedCount == 1)
                        {
                            Require(!window.IsOverview && image.Source != null && window.CurrentPreviewNumber == 1,
                                "A single saved preview or thumbnail fallback opens directly in detail");
                            Require(!((TextBlock)window.FindName("PreviewHint")).Text.Contains("总览"),
                                "Single-image instructions describe closing the preview directly");
                            Capture(window, "single-preview");
                            if (closeSingle != null) closeSingle(window);
                            else RaiseKey(window, Key.Escape);
                            Require(!window.IsVisible, "Closing a single-image preview exits without an overview");
                            return;
                        }
                        Require(window.IsOverview && image.Source == null, "Preview always starts with all images in the overview");
                        Capture(window, "preview-overview");
                        ClickOverviewImage(window, expectedCount - 1);
                        Require(window.CurrentPreviewNumber == expectedCount && image.Source != null,
                            "Clicking a thumbnail opens that exact image");
                        window.Close();
                        Require(window.IsVisible && window.IsOverview && overview.SelectedIndex == expectedCount - 1,
                            "The title-bar close returns to the overview and retains the current image");
                        ClickOverviewImage(window, 0);
                        ((Button)window.FindName("ClosePreviewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Require(window.IsOverview && window.IsVisible, "The detail close button returns to the overview");
                        ClickOverviewImage(window, 0);
                        Require(window.CurrentPreviewNumber == 1 && !((Button)window.FindName("PreviousImageButton")).IsEnabled,
                            "The first overview thumbnail opens the first saved image");
                        if (expectedCount > 1)
                        {
                            if (!checkedNavigation)
                            {
                                CheckPreviewNavigation(window);
                                CheckPreviewZoomAndPan(window);
                                checkedNavigation = true;
                            }
                            ((Button)window.FindName("NextImageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Require(window.CurrentPreviewNumber == 2, "Next button changes the preview image");
                            RaiseKey(window, Key.Right);
                            Require(window.CurrentPreviewNumber == 3 && !((Button)window.FindName("NextImageButton")).IsEnabled, "Right arrow reaches the last image without wrapping");
                            RaiseKey(window, Key.Left); Require(window.CurrentPreviewNumber == 2, "Left arrow goes to the previous image");
                            Capture(window, "quick-preview");
                        }
                        RaiseKey(window, Key.Escape);
                        Require(window.IsVisible && window.IsOverview, "Escape returns from detail to the overview");
                        RaiseKey(window, Key.Escape);
                        Require(!window.IsVisible, "Escape closes the overview");
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { ClosePreviewCompletely(window); }
                });
                open(); inspection.GetAwaiter().GetResult();
                if (failure != null) throw failure;
            }
            list.Focus();
            RunAndCheck(() => RaiseKey(list, Key.Space));
            list.SelectedItems.Add(vm.Files[1]);
            RaiseKey(list, Key.Space);
            Require(!Application.Current.Windows.OfType<QuickPreviewWindow>().Any(), "Multiple selection does not open a single-file preview");
            list.UnselectAll(); list.SelectedItem = target;
            var card = Descendants<MaterialDesignThemes.Wpf.Card>(list).First(c => c.DataContext == target);
            var menu = card.ContextMenu; menu.PlacementTarget = card; menu.IsOpen = true;
            PumpUntil(() => menu.IsVisible);
            var preview = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "预览"));
            Require(ReferenceEquals(preview.CommandParameter, target), "Card quick preview targets the clicked file");
            RunAndCheck(() => preview.Command.Execute(preview.CommandParameter)); menu.IsOpen = false;
            vm.IsListView = true; main.UpdateLayout(); grid.SelectedItem = target; grid.Focus();
            RunAndCheck(() => RaiseKey(grid, Key.Space));
            var search = (TextBox)main.FindName("SearchBox"); search.Focus(); RaiseKey(search, Key.Space);
            Require(!Application.Current.Windows.OfType<QuickPreviewWindow>().Any(), "Space in the search box does not open quick preview");
            using (var db = new LibraryDbContext(root))
                db.Files.Where(f => f.Id == target.Id).ExecuteUpdate(s => s.SetProperty(f => f.PreviewImagesData,
                    PreviewImagePack.Encode(new[] { new PreviewImage(first, 1) })));
            RunAndCheck(() => vm.PreviewFileCommand.Execute(target), 1,
                window => ((Button)window.FindName("ClosePreviewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            RunAndCheck(() => vm.PreviewFileCommand.Execute(target), 1, window => window.Close());
            RunAndCheck(() => vm.PreviewFileCommand.Execute(target), 1, window => RaiseKey(window, Key.Space));
            using (var db = new LibraryDbContext(root))
                db.Files.Where(f => f.Id == target.Id).ExecuteUpdate(s => s.SetProperty(f => f.PreviewImagesData, (byte[]?)null));
            RunAndCheck(() => vm.PreviewFileCommand.Execute(target), 1);
            CheckPreviewOverviewVariants(main, target, root, first);
            using (var db = new LibraryDbContext(root))
                db.Files.Where(f => f.Id == target.Id).ExecuteUpdate(s => s.SetProperty(f => f.Thumbnail, (byte[]?)null)
                    .SetProperty(f => f.PreviewImagesData, (byte[]?)null).SetProperty(f => f.IsMissing, true));
            var empty = new QuickPreviewWindow(target, root) { Owner = main }; empty.Show();
            PumpUntil(() => ((TextBlock)empty.FindName("PositionText")).Text == "0 张预览图");
            Require(empty.PreviewCount == 0 && !((Button)empty.FindName("NextImageButton")).IsEnabled, "Missing files without previews have a clear empty state");
            empty.Close();
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<QuickPreviewWindow>().ToArray()) ClosePreviewCompletely(window);
            using (var db = new LibraryDbContext(root))
                db.Files.Where(f => f.Id == target.Id).ExecuteUpdate(s => s.SetProperty(f => f.Thumbnail, previousThumbnail)
                    .SetProperty(f => f.PreviewImagesData, previousGallery).SetProperty(f => f.MetadataJson, previousMetadata).SetProperty(f => f.IsMissing, wasMissing));
            grid.UnselectAll(); list.UnselectAll(); vm.IsListView = false; Reload(vm);
        }
    }

    private static void RaiseKey(UIElement target, Key key) => target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
        PresentationSource.FromVisual(target)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });

    private static void CheckPreviewNavigation(QuickPreviewWindow window)
    {
        var area = (Grid)window.FindName("PreviewArea");
        var left = (Border)window.FindName("PreviousNavigationZone");
        var right = (Border)window.FindName("NextNavigationZone");
        var previous = (Button)window.FindName("PreviousImageButton");
        var next = (Button)window.FindName("NextImageButton");
        window.UpdateLayout();
        var previousCenter = previous.TranslatePoint(new Point(previous.ActualWidth / 2, previous.ActualHeight / 2), area);
        var nextCenter = next.TranslatePoint(new Point(next.ActualWidth / 2, next.ActualHeight / 2), area);
        Require(Math.Abs(left.ActualWidth - area.ActualWidth / 10) < 1 && Math.Abs(right.ActualWidth - area.ActualWidth / 10) < 1
            && previousCenter.X < area.ActualWidth / 10 && nextCenter.X > area.ActualWidth * .9
            && Math.Abs(previousCenter.Y - area.ActualHeight / 2) < 1 && Math.Abs(nextCenter.Y - area.ActualHeight / 2) < 1,
            "Arrow buttons sit at the vertical center of the preview's outer tenths");
        var originalWidth = window.Width;
        window.Width = window.MinWidth; window.UpdateLayout();
        var previousBounds = previous.TransformToAncestor(left).TransformBounds(new Rect(0, 0, previous.ActualWidth, previous.ActualHeight));
        var nextBounds = next.TransformToAncestor(right).TransformBounds(new Rect(0, 0, next.ActualWidth, next.ActualHeight));
        Require(previousBounds.Left >= 0 && previousBounds.Right <= left.ActualWidth + .01
            && nextBounds.Left >= 0 && nextBounds.Right <= right.ActualWidth + .01,
            "Arrow buttons remain inside the ten-percent trigger zones at the minimum window width");
        window.Width = originalWidth; window.UpdateLayout();
        Require(previous.Content is MaterialDesignThemes.Wpf.PackIcon && next.Content is MaterialDesignThemes.Wpf.PackIcon
            && ((SolidColorBrush)previous.Foreground).Color == Color.FromRgb(0x6B, 0x74, 0x85),
            "Navigation uses icons and the unavailable previous arrow is gray");
        void Boundary(UIElement zone, RoutedEvent mouseEvent) => zone.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = mouseEvent });
        void WaitFor(double milliseconds)
        {
            var clock = Stopwatch.StartNew(); PumpUntil(() => clock.Elapsed.TotalMilliseconds >= milliseconds);
        }
        Boundary(left, Mouse.MouseLeaveEvent); Boundary(right, Mouse.MouseLeaveEvent);
        var timeout = Stopwatch.StartNew();
        PumpUntil(() => previous.Visibility == Visibility.Hidden && next.Visibility == Visibility.Hidden);
        Require(timeout.Elapsed.TotalMilliseconds >= 1900 && timeout.Elapsed.TotalMilliseconds < 2900,
            "The shared arrow timeout lasts two seconds");
        Boundary(left, Mouse.MouseEnterEvent);
        Require(previous.IsVisible && next.IsVisible, "Entering the left tenth reveals both arrows together");
        WaitFor(2200);
        Require(previous.IsVisible && next.IsVisible && !previous.IsEnabled, "Both arrows stay visible while hovering the left zone, including the disabled arrow");
        Boundary(left, Mouse.MouseLeaveEvent); Boundary(right, Mouse.MouseEnterEvent);
        RaiseKey(window, Key.Right);
        WaitFor(2200);
        Require(previous.IsVisible && next.IsVisible, "Hovering the right zone also keeps both arrows visible past the timeout");
        RaiseKey(window, Key.End);
        Require(previous.IsVisible && next.IsVisible && !next.IsEnabled && ((SolidColorBrush)next.Foreground).Color == Color.FromRgb(0x6B, 0x74, 0x85),
            "The final image's next arrow turns gray while remaining visible in its zone");
        Boundary(right, Mouse.MouseLeaveEvent);
        WaitFor(1500);
        RaiseKey(window, Key.Left);
        Require(window.CurrentPreviewNumber == 2, "The countdown reset check switches to the preceding image");
        WaitFor(800);
        Require(previous.IsVisible && next.IsVisible, "Switching images restarts both grace periods instead of keeping the old deadlines");
        PumpUntil(() => previous.Visibility == Visibility.Hidden && next.Visibility == Visibility.Hidden);
        Boundary(right, Mouse.MouseEnterEvent);
        Require(previous.IsVisible && next.IsVisible, "Returning to either zone reveals both hidden arrows immediately");
        Boundary(right, Mouse.MouseLeaveEvent);
        RaiseKey(window, Key.Home);
        Capture(window, "quick-preview-navigation");
    }

    private static void CheckPreviewZoomAndPan(QuickPreviewWindow window)
    {
        var area = (Grid)window.FindName("PreviewArea");
        var viewport = (Canvas)window.FindName("ImageViewport");
        var image = (Image)window.FindName("PreviewImageView");
        var zoom = (ScaleTransform)window.FindName("PreviewZoom");
        var pan = (TranslateTransform)window.FindName("PreviewPan");
        var reset = (Button)window.FindName("ResetZoomButton");
        void Wheel(int delta)
        {
            var e = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            area.RaiseEvent(e); Require(e.Handled, "The preview consumes wheel input for zooming");
        }
        void RaiseMouseButton(RoutedEvent mouseEvent) => area.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = mouseEvent });
        var move = typeof(QuickPreviewWindow).GetMethod("UpdatePan", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void CheckCoveredViewport()
        {
            var bounds = image.TransformToAncestor(viewport).TransformBounds(new Rect(0, 0, image.Width, image.Height));
            Require(bounds.Left <= .01 && bounds.Top <= .01 && bounds.Right >= viewport.ActualWidth - .01 && bounds.Bottom >= viewport.ActualHeight - .01,
                "Panning cannot move the enlarged image past its edges and expose an empty viewport");
        }
        Require(Math.Abs(zoom.ScaleX - 1) < .001 && Equals(reset.Content, "100%"), "Every preview starts at fit-to-window 100 percent");
        Wheel(120); Require(Math.Abs(zoom.ScaleX - 1.1) < .001 && Math.Abs(zoom.ScaleY - 1.1) < .001, "Wheel up enlarges the preview");
        Wheel(120000); Require(zoom.ScaleX == 5 && Equals(reset.Content, "500%"), "Zoom clamps at 500 percent");
        Wheel(-120000); Require(zoom.ScaleX == .5 && Equals(reset.Content, "50%") && Math.Abs(pan.X) < .001 && Math.Abs(pan.Y) < .001,
            "Zoom clamps at 50 percent and smaller images stay centered");
        reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(zoom.ScaleX == 1 && Math.Abs(pan.X) < .001 && Math.Abs(pan.Y) < .001, "Clicking the percentage restores fit and center");
        Wheel(1200);
        Require(ReferenceEquals(area.Cursor, Cursors.SizeAll), "An enlarged, draggable image uses the Windows move cursor");
        var start = Mouse.GetPosition(area); var before = new Vector(pan.X, pan.Y);
        var delta = new Vector(before.X > 0 ? -75 : 75, before.Y > 0 ? -45 : 45);
        RaiseMouseButton(UIElement.PreviewMouseLeftButtonDownEvent);
        Require(area.IsMouseCaptured, "Dragging captures the mouse so it can continue outside the viewport");
        Require(ReferenceEquals(area.Cursor, Cursors.SizeAll), "Dragging uses the Windows move cursor");
        move.Invoke(window, [start + delta]);
        Require(Math.Abs(pan.X - before.X - delta.X) < .01 && Math.Abs(pan.Y - before.Y - delta.Y) < .01
            && window.CurrentPreviewNumber == 1, "Dragging moves the current image without switching previews");
        move.Invoke(window, [start + new Vector(100000, -100000)]); CheckCoveredViewport();
        RaiseMouseButton(UIElement.PreviewMouseLeftButtonUpEvent);
        Require(!area.IsMouseCaptured, "Releasing the mouse ends dragging");
        Require(ReferenceEquals(area.Cursor, Cursors.SizeAll), "Releasing the drag retains the Windows move cursor");
        before = new(pan.X, pan.Y); move.Invoke(window, [start]);
        Require(pan.X == before.X && pan.Y == before.Y, "Mouse movement after release no longer pans the image");
        RaiseMouseButton(UIElement.PreviewMouseLeftButtonDownEvent); Mouse.Capture(null);
        Require(!area.IsMouseCaptured, "Losing mouse capture safely ends dragging");
        Require(ReferenceEquals(area.Cursor, Cursors.SizeAll), "Losing capture retains the Windows move cursor");
        before = new(pan.X, pan.Y); move.Invoke(window, [start]);
        Require(pan.X == before.X && pan.Y == before.Y, "A lost capture does not leave the image in a stuck drag state");
        var width = window.Width; var height = window.Height;
        window.Width += 80; window.Height += 30; window.UpdateLayout();
        Require(zoom.ScaleX == 2, "Resizing the preview retains its zoom level"); CheckCoveredViewport();
        window.Width = width; window.Height = height; window.UpdateLayout();
        Capture(window, "quick-preview-zoomed");
        RaiseKey(window, Key.Right);
        Require(window.CurrentPreviewNumber == 2 && zoom.ScaleX == 1 && Math.Abs(pan.X) < .001 && Math.Abs(pan.Y) < .001,
            "Switching images resets zoom and pan to fit and center");
        Require(ReferenceEquals(area.Cursor, Cursors.Arrow), "A fit-to-window image returns to the standard cursor");
        RaiseKey(window, Key.Left);
    }

    private static void CheckDuplicatePreviews(MainWindow main, MainViewModel vm, string root)
    {
        var id = vm.Files[0].Id;
        var store = App.ServiceProvider.GetRequiredService<ThumbnailStoreService>();
        byte[]? original;
        FileRecord existing;
        using (var db = new LibraryDbContext(root))
        {
            existing = db.Files.AsNoTracking().Single(f => f.Id == id);
            original = existing.Thumbnail;
            db.Files.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.Thumbnail, PreviewFixture(80, 120, 210)));
        }
        var source = Path.Combine(root, "TagEverythingData", "comparison-incoming.txt"); File.WriteAllText(source, "comparison");
        var incoming = new FileImportContext { FilePath = source, FileHash = existing.Hash, Size = existing.Size,
            Thumbnail = PreviewFixture(70, 170, 120), CreationTime = existing.FileCreationTime, LastWriteTime = existing.FileModificationTime };
        DuplicateComparisonWindow? window = null;
        try
        {
            existing.Thumbnail = null; store.ClearCache();
            window = new DuplicateComparisonWindow(existing, incoming) { Owner = main }; window.Show();
            var left = (FilePreview)window.FindName("ExistingPreview"); var right = (FilePreview)window.FindName("IncomingPreview");
            PumpUntil(() => Descendants<Image>(left).Single().Source != null && Descendants<Image>(right).Single().Source != null);
            Require(left.RecordId == id && right.RecordId == 0 && left.FilePath == Path.Combine(root, existing.RelativePath) && right.FilePath == source,
                "Duplicate comparison binds the existing record and actual incoming path");
            Require(Descendants<TextBlock>(window).Any(t => t.Text == existing.OriginalName), "Duplicate comparison binds metadata after initialization");
            Capture(window, "duplicate-thumbnails"); window.Close();
            using (var db = new LibraryDbContext(root)) db.Files.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.Thumbnail, (byte[]?)null));
            store.ClearCache(); existing.Thumbnail = [1, 2, 3]; incoming.Thumbnail = null;
            window = new DuplicateComparisonWindow(existing, incoming) { Owner = main }; window.Show();
            left = (FilePreview)window.FindName("ExistingPreview"); right = (FilePreview)window.FindName("IncomingPreview");
            PumpUntil(() => left.IsLoaded && right.IsLoaded);
            var wait = Stopwatch.StartNew(); PumpUntil(() => wait.ElapsedMilliseconds > 400);
            Require((Descendants<Image>(left).Single().Source != null || Descendants<MaterialDesignThemes.Wpf.PackIcon>(left).Any(i => i.IsVisible))
                && (Descendants<Image>(right).Single().Source != null || Descendants<MaterialDesignThemes.Wpf.PackIcon>(right).Any(i => i.IsVisible)),
                "Missing or corrupt duplicate thumbnails always fall back to a system preview or visible file icon");
            Capture(window, "duplicate-file-icons");
        }
        finally
        {
            window?.Close();
            using var db = new LibraryDbContext(root);
            db.Files.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.Thumbnail, original));
            store.ClearCache();
        }
    }

    private static void CheckTileCentering(MainWindow main, MainViewModel vm)
    {
        var tiles = (ListBox)main.FindName("FilesListBox");
        var oldWidth = main.Width; var oldView = vm.IsListView;
        try
        {
            vm.IsListView = false; main.UpdateLayout();
            var viewer = Descendants<ScrollViewer>(tiles).First();
            foreach (var width in new[] { 1100d, 1280d, 1500d })
            {
                main.Width = width; main.UpdateLayout();
                viewer.ScrollToVerticalOffset(0); viewer.UpdateLayout();
                var panel = Descendants<VirtualizingTilePanel>(tiles).Single();
                var firstRow = Descendants<ListBoxItem>(panel)
                    .Where(item => tiles.ItemContainerGenerator.IndexFromContainer(item) >= 0)
                    .Select(item => (Item: item, Index: tiles.ItemContainerGenerator.IndexFromContainer(item)))
                    .Where(pair => Math.Abs(panel.GetItemBounds(pair.Index).Top - panel.GetItemBounds(0).Top) < .5)
                    .Select(pair => (Pair: pair, Rect: pair.Item.TransformToVisual(panel).TransformBounds(new Rect(pair.Item.RenderSize))))
                    .OrderBy(pair => pair.Rect.Left).ToArray();
                Require(firstRow.Length > 0, "A centered grid realizes its first row");
                var leftGap = firstRow[0].Rect.Left;
                var rightGap = panel.ViewportWidth - firstRow[^1].Rect.Right;
                Capture(main, $"cards-centered-{width:0}");
                Require(Math.Abs(leftGap - rightGap) <= 1 / VisualTreeHelper.GetDpi(panel).DpiScaleX + .01,
                    $"Card grid is centered within one physical pixel at width {width}: left={leftGap}, right={rightGap}");
                foreach (var pair in firstRow)
                {
                    var slot = panel.GetItemBounds(pair.Pair.Index);
                    Require(Math.Abs(pair.Rect.Left - slot.Left - pair.Pair.Item.Margin.Left) < .5,
                        "Selection item bounds share the centered card layout coordinates");
                }
            }
        }
        finally { main.Width = oldWidth; vm.IsListView = oldView; main.UpdateLayout(); }
    }

    private static void CheckDragSelectionBounds(MainWindow main, MainViewModel vm)
    {
        var canvas = (Canvas)main.FindName("SelectionCanvas");
        var box = (System.Windows.Shapes.Rectangle)main.FindName("SelectionBox");
        var grid = (Grid)main.FindName("MainGrid");
        var tiles = (ListBox)main.FindName("FilesListBox"); var rows = (DataGrid)main.FindName("FilesDataGrid");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var begin = typeof(MainWindow).GetMethod("BeginDragSelection", flags)!;
        var update = typeof(MainWindow).GetMethod("UpdateDragSelection", flags)!;
        var getBounds = typeof(MainWindow).GetMethod("GetSelectionBounds", flags)!;
        var end = typeof(MainWindow).GetMethod("EndDrag", flags)!;
        try
        {
            main.Activate();
            foreach (var listView in new[] { false, true })
            {
                vm.IsListView = listView; main.UpdateLayout();
                var bounds = (Rect)getBounds.Invoke(main, null)!;
                Require(bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= 0 && bounds.Top >= 0,
                    "Marquee bounds stay inside the file-list canvas");
                if (listView)
                {
                    var header = Descendants<System.Windows.Controls.Primitives.DataGridColumnHeader>(rows).First(h => h.IsVisible && h.ActualHeight > 0);
                    Require(bounds.Top >= header.TranslatePoint(new Point(0, header.ActualHeight), canvas).Y - .5,
                        "The list-view marquee excludes column headers");
                }
                Require(!(bool)begin.Invoke(main, [new Point(bounds.Left - 10, bounds.Top - 10)])!, "Dragging cannot start outside the list viewport");
                foreach (var target in new[] { new Point(-10000, -10000), new Point(10000, -10000), new Point(-10000, 10000), new Point(10000, 10000) })
                {
                    Require((bool)begin.Invoke(main, [new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2)])!, "A valid marquee captures the mouse");
                    update.Invoke(main, [target]); main.UpdateLayout();
                    var rect = new Rect(Canvas.GetLeft(box), Canvas.GetTop(box), box.Width, box.Height);
                    Require(box.IsVisible && bounds.Contains(rect) && canvas.Clip != null && grid.IsMouseCaptured,
                        "Dragging past any edge clamps both the visible marquee and its selection coordinates");
                    end.Invoke(main, null);
                    Require(!grid.IsMouseCaptured && !box.IsVisible, "Ending marquee selection clears its overlay and capture");
                }
                begin.Invoke(main, [new Point(bounds.Left + .5, bounds.Top + .5)]);
                update.Invoke(main, [new Point(10000, 10000)]); main.UpdateLayout();
                Require(vm.SelectedFilesCount > 1, "A bounded marquee still selects multiple visible files");
                Capture(main, listView ? "selection-list-clipped" : "selection-cards-clipped");
                Mouse.Capture(null);
                Require(!box.IsVisible && !grid.IsMouseCaptured, "Lost capture dismisses the selection rectangle");
                begin.Invoke(main, [new Point(bounds.Left + .5, bounds.Top + .5)]); update.Invoke(main, [new Point(10000, 10000)]);
                RaiseKey(listView ? rows : tiles, Key.Escape);
                Require(!box.IsVisible && !grid.IsMouseCaptured, "Escape cancels marquee selection");
            }
        }
        finally
        {
            end.Invoke(main, null); tiles.UnselectAll(); rows.UnselectAll();
            foreach (var file in vm.Files) file.IsSelected = false;
            vm.SelectedFilesCount = 0; vm.SelectedFile = null; vm.IsListView = false; main.UpdateLayout();
        }
    }

    private static void CheckDragSelectionScrolling(MainWindow main, MainViewModel vm)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var begin = typeof(MainWindow).GetMethod("BeginDragSelection", flags)!;
        var update = typeof(MainWindow).GetMethod("UpdateDragSelection", flags)!;
        var scroll = typeof(MainWindow).GetMethod("ScrollDragSelection", flags)!;
        var getBounds = typeof(MainWindow).GetMethod("GetSelectionBounds", flags)!;
        var end = typeof(MainWindow).GetMethod("EndDrag", flags)!;
        var timer = (DispatcherTimer)typeof(MainWindow).GetField("_selectionScrollTimer", flags)!.GetValue(main)!;
        var canvas = (Canvas)main.FindName("SelectionCanvas");
        var box = (System.Windows.Shapes.Rectangle)main.FindName("SelectionBox");
        var tiles = (ListBox)main.FindName("FilesListBox");
        var rows = (DataGrid)main.FindName("FilesDataGrid");
        try
        {
            main.Activate();
            foreach (var listView in new[] { false, true })
            {
                vm.IsListView = listView; main.UpdateLayout();
                FrameworkElement control = listView ? rows : tiles;
                var viewer = Descendants<ScrollViewer>(control).First();
                viewer.ScrollToVerticalOffset(0); main.UpdateLayout();
                var bounds = (Rect)getBounds.Invoke(main, null)!;
                var bottom = new Point(bounds.Right - 8, bounds.Bottom - 2);
                var top = new Point(bounds.Right - 8, bounds.Top + 8);
                Require((bool)begin.Invoke(main, [new Point(bounds.Left + .5, bounds.Top + .5)])!, "Edge scrolling starts with a captured marquee");
                update.Invoke(main, [bottom]);
                Require(timer.IsEnabled, "Dragging into the bottom edge starts the automatic scrolling timer");
                timer.Stop(); // Drive the same scroll step deterministically without synthesizing a held OS mouse button.
                var initialCount = vm.SelectedFilesCount;
                for (var i = 0; i < 40; i++) { scroll.Invoke(main, [bottom]); timer.Stop(); }
                Require(viewer.VerticalOffset > bounds.Height && vm.SelectedFilesCount > initialCount
                        && vm.Files[0].IsSelected, "Scrolling extends selection and retains files that moved offscreen");
                Require((listView ? rows.ItemContainerGenerator : tiles.ItemContainerGenerator).ContainerFromIndex(0) == null,
                    "Selection survives recycling the original row or card");
                Require((listView ? rows.SelectedItems : tiles.SelectedItems).Count == vm.SelectedFilesCount,
                    "Offscreen selected files remain in the control selection for batch actions");
                Require(canvas.Clip != null && bounds.Contains(new Rect(Canvas.GetLeft(box), Canvas.GetTop(box), box.Width, box.Height)),
                    "The scrolling selection overlay remains clipped to the visible file viewport");
                Capture(main, listView ? "selection-list-auto-scroll" : "selection-cards-auto-scroll");
                var extendedCount = vm.SelectedFilesCount;
                var center = new Point(bounds.Right - 8, bounds.Top + bounds.Height / 2);
                update.Invoke(main, [center]);
                Require(!timer.IsEnabled, "Moving away from the edges pauses scrolling");
                var pausedOffset = viewer.VerticalOffset;
                scroll.Invoke(main, [center]);
                Require(viewer.VerticalOffset == pausedOffset, "The center does not scroll the file list");
                update.Invoke(main, [top]);
                Require(timer.IsEnabled, "Dragging into the top edge starts reverse scrolling");
                timer.Stop();
                for (var i = 0; i < 50; i++) { scroll.Invoke(main, [top]); timer.Stop(); }
                Require(viewer.VerticalOffset == 0 && vm.SelectedFilesCount < extendedCount,
                    "Reverse scrolling shrinks the selection back toward its original anchor");
                update.Invoke(main, [bottom]); timer.Stop();
                viewer.ScrollToVerticalOffset(viewer.ScrollableHeight); viewer.UpdateLayout();
                scroll.Invoke(main, [bottom]);
                Require(!timer.IsEnabled && Math.Abs(viewer.VerticalOffset - viewer.ScrollableHeight) < .5,
                    "Scrolling stops at the end of the page");
                end.Invoke(main, null);
                Require(!timer.IsEnabled && !box.IsVisible, "Finishing the drag stops scrolling and clears its overlay");
                viewer.ScrollToVerticalOffset(640); viewer.UpdateLayout();
                begin.Invoke(main, [new Point(bounds.Left + .5, bounds.Top + bounds.Height / 2)]);
                update.Invoke(main, [top]); timer.Stop();
                for (var i = 0; i < 40; i++) { scroll.Invoke(main, [top]); timer.Stop(); }
                Require(viewer.VerticalOffset == 0 && vm.Files[0].IsSelected && !vm.Files[^1].IsSelected,
                    "A drag starting midway down the page selects earlier files when scrolling upward past its anchor");
                end.Invoke(main, null);
                viewer.ScrollToVerticalOffset(0); main.UpdateLayout();
                foreach (var sideX in new[] { bounds.Left + 2, bounds.Right - 2, bounds.Left - 25, bounds.Right + 25 })
                {
                    viewer.ScrollToVerticalOffset(640); viewer.UpdateLayout();
                    var startX = sideX < bounds.Left + bounds.Width / 2 ? bounds.Right - .5 : bounds.Left + .5;
                    begin.Invoke(main, [new Point(startX, bounds.Top + .5)]);
                    var lowerSide = new Point(sideX, bounds.Top + bounds.Height * .75);
                    update.Invoke(main, [lowerSide]);
                    Require(timer.IsEnabled, "The lower half of either side starts downward scrolling, including outside the viewport");
                    timer.Stop(); var beforeSideScroll = viewer.VerticalOffset;
                    for (var i = 0; i < 12; i++) { scroll.Invoke(main, [lowerSide]); timer.Stop(); }
                    Require(viewer.VerticalOffset > beforeSideScroll && vm.SelectedFilesCount > 0,
                        "A diagonal drag from the opposite upper corner continues selecting and scrolling at either side");
                    var upperSide = new Point(sideX, bounds.Top + bounds.Height * .25);
                    update.Invoke(main, [upperSide]);
                    Require(timer.IsEnabled, "The upper half of either side reverses scrolling");
                    timer.Stop(); var beforeReverse = viewer.VerticalOffset;
                    for (var i = 0; i < 12; i++) { scroll.Invoke(main, [upperSide]); timer.Stop(); }
                    Require(viewer.VerticalOffset < beforeReverse, "Side scrolling works upward as well as downward");
                    end.Invoke(main, null);
                }
                foreach (var corner in new[] { new Point(bounds.Left - 25, bounds.Top - 25), new Point(bounds.Right + 25, bounds.Top - 25),
                    new Point(bounds.Left - 25, bounds.Bottom + 25), new Point(bounds.Right + 25, bounds.Bottom + 25) })
                {
                    viewer.ScrollToVerticalOffset(640); viewer.UpdateLayout();
                    var upward = corner.Y < bounds.Top;
                    var start = new Point(corner.X < bounds.Left ? bounds.Right - .5 : bounds.Left + .5,
                        upward ? bounds.Bottom - .5 : bounds.Top + .5);
                    begin.Invoke(main, [start]); update.Invoke(main, [corner]);
                    Require(timer.IsEnabled, "Dragging past any corner keeps edge scrolling active");
                    timer.Stop(); var beforeCorner = viewer.VerticalOffset;
                    for (var i = 0; i < 12; i++) { scroll.Invoke(main, [corner]); timer.Stop(); }
                    Require(upward ? viewer.VerticalOffset < beforeCorner : viewer.VerticalOffset > beforeCorner,
                        "All four corners scroll in the expected vertical direction");
                    Require(vm.SelectedFilesCount > 0 && bounds.Contains(new Rect(Canvas.GetLeft(box), Canvas.GetTop(box), box.Width, box.Height)),
                        "Diagonal outside-corner selection stays clipped and still selects files");
                    if (corner.X < bounds.Left && !upward) Capture(main, listView ? "selection-list-right-top-to-left-bottom" : "selection-cards-right-top-to-left-bottom");
                    end.Invoke(main, null);
                }
                viewer.ScrollToVerticalOffset(0); main.UpdateLayout();
                begin.Invoke(main, [new Point(bounds.Left + .5, bounds.Top + .5)]); update.Invoke(main, [bottom]);
                vm.IsListView = !listView;
                Require(!timer.IsEnabled && !box.IsVisible, "Switching views ends edge scrolling");
            }
        }
        finally
        {
            end.Invoke(main, null); tiles.UnselectAll(); rows.UnselectAll();
            foreach (var file in vm.Files) file.IsSelected = false;
            vm.SelectedFilesCount = 0; vm.SelectedFile = null;
            ((TextBox)main.FindName("SearchBox")).Focus();
            foreach (var control in new FrameworkElement[] { tiles, rows })
                Descendants<ScrollViewer>(control).FirstOrDefault()?.ScrollToVerticalOffset(0);
            vm.IsListView = false; main.UpdateLayout();
            var tileViewer = Descendants<ScrollViewer>(tiles).First();
            tileViewer.ScrollToVerticalOffset(0);
            PumpUntil(() => tileViewer.VerticalOffset == 0 && tiles.ItemContainerGenerator.ContainerFromIndex(0) != null
                && tiles.ItemContainerGenerator.ContainerFromIndex(99) == null);
        }
        Console.WriteLine("PASS marquee edge scrolling: cards/list, both directions, recycled selections, shrink, bounds and stop.");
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

    private static void CheckSettingsLibraryMaintenance(MainWindow main, MainViewModel vm, string root)
    {
        Require(Descendants<Button>(main).All(b => !Equals(b.Content, "全量生成") && !Equals(b.Content, "重试失败预览") && !Equals(b.Content, "修复预览")),
            "Library maintenance actions appear only in settings");
        var window = new SettingsWindow { Owner = main };
        window.Show();
        var body = (StackPanel)window.FindName("SettingsBody");
        var deep = (Button)window.FindName("DeepCheckButton");
        var repair = (Button)window.FindName("RepairPreviewsButton");
        var cancel = (Button)window.FindName("CancelMaintenanceButton");
        var progress = (ProgressBar)window.FindName("MaintenanceProgress");
        var status = (TextBlock)window.FindName("MaintenanceStatus");
        try
        {
            Require(Equals(deep.Content, "全量生成") && Equals(repair.Content, "修复预览"), "Settings use clear library maintenance labels");
            var countInput = (TextBox)window.FindName("VideoPreviewCountInput");
            Require(countInput.Text == "1", "Video preview count defaults to one");
            foreach (var invalid in new[] { "0", "-1", "1.5", "abc", "", "2147483648" })
            {
                countInput.Text = invalid;
                PumpUntil(() => !window.IsVideoPreviewCountValid && !deep.IsEnabled);
                Require(App.Settings.Current.VideoPreviewImageCount == 1 && window.VideoPreviewCountError.Length > 0,
                    "Invalid preview counts do not change the last valid setting");
                window.Close(); Require(window.IsVisible, "Invalid preview count must be corrected before saving settings");
            }
            countInput.Text = "2";
            PumpUntil(() => window.IsVideoPreviewCountValid && deep.IsEnabled);
            App.Settings.Save();
            var persisted = new SettingsService(Path.Combine(root, "test-settings"));
            Require(persisted.Current.VideoPreviewImageCount == 2, "A positive preview count persists across settings reloads");
            countInput.Text = "1";
            PumpUntil(() => App.Settings.Current.VideoPreviewImageCount == 1);
            using (AcquireLibraryWriteLock(root))
            {
                deep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(!body.IsEnabled && progress.IsVisible && cancel.IsVisible, "Deep check exposes progress in settings and disables conflicting actions");
                window.Close();
                Require(window.IsVisible, "Closing a running check requests cancellation and waits for cleanup");
                PumpUntil(() => body.IsEnabled && status.Text.Contains("取消"));
                Require(!progress.IsVisible && !cancel.IsVisible, "Canceled deep check restores settings controls");
            }
            using (var db = new LibraryDbContext(root))
            {
                db.Files.Where(f => f.Id == 1).ExecuteUpdate(s => s.SetProperty(f => f.MetadataJson,
                    "{\"PreviewStatus\":\"Failed\",\"PreviewError\":{\"Code\":\"IoError\",\"Message\":\"retry fixture\",\"Retryable\":true}}"));
                db.Files.Where(f => f.Id == 2).ExecuteUpdate(s => s.SetProperty(f => f.MetadataJson, "{\"healthy-sentinel\":true}"));
            }
            repair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => body.IsEnabled && status.Text == "预览修复完成。");
            using (var db = new LibraryDbContext(root))
                Require(!db.Files.Single(f => f.Id == 1).MetadataJson.Contains("retry fixture") && db.Files.Count() == 205
                    && db.Files.Single(f => f.Id == 2).MetadataJson.Contains("healthy-sentinel"),
                    "Repair previews updates only failed files");
            repair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => body.IsEnabled && status.Text == "没有需要修复的预览");
            Require(!progress.IsVisible && !cancel.IsVisible, "No previews to repair displays an idle result in the settings status area");
            Capture(window, "settings-no-previews-to-repair");
            deep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => body.IsEnabled && status.Text == "全量生成完成。");
            using (var db = new LibraryDbContext(root))
                Require(!db.Files.Single(f => f.Id == 2).MetadataJson.Contains("healthy-sentinel") && db.Files.Count() == 205,
                    "Deep check also reanalyzes healthy files without changing the catalog size");
            Require(window.LibraryUpdated, "Settings request a catalog refresh after maintenance");
            Capture(window, "settings-library-maintenance");
        }
        finally { window.Close(); }
        Reload(vm);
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
            var expectedOrder = target is ListBox ? new[] { "编辑标签", "删除文件" }
                : new[] { "预览", "打开", "在资源管理器中显示", "复制路径", "编辑标签", "重新关联文件", "删除文件" };
            Require(items.Select(item => item.Header?.ToString()).SequenceEqual(expectedOrder), "Main file menus use the requested action order");
            Require(menu.ActualWidth < 200, $"File menus have a narrower layout ({menu.ActualWidth:0} DIPs)");
            Require(items.Count(item => Equals(item.Header, "预览")) == (target is ListBox ? 0 : 1),
                "Quick preview is offered for single-file card and grid menus");
            Require(items.Any(item => item.Style == application.FindResource("FileMenuItem")), "Plain file menu items use the shared style");
            Require(items.Count(item => Equals(item.Header, "删除文件")) == 1,
                "Only the applicable deletion action is shown");
            var delete = items.Single(item => Equals(item.Header, "删除文件"));
            Require(Equals(((SolidColorBrush)delete.Foreground).Color, ((SolidColorBrush)application.FindResource("DangerBrush")).Color),
                $"The deletion action uses the danger foreground (actual: {delete.Foreground})");
            if (target is MaterialDesignThemes.Wpf.Card)
                Require(ReferenceEquals(delete.CommandParameter, target.DataContext), "The card menu acts on the file under the pointer");
            if (target is not ListBox)
            {
                var open = items.Single(item => Equals(item.Header, "打开"));
                var doubleClick = target.InputBindings.OfType<MouseBinding>().Single(binding => binding.MouseAction == MouseAction.LeftDoubleClick);
                Require(ReferenceEquals(open.Command, doubleClick.Command) && ReferenceEquals(open.CommandParameter, doubleClick.CommandParameter),
                    "Open uses the exact same command and file as double-clicking");
                Capture(menu, target is DataGrid ? "file-menu-grid" : "file-menu-card");
            }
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

    private sealed class CountingVideoMetadata(string appDirectory, string cacheDirectory) : MetadataExtractionService(appDirectory, cacheDirectory)
    {
        public int Probes { get; private set; }
        protected override Task<IMediaInfo> ProbeVideoAsync(string path, CancellationToken token)
        {
            Probes++;
            return base.ProbeVideoAsync(path, token);
        }
    }

    private static void CheckEditTagSuggestions(MainWindow main, string root)
    {
        List<FileRecord> records;
        using (var db = new LibraryDbContext(root))
        {
            records = db.Files.OrderBy(f => f.Id).Take(3).ToList();
            db.Tags.AddRange(new Tag { Name = "suggest-common", Files = [records[0], records[1]] },
                new Tag { Name = "suggest-partial", Files = [records[0]] },
                new Tag { Name = "suggest-other", Files = [records[2]] },
                new Tag { Name = "22", Files = [records[2]] },
                new Tag { Name = "单独", Files = [records[2]] });
            db.SaveChanges();
            records = db.Files.Include(f => f.Tags).OrderBy(f => f.Id).Take(3).ToList();
        }
        try
        {
            foreach (var batch in new[] { false, true })
            {
                Window editor = batch ? new BatchTagEditWindow(records.Take(2).ToList()) : new TagEditWindow(records[0]);
                editor.Owner = main;
                var pending = batch ? ((BatchTagEditWindow)editor).TagsToAdd : ((TagEditWindow)editor).TagsToAdd;
                try
                {
                    editor.Show();
                    var input = (TextBox)editor.FindName("TagInputBox");
                    var control = (TagSuggestions)editor.FindName("TagSuggestions");
                    var popup = (System.Windows.Controls.Primitives.Popup)control.FindName("SuggestionsPopup");
                    var choices = (ListBox)control.FindName("SuggestionsList");
                    input.Focus();
                    PumpUntil(() => popup.IsOpen && choices.Items.Contains("suggest-other"));
                    Require(!choices.Items.Contains("suggest-common") && choices.Items.Contains("suggest-partial") == batch,
                        "Tag editing excludes existing tags; batch offers tags missing from some files");
                    if (batch)
                    {
                        CheckHorizontalTagLayout(choices);
                        Capture((FrameworkElement)popup.Child, "batch-edit-tags-horizontal");
                    }
                    input.Text = "OTHER";
                    PumpUntil(() => choices.Items.Count == 1 && choices.ItemContainerGenerator.ContainerFromIndex(0) != null);
                    Require((string)choices.Items[0] == "suggest-other", "Tag editing filters existing suggestions ignoring case");
                    Capture(editor, batch ? "batch-edit-tag-suggestions" : "edit-tag-suggestions");
                    Capture((FrameworkElement)popup.Child, batch ? "batch-edit-tag-popup" : "edit-tag-popup");
                    Descendants<Button>(choices).Single(b => Equals(b.CommandParameter, "suggest-other"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Require(pending.SequenceEqual(new[] { "suggest-other" }) && input.Text.Length == 0
                            && !choices.Items.Contains("suggest-other"), "Click adds one tag, clears input and excludes it immediately");
                    pending.Remove("suggest-other");
                    Require(choices.Items.Contains("suggest-other"), "Removing a pending tag restores its suggestion");
                    input.Text = "SUGGEST-OTHER,";
                    Require(pending.Count == 1 && !choices.Items.Contains("suggest-other"), "Typed duplicates are excluded ignoring case");
                    pending.Clear();
                    input.Text = "OTHER";
                    input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), 0, Key.Down)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    choices.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(choices), 0, Key.Enter)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Require(pending.SequenceEqual(new[] { "suggest-other" }), "Arrow and Enter choose a suggested tag");
                    input.Text = "brand-new,";
                    Require(pending.Contains("brand-new"), "New tags can still be entered with separators");
                    input.Text = "unmatched-tag";
                    Require(!popup.IsOpen, "No matches hides the suggestion popup");
                    input.Clear();
                    input.Focus();
                    control.Refresh();
                    input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), 0, Key.Escape)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Require(!popup.IsOpen && editor.IsVisible, "Escape dismisses suggestions without closing the editor");
                }
                finally { editor.Close(); }
            }

            var saving = new TagEditWindow(records[0]) { Owner = main };
            Exception? saveError = null;
            saving.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var input = (TextBox)saving.FindName("TagInputBox");
                    var control = (TagSuggestions)saving.FindName("TagSuggestions");
                    var popup = (System.Windows.Controls.Primitives.Popup)control.FindName("SuggestionsPopup");
                    var choices = (ListBox)control.FindName("SuggestionsList");
                    input.Focus();
                    input.Text = "OTHER";
                    PumpUntil(() => popup.IsOpen && Descendants<Button>(choices).Any());
                    Descendants<Button>(choices).Single(b => Equals(b.CommandParameter, "suggest-other"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    ((Button)saving.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex) { saveError = ex; saving.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            Require(saving.ShowDialog() == true && saveError == null, "Suggested tags save through the existing editor flow");
            using var verify = new LibraryDbContext(root);
            Require(verify.Files.Include(f => f.Tags).Single(f => f.Id == records[0].Id).Tags.Any(t => t.Name == "suggest-other"),
                "Clicked suggestion is persisted on the file");
        }
        finally
        {
            using var db = new LibraryDbContext(root);
            db.Tags.Where(t => t.Name.StartsWith("suggest-") || t.Name == "brand-new" || t.Name == "22" || t.Name == "单独").ExecuteDelete();
        }
        Console.WriteLine("PASS tag edit suggestions: filtering, exclusion, click, keyboard, batch and persistence.");
    }

    private static void CheckTagVirtualization(MainWindow main, MainViewModel vm, string root)
    {
        using (var db = new LibraryDbContext(root))
        {
            var files = db.Files.OrderBy(f => f.Id).ToList();
            db.Tags.AddRange(Enumerable.Range(0, 500).Select(i => new Tag { Name = $"virtual-tag-{i:D4}", Files = [files[i % files.Count]] }));
            db.SaveChanges();
        }
        Reload(vm); main.UpdateLayout();
        var index = (ListBox)main.FindName("TagIndexList");
        var realized = Enumerable.Range(0, index.Items.Count).Count(i => index.ItemContainerGenerator.ContainerFromIndex(i) != null);
        Require(realized > 0 && realized < 100, $"Tag sidebar virtualizes {realized}/500 rows");
        var popup = (System.Windows.Controls.Primitives.Popup)main.FindName("TagSuggestionsPopup");
        ((TextBox)main.FindName("SearchBox")).Focus();
        popup.IsOpen = true;
        var suggestions = (ListBox)main.FindName("TagSuggestionsList");
        main.UpdateLayout();
        PumpUntil(() => suggestions.IsVisible && suggestions.ItemContainerGenerator.ContainerFromIndex(0) != null);
        realized = Enumerable.Range(0, suggestions.Items.Count).Count(i => suggestions.ItemContainerGenerator.ContainerFromIndex(i) != null);
        Require(realized > 0 && realized < 100, $"Tag suggestions virtualize {realized}/500 rows");
        CheckHorizontalTagLayout(suggestions);
        var suggestionScroll = Descendants<ScrollViewer>(suggestions).First();
        suggestions.ScrollIntoView(suggestions.Items[^1]); suggestions.UpdateLayout();
        PumpUntil(() => suggestions.ItemContainerGenerator.ContainerFromIndex(499) != null);
        Require(suggestionScroll.VerticalOffset > 0 && suggestions.ItemContainerGenerator.ContainerFromIndex(0) == null,
            "Wrapped suggestions scroll to the last tag and recycle earlier rows");
        suggestionScroll.ScrollToVerticalOffset(0); suggestions.UpdateLayout();
        PumpUntil(() => suggestions.ItemContainerGenerator.ContainerFromIndex(0) != null);
        var popupWidth = popup.Width;
        popup.Width = 240; suggestions.UpdateLayout();
        CheckHorizontalTagLayout(suggestions);
        Capture((FrameworkElement)popup.Child, "tag-suggestions-narrow");
        popup.Width = popupWidth; suggestions.UpdateLayout();
        var suggestion = Descendants<Button>(suggestions).First(b => b.CommandParameter is string);
        suggestions.UpdateLayout(); Capture((FrameworkElement)popup.Child, "tag-suggestions");
        var selectedName = (string)suggestion.CommandParameter;
        suggestion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => !vm.IsLoading && vm.SearchTags.Contains(selectedName));
        Require(vm.TotalFiles == 1 && vm.FilteredAvailableTags.All(t => t.Name != selectedName),
            "Virtualized suggestions still select tags and exclude the selected tag");
        var clear = vm.ClearFiltersCommand.ExecuteAsync(null);
        PumpUntil(() => clear.IsCompleted && !vm.IsLoading && vm.TotalFiles == 205);
        clear.GetAwaiter().GetResult();
        popup.IsOpen = false;
        index.ScrollIntoView(index.Items[^1]); main.UpdateLayout();
        PumpUntil(() => index.ItemContainerGenerator.ContainerFromIndex(499) != null);
        var scroll = Descendants<ScrollViewer>(index).First(); var offset = scroll.VerticalOffset;
        var retained = vm.AvailableTags.ToArray();
        var changes = 0;
        System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) => changes++;
        vm.AvailableTags.CollectionChanged += changed; vm.FilteredAvailableTags.CollectionChanged += changed;
        try
        {
            Reload(vm); main.UpdateLayout();
            Require(changes == 0 && vm.AvailableTags.SequenceEqual(retained) && Math.Abs(scroll.VerticalOffset - offset) < 1,
                "Unchanged summaries preserve tag objects, collections and scroll position");
            var tag = retained[0]; var notified = new HashSet<string?>();
            tag.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
            using (var db = new LibraryDbContext(root))
            {
                var stored = db.Tags.Include(t => t.Files).Single(t => t.Id == tag.Id);
                stored.Name = "virtual-tag-renamed";
                stored.Files.Add(db.Files.OrderBy(f => f.Id).First(f => f.Id != stored.Files.Single().Id));
                db.SaveChanges();
            }
            Reload(vm);
            Require(vm.AvailableTags.Contains(tag) && tag.Name == "virtual-tag-renamed" && tag.Count == 2
                    && notified.Contains(nameof(TagSummary.Name)) && notified.Contains(nameof(TagSummary.Count)),
                "Changed tag summaries update retained objects with binding notifications");
            Capture(main, "tag-virtualization");
        }
        finally
        {
            vm.AvailableTags.CollectionChanged -= changed; vm.FilteredAvailableTags.CollectionChanged -= changed;
            using var db = new LibraryDbContext(root);
            db.Tags.Where(t => t.Name.StartsWith("virtual-tag-")).ExecuteDelete();
            Reload(vm);
        }
    }
    private static Size MeasureUnconstrainedLabel(TextBlock label)
    {
        var natural = new TextBlock { Text = label.Text, FontFamily = label.FontFamily, FontSize = label.FontSize,
            FontWeight = label.FontWeight, FontStyle = label.FontStyle, FontStretch = label.FontStretch,
            Language = label.Language, FlowDirection = label.FlowDirection, UseLayoutRounding = label.UseLayoutRounding };
        // Detached controls default to Ideal formatting at system DPI; mirror the displayed label's metrics.
        VisualTreeHelper.SetRootDpi(natural, VisualTreeHelper.GetDpi(label));
        TextOptions.SetTextFormattingMode(natural, TextOptions.GetTextFormattingMode(label));
        TextOptions.SetTextRenderingMode(natural, TextOptions.GetTextRenderingMode(label));
        natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return natural.DesiredSize;
    }

    private static void CheckLabelMeasurement()
    {
        foreach (var scale in new[] { 1d, 1.25, 1.5, 2 })
        foreach (var mode in new[] { TextFormattingMode.Display, TextFormattingMode.Ideal })
        foreach (var text in new[] { "virtual-tag-0000", "suggest-partial", "单独", "WMWMmmm" })
        {
            var host = new Grid { UseLayoutRounding = true };
            VisualTreeHelper.SetRootDpi(host, new DpiScale(scale, scale));
            TextOptions.SetTextFormattingMode(host, mode);
            var label = new TextBlock { Text = text, FontSize = 11, FontFamily = new FontFamily("Segoe UI"), HorizontalAlignment = HorizontalAlignment.Left };
            host.Children.Add(label);
            host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            host.Arrange(new Rect(host.DesiredSize));
            var measured = MeasureUnconstrainedLabel(label);
            Require(Math.Abs(label.ActualWidth - measured.Width) <= 1 / scale + .01,
                $"Label measurement uses the displayed font metrics: text='{text}', dpi={scale * 96}, mode={mode}, actual={label.ActualWidth}, measured={measured.Width}");
        }
        Console.WriteLine("PASS label measurement: 96/120/144/192 DPI, Display/Ideal, Latin and Chinese.");
    }

    private static void CheckHorizontalTagLayout(ListBox list)
    {
        list.UpdateLayout();
        var items = Enumerable.Range(0, list.Items.Count)
            .Select(i => list.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem)
            .Where(item => item != null && item.IsVisible).Cast<ListBoxItem>().ToArray();
        Require(items.Length > 1, "Horizontal tag layout realizes multiple choices");
        var panel = Descendants<VirtualizingTagPanel>(list).Single();
        foreach (var item in items)
        foreach (var label in Descendants<TextBlock>(item))
        {
            var natural = MeasureUnconstrainedLabel(label);
            if (natural.Width < panel.ViewportWidth - 32)
            {
                Require(label.ActualWidth >= natural.Width - 1 / VisualTreeHelper.GetDpi(label).DpiScaleX,
                    $"Tag labels that fit are displayed fully without clipping: text='{label.Text}', dpi={VisualTreeHelper.GetDpi(label).PixelsPerInchX}, mode={TextOptions.GetTextFormattingMode(label)}, actual={label.ActualWidth}, measured={natural.Width}");
                var labelBounds = label.TransformToVisual(item).TransformBounds(new Rect(label.RenderSize));
                Require(labelBounds.Right <= item.ActualWidth + .5, "A tag container is wide enough to show its full label");
                if (VisualTreeHelper.GetParent(label) is Border chip)
                {
                    var contentBounds = label.TransformToVisual(chip).TransformBounds(new Rect(label.RenderSize));
                    Require(contentBounds.Right <= chip.ActualWidth - chip.Padding.Right - chip.BorderThickness.Right + .5,
                        "Tag text fits inside the chip's padding without clipping");
                }
            }
        }
        var rects = items.Select(item => item.TransformToVisual(panel).TransformBounds(new Rect(item.RenderSize))).ToArray();
        for (var i = 1; i < rects.Length; i++)
        {
            var previous = rects[i - 1]; var current = rects[i];
            if (Math.Abs(previous.Top - current.Top) < .5)
                Require(current.Left >= previous.Right - .5, "Tags on one row follow each other horizontally without overlap");
            else
                Require(previous.Right + current.Width > panel.ViewportWidth - .5,
                    "A tag wraps only when it cannot fit in the remaining row width");
            Require(current.Right <= panel.ViewportWidth + .5, "Wrapped tags stay inside the popup width");
        }
        if (rects[0].Width + rects[1].Width <= panel.ViewportWidth)
            Require(Math.Abs(rects[0].Top - rects[1].Top) < .5, "Tags that fit share the first row");
    }

    private static void Capture(FrameworkElement window, string name)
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
    private static IDisposable AcquireLibraryWriteLock(string root)
    {
        // Keep the dispatcher running if a background scan currently owns the lock.
        var acquisition = LibraryWriteLock.AcquireAsync(root);
        PumpUntil(() => acquisition.IsCompleted);
        return acquisition.GetAwaiter().GetResult();
    }
    private static void PumpUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(20);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start(); Dispatcher.PushFrame(frame);
            if (_unexpectedPrompt != null) throw _unexpectedPrompt;
            if (condition()) return;
        }
        throw new TimeoutException($"WPF smoke condition timed out after {limit.TotalSeconds:0} seconds.");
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
