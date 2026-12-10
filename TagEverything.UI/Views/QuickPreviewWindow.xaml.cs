using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.Core.Data;
using TagEverything.Core.Models;
using TagEverything.Core.Services;
using TagEverything.UI.Helpers;

namespace TagEverything.UI.Views;

public partial class QuickPreviewWindow : Window
{
    private FileRecord _record;
    private readonly string _root;
    private readonly Func<int, CancellationToken, Task<FileRecord?>>? _findFile;
    private readonly int _fileCount;
    private int _filePosition;
    private bool _loadingFile;
    private readonly CancellationTokenSource _stop = new();
    private Task _loading = Task.CompletedTask;
    private IReadOnlyList<PreviewImage> _images = [];
    private int _index;
    private readonly DispatcherTimer _navigationHideTimer;
    private bool _pointerInPreviousZone;
    private bool _pointerInNextZone;
    private double _zoomFactor = 1;
    private Size _fitSize;
    private Vector _pan;
    private bool _isPanning;
    private Point _panStart;
    private Vector _panStartOffset;
    public int PreviewCount => _images.Count;
    public int CurrentPreviewNumber => _images.Count == 0 ? 0 : _index + 1;
    public bool IsOverview => OverviewPanel.Visibility == Visibility.Visible;
    private bool HasOverview => _images.Count > 1;

    public sealed class OverviewImage(int index, PreviewImage image, string path)
    {
        private bool _decoded;
        private BitmapSource? _thumbnail;
        public int Index => index;
        public string Caption => $"第 {index + 1} 张" + (image.TimeSeconds is double seconds ? $" · {seconds:0.##} 秒" : "");
        public BitmapSource? Thumbnail
        {
            get
            {
                // Virtualized cards decode small thumbnails only as they become visible.
                if (_decoded) return _thumbnail;
                _decoded = true;
                try { _thumbnail = DecodeImage(image, 320); }
                catch (Exception ex) when (IsImageException(ex)) { DiagnosticLog.Default.Write("preview-overview-image", path, ex); }
                return _thumbnail;
            }
        }
    }

    private static bool IsImageException(Exception ex) => ex is IOException or FormatException or NotSupportedException or ArgumentException or
        InvalidOperationException or System.Runtime.InteropServices.COMException;

    private static BitmapSource DecodeImage(PreviewImage image, int width)
    {
        using var input = new MemoryStream(image.Data.ToArray(), false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = width;
        bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
        return bitmap;
    }

    public QuickPreviewWindow(FileRecord record, string root, int filePosition = 0, int fileCount = 0,
        Func<int, CancellationToken, Task<FileRecord?>>? findFile = null)
    {
        _record = record; _root = root; _filePosition = filePosition; _fileCount = fileCount; _findFile = findFile;
        InitializeComponent();
        _navigationHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _navigationHideTimer.Tick += (_, _) =>
        {
            _navigationHideTimer.Stop();
            if (!_pointerInPreviousZone && !_pointerInNextZone)
                PreviousImageButton.Visibility = NextImageButton.Visibility = Visibility.Hidden;
        };
        UpdateFileHeader();
        FileNavigation.Visibility = _findFile == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _loading = LoadFileAsync(_filePosition);
    }

    private void UpdateFileHeader()
    {
        FileNameText.Text = _record.DisplayName;
        FileNameText.ToolTip = _record.DisplayName;
        Title = "预览 · " + _record.DisplayName;
        FilePositionText.Text = $"{_filePosition + 1} / {_fileCount}";
        PreviousFileButton.IsEnabled = !_loadingFile && _filePosition > 0;
        NextFileButton.IsEnabled = !_loadingFile && _filePosition + 1 < _fileCount;
    }

    private void PreviousFile_Click(object sender, RoutedEventArgs e) => NavigateFile(-1);
    private void NextFile_Click(object sender, RoutedEventArgs e) => NavigateFile(1);

    private void NavigateFile(int step)
    {
        var position = _filePosition + step;
        if (_findFile != null && !_loadingFile && position >= 0 && position < _fileCount)
            _loading = LoadFileAsync(position);
    }

    private async Task LoadFileAsync(int position)
    {
        var token = _stop.Token;
        _loadingFile = true;
        UpdateFileHeader();
        try
        {
            if (position != _filePosition && _findFile != null)
            {
                var record = await _findFile(position, token)
                    ?? throw new IOException("搜索结果已变化，请关闭预览后重新打开。");
                token.ThrowIfCancellationRequested();
                _record = record;
                _filePosition = position;
                UpdateFileHeader();
            }
            _images = [];
            _index = 0;
            OverviewImages.ItemsSource = null;
            ShowOverview();
            PositionText.Text = "";
            OverviewMessage.Text = "正在加载预览…";
            OverviewMessage.Visibility = Visibility.Visible;
            await LoadImagesAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) PromptWindow.ShowError(ex.Message, "无法切换文件", this); }
        finally
        {
            _loadingFile = false;
            if (!token.IsCancellationRequested) UpdateFileHeader();
        }
    }

