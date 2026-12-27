using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.DependencyInjection;
using TagEverything.UI.Helpers;
using TagEverything.Core.Services;

namespace TagEverything.UI.Controls;

public sealed class FilePreview : Grid
{
    public static readonly DependencyProperty ThumbnailProperty = DependencyProperty.Register(
        nameof(Thumbnail), typeof(object), typeof(FilePreview), new PropertyMetadata(null, OnPreviewChanged));
    public static readonly DependencyProperty FilePathProperty = DependencyProperty.Register(
        nameof(FilePath), typeof(string), typeof(FilePreview), new PropertyMetadata(null, OnPreviewChanged));
    public static readonly DependencyProperty RecordIdProperty = DependencyProperty.Register(
        nameof(RecordId), typeof(int), typeof(FilePreview), new PropertyMetadata(0, OnPreviewChanged));
    public static readonly DependencyProperty RevisionProperty = DependencyProperty.Register(
        nameof(Revision), typeof(string), typeof(FilePreview), new PropertyMetadata(string.Empty, OnPreviewChanged));

    private readonly Image _image = new()
    {
        Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(4)
    };
    private readonly PackIcon _placeholder = new()
    {
        Kind = PackIconKind.File, Width = 48, Height = 48,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private CancellationTokenSource? _request;
    private ThumbnailStoreService? _thumbnails;
    private ShellPreviewService? _shell;
    private CancellationTokenSource? _retry;
    private bool _queued;
    private int _attempt;

    public bool FillPreview { get; set; }
    public double PlaceholderSize
    {
        get => _placeholder.Width;
        set => _placeholder.Width = _placeholder.Height = value;
    }

    public object? Thumbnail { get => GetValue(ThumbnailProperty); set => SetValue(ThumbnailProperty, value); }
    public string? FilePath { get => (string?)GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }
    public int RecordId { get => (int)GetValue(RecordIdProperty); set => SetValue(RecordIdProperty, value); }
    public string Revision { get => (string)GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }

    public FilePreview()
    {
        IsHitTestVisible = false;
        _placeholder.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        Children.Add(_placeholder);
        Children.Add(_image);
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Loaded += (_, _) =>
        {
            _thumbnails = App.ServiceProvider.GetService<ThumbnailStoreService>();
            _shell = App.ServiceProvider.GetService<ShellPreviewService>();
            if (_thumbnails != null) _thumbnails.Invalidated += OnInvalidated;
            if (_shell != null) _shell.Invalidated += OnInvalidated;
            QueueRefresh();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible && IsLoaded) QueueRefresh(); else { _request?.Cancel(); _retry?.Cancel(); } };
        Unloaded += (_, _) =>
        {
            if (_thumbnails != null) _thumbnails.Invalidated -= OnInvalidated;
            if (_shell != null) _shell.Invalidated -= OnInvalidated;
            _thumbnails = null; _shell = null;
            _request?.Cancel(); _retry?.Cancel(); _image.Source = null;
        };
    }

    private void OnInvalidated(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() => QueueRefresh());
    private void QueueRefresh()
    {
        if (!IsLoaded || !IsVisible) return;
        _request?.Cancel(); _retry?.Cancel(); _attempt = 0;
        if (_queued) return;
        _queued = true;
        Dispatcher.InvokeAsync(() => { _queued = false; if (IsLoaded && IsVisible) RefreshPreview(); });
    }

    private static void OnPreviewChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var preview = (FilePreview)sender;
        preview._image.Source = null;
        preview._placeholder.Visibility = Visibility.Visible;
        if (preview.IsLoaded) preview.QueueRefresh();
    }

    private async void RefreshPreview()
    {
        if (!IsVisible) return;
        _request?.Cancel();
        var request = new CancellationTokenSource();
        _request = request;
        try
        {
            if (TryShow(Thumbnail as byte[])) return;
            if (RecordId > 0)
            {
                var stored = await App.ServiceProvider.GetRequiredService<ThumbnailStoreService>()
                    .ReadAsync(App.Settings.Current.LibraryPath, RecordId, Revision, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (TryShow(stored)) return;
            }
            if (FilePath is not { Length: > 0 } path) return;
            var bytes = await App.ServiceProvider.GetRequiredService<ShellPreviewService>().GetPreviewAsync(path, request.Token);
            if (!request.IsCancellationRequested && IsLoaded) TryShow(bytes, shell: true);
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested) { ScheduleRetry(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Default.Write("display-preview", FilePath, ex);
            if (!request.IsCancellationRequested) ScheduleRetry();
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            request.Dispose();
        }
    }

    private async void ScheduleRetry()
    {
        if (!IsLoaded || !IsVisible || _attempt >= 3) return;
        _retry?.Cancel();
        using var retry = new CancellationTokenSource(); _retry = retry;
        var delay = new[] { 250, 1000, 3000 }[_attempt++];
        try
        {
            await Task.Delay(delay, retry.Token);
            if (IsLoaded && IsVisible) RefreshPreview();
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(_retry, retry)) _retry = null; }
    }

    private bool TryShow(byte[]? bytes, bool shell = false)
    {
        if (bytes is not { Length: > 0 }) return false;
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            var cover = !shell && FillPreview && Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) >= 160;
            _image.MaxHeight = shell && FillPreview ? 88 : double.PositiveInfinity;
            _image.Stretch = cover ? Stretch.UniformToFill : Stretch.Uniform;
            _image.StretchDirection = cover ? StretchDirection.Both : StretchDirection.DownOnly;
            _image.Margin = cover ? new Thickness(0) : new Thickness(4);
            _image.Source = bitmap;
            _placeholder.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or FileFormatException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }
}