    private void ResetNavigationVisibility()
    {
        PreviousImageButton.Visibility = NextImageButton.Visibility = Visibility.Visible;
        RestartNavigationCountdown();
    }

    private void RestartNavigationCountdown()
    {
        _navigationHideTimer.Stop();
        if (!IsOverview && !_pointerInPreviousZone && !_pointerInNextZone) _navigationHideTimer.Start();
    }

    private void PreviousNavigationZone_MouseEnter(object sender, MouseEventArgs e)
    {
        _pointerInPreviousZone = true;
        ResetNavigationVisibility();
    }

    private void PreviousNavigationZone_MouseLeave(object sender, MouseEventArgs e)
    {
        _pointerInPreviousZone = false;
        RestartNavigationCountdown();
    }

    private void NextNavigationZone_MouseEnter(object sender, MouseEventArgs e)
    {
        _pointerInNextZone = true;
        ResetNavigationVisibility();
    }

    private void NextNavigationZone_MouseLeave(object sender, MouseEventArgs e)
    {
        _pointerInNextZone = false;
        RestartNavigationCountdown();
    }

    private async Task LoadImagesAsync(CancellationToken token)
    {
        try
        {
            var stored = await Task.Run(async () =>
            {
                await using var db = new LibraryDbContext(_root);
                return await db.Files.AsNoTracking().Where(f => f.Id == _record.Id)
                    .Select(f => new { f.PreviewImagesData, f.Thumbnail, f.RelativePath, f.IsMissing }).SingleOrDefaultAsync(token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (stored != null)
            {
                try { _images = PreviewImagePack.Decode(stored.PreviewImagesData); }
                catch (InvalidDataException ex) { DiagnosticLog.Default.Write("preview-gallery", stored.RelativePath, ex); }
                if (_images.Count == 0 && stored.Thumbnail is { Length: > 0 }) _images = [new(stored.Thumbnail)];
                if (_images.Count == 0 && !stored.IsMissing)
                {
                    var path = new FileManagementService(_root).GetLibraryFilePath(stored.RelativePath);
                    var fallback = await App.ServiceProvider.GetRequiredService<ShellPreviewService>().GetPreviewAsync(path, token);
                    token.ThrowIfCancellationRequested();
                    if (fallback is { Length: > 0 }) _images = [new(fallback)];
                }
            }
            OverviewImages.ItemsSource = _images.Select((image, index) => new OverviewImage(index, image, _record.RelativePath)).ToList();
            OverviewMessage.Text = "此文件暂无可用预览。";
            OverviewMessage.Visibility = _images.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_images.Count == 1) ShowImage(0);
            else ShowOverview();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("quick-preview", _record.RelativePath, ex);
            if (!token.IsCancellationRequested)
            {
                OverviewMessage.Text = "暂时无法加载预览。\n" + ex.Message;
                PositionText.Text = "0 张预览图";
            }
        }
    }

    private void ShowOverview()
    {
        EndPan(false);
        _navigationHideTimer.Stop();
        PreviewImageView.Source = null;
        _zoomFactor = 1; _pan = new();
        OverviewPanel.Visibility = Visibility.Visible;
        DetailPanel.Visibility = ResetZoomButton.Visibility = Visibility.Collapsed;
        PreviewHint.Text = "总览 · 点击任意一张查看大图 · Esc 关闭";
        ClosePreviewButton.ToolTip = "关闭预览总览";
        PositionText.Text = $"{_images.Count} 张预览图";
        if (OverviewImages.Items.Count > 0)
        {
            OverviewImages.SelectedIndex = _index;
            OverviewImages.ScrollIntoView(OverviewImages.SelectedItem);
        }
        OverviewImages.Focus();
    }

    private void OverviewImage_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is int index) ShowImage(index);
    }

    private void ShowImage(int index)
    {
        if (_images.Count == 0) return;
        var openingDetail = IsOverview;
        OverviewPanel.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = ResetZoomButton.Visibility = Visibility.Visible;
        PreviewHint.Text = HasOverview
            ? "滚轮缩放 · 鼠标拖动 · ← → 切换预览图 · 关闭 / 空格 / Esc 返回总览"
            : "滚轮缩放 · 鼠标拖动 · 空格 / Esc 关闭";
        ClosePreviewButton.ToolTip = HasOverview ? "关闭大图并返回总览" : "关闭预览";
        if (openingDetail)
        {
            ClosePreviewButton.Focus();
            _pointerInPreviousZone = PreviousNavigationZone.IsMouseOver;
            _pointerInNextZone = NextNavigationZone.IsMouseOver;
        }
        ResetNavigationVisibility();
        var nextIndex = Math.Clamp(index, 0, _images.Count - 1);
        if (nextIndex == _index && PreviewImageView.Source != null) return;
        EndPan();
        _zoomFactor = 1; _pan = new();
        PreviewImageView.Source = null;
        UpdateImageLayout();
        _index = nextIndex;
        var image = _images[_index];
        try
        {
            PreviewImageView.Source = DecodeImage(image, 1280);
            PreviewMessage.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (IsImageException(ex))
        {
            DiagnosticLog.Default.Write("quick-preview-image", _record.RelativePath, ex);
            PreviewMessage.Text = "这张预览图无法读取。";
            PreviewMessage.Visibility = Visibility.Visible;
        }
        UpdateImageLayout();
        PositionText.Text = $"第 {_index + 1} / {_images.Count} 张" + (image.TimeSeconds is double seconds ? $" · 视频位置 {seconds:0.##} 秒" : "");
        PreviousImageButton.IsEnabled = _index > 0;
        NextImageButton.IsEnabled = _index + 1 < _images.Count;
    }

    private void ImageViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        EndPan();
        UpdateImageLayout();
    }

    private void UpdateImageLayout()
    {
        if (PreviewImageView.Source is BitmapSource source && ImageViewport.ActualWidth > 0 && ImageViewport.ActualHeight > 0)
        {
            var fit = Math.Min(ImageViewport.ActualWidth / source.Width, ImageViewport.ActualHeight / source.Height);
            _fitSize = new(source.Width * fit, source.Height * fit);
        }
        else _fitSize = new(0, 0);
        PreviewImageView.Width = _fitSize.Width; PreviewImageView.Height = _fitSize.Height;
        Canvas.SetLeft(PreviewImageView, (ImageViewport.ActualWidth - _fitSize.Width) / 2);
        Canvas.SetTop(PreviewImageView, (ImageViewport.ActualHeight - _fitSize.Height) / 2);
        ApplyImageTransform();
    }

    private Vector PanLimits => new(Math.Max(0, (_fitSize.Width * _zoomFactor - ImageViewport.ActualWidth) / 2),
        Math.Max(0, (_fitSize.Height * _zoomFactor - ImageViewport.ActualHeight) / 2));

    private void ApplyImageTransform()
    {
        var limits = PanLimits;
        _pan = new(Math.Clamp(_pan.X, -limits.X, limits.X), Math.Clamp(_pan.Y, -limits.Y, limits.Y));
        PreviewZoom.ScaleX = PreviewZoom.ScaleY = _zoomFactor;
        PreviewPan.X = _pan.X; PreviewPan.Y = _pan.Y;
        ResetZoomButton.Content = $"{_zoomFactor * 100:0}%";
        ResetZoomButton.IsEnabled = PreviewImageView.Source != null;
        PreviewArea.Cursor = _isPanning || limits.X > .5 || limits.Y > .5 ? Cursors.SizeAll : Cursors.Arrow;
    }

    private void PreviewArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (PreviewImageView.Source == null) return;
        var zoom = Math.Clamp(_zoomFactor + e.Delta / 1200d, .5, 5);
        // Keep the point under the mouse stationary, except where image bounds require centering/clamping.
        var pointer = e.GetPosition(ImageViewport);
        var anchor = new Vector(Math.Clamp(pointer.X, 0, ImageViewport.ActualWidth) - ImageViewport.ActualWidth / 2,
            Math.Clamp(pointer.Y, 0, ImageViewport.ActualHeight) - ImageViewport.ActualHeight / 2);
        _pan = anchor - (anchor - _pan) * (zoom / _zoomFactor);
        _zoomFactor = zoom;
        ApplyImageTransform();
        if (_isPanning) { _panStart = e.GetPosition(PreviewArea); _panStartOffset = _pan; }
        e.Handled = true;
    }

    private void PreviewArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var limits = PanLimits;
        if (PreviewImageView.Source == null || (limits.X <= .5 && limits.Y <= .5)) return;
        // Navigation buttons retain their own clicks even though their hover zones overlay the image.
        for (var element = e.OriginalSource as DependencyObject; element != null && element != PreviewArea;
             element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element is ButtonBase) return;
        _panStart = e.GetPosition(PreviewArea); _panStartOffset = _pan;
        _isPanning = PreviewArea.CaptureMouse();
        if (!_isPanning) return;
        ApplyImageTransform();
        UpdatePointerNavigation(_panStart);
        e.Handled = true;
    }

    private void UpdatePan(Point position)
    {
        if (!_isPanning) return;
        _pan = _panStartOffset + (position - _panStart);
        ApplyImageTransform();
    }

    private void UpdatePointerNavigation(Point position)
    {
        var inside = position.X >= 0 && position.Y >= 0 && position.X <= PreviewArea.ActualWidth && position.Y <= PreviewArea.ActualHeight;
        var previous = inside && position.X < PreviewArea.ActualWidth / 10;
        var next = inside && position.X >= PreviewArea.ActualWidth * .9;
        if (previous == _pointerInPreviousZone && next == _pointerInNextZone) return;
        _pointerInPreviousZone = previous; _pointerInNextZone = next;
        if (previous || next) ResetNavigationVisibility();
        else RestartNavigationCountdown();
    }

    private void PreviewArea_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        var position = e.GetPosition(PreviewArea);
        UpdatePointerNavigation(position);
        if (e.LeftButton != MouseButtonState.Pressed) { EndPan(); return; }
        UpdatePan(position);
        e.Handled = true;
    }

    private void PreviewArea_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        EndPan(); e.Handled = true;
    }

    private void PreviewArea_LostMouseCapture(object sender, MouseEventArgs e) => EndPan();

    private void EndPan(bool updateNavigation = true)
    {
        if (!_isPanning) return;
        _isPanning = false;
        if (PreviewArea.IsMouseCaptured) PreviewArea.ReleaseMouseCapture();
        ApplyImageTransform();
        if (updateNavigation) UpdatePointerNavigation(Mouse.GetPosition(PreviewArea));
    }

    private void ResetZoom_Click(object sender, RoutedEventArgs e)
    {
        EndPan(); _zoomFactor = 1; _pan = new(); UpdateImageLayout();
    }

    private void PreviousImage_Click(object sender, RoutedEventArgs e) => ShowImage(_index - 1);
    private void NextImage_Click(object sender, RoutedEventArgs e) => ShowImage(_index + 1);
    private void Close_Click(object sender, RoutedEventArgs e) => ClosePreview();
    private void ClosePreview()
    {
        if (IsOverview || !HasOverview) Close();
        else ShowOverview();
    }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_findFile != null && Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Left or Key.Right)
        {
            NavigateFile(e.Key == Key.Left ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (IsOverview)
        {
            if (e.Key == Key.Escape) { if (!e.IsRepeat) Close(); }
            else if (e.Key is Key.Enter or Key.Space && OverviewImages.IsKeyboardFocusWithin && OverviewImages.SelectedIndex >= 0)
            { if (!e.IsRepeat) ShowImage(OverviewImages.SelectedIndex); }
            else return;
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Left: case Key.PageUp: ShowImage(_index - 1); break;
            case Key.Right: case Key.PageDown: ShowImage(_index + 1); break;
            case Key.Home: ShowImage(0); break;
            case Key.End: ShowImage(_images.Count - 1); break;
            case Key.Escape: case Key.Space: if (!e.IsRepeat) ClosePreview(); break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (HasOverview && !IsOverview && IsVisible && Owner?.IsVisible != false && !Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            ShowOverview();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        EndPan(false);
        _navigationHideTimer.Stop();
        _stop.Cancel();
        _ = _loading.ContinueWith(_ => _stop.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        PreviewImageView.Source = null; OverviewImages.ItemsSource = null; _images = [];
        base.OnClosed(e);
    }
}
