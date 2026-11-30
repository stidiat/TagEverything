using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using TagEverything.Core.Services;

namespace TagEverything.UI.Helpers;

/// <summary>Retrieves Explorer previews off the UI thread. These images are display-only.</summary>
public sealed class ShellPreviewService : IDisposable
{
    public event EventHandler? Invalidated;
    public void RefreshVisible() => Invalidated?.Invoke(this, EventArgs.Empty);
    public void ClearCache() { _cache.Clear(); RefreshVisible(); }
    public void Dispose() => _cache.Clear();
    private readonly SemaphoreSlim _gate = new(2, 2);
    private readonly Func<string, CancellationToken, Task<byte[]?>> _runner;
    private readonly TimeSpan _timeout;
    private readonly AsyncLruCache<string, byte[]?> _cache = new(256, 32 * 1024 * 1024, (_, bytes) => bytes?.LongLength ?? 0);
    public ShellPreviewService() : this(RunProcessAsync, TimeSpan.FromSeconds(5)) { }
    public ShellPreviewService(Func<string, CancellationToken, Task<byte[]?>> runner, TimeSpan timeout) { _runner = runner; _timeout = timeout; }

    public async Task<byte[]?> GetPreviewAsync(string path, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string key;
        try
        {
            var info = new FileInfo(path);
            key = info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"
                : "type:" + info.Extension;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }

        return await _cache.GetAsync(key.ToUpperInvariant(), sharedToken => ExtractAsync(path, sharedToken), token);
    }

    private async Task<byte[]?> ExtractAsync(string path, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(_timeout);
            try { return await _runner(path, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested) { throw new PreviewTransientException("系统预览读取超时。", ex); }
        }
        finally { _gate.Release(); }
    }

    private static async Task<byte[]?> RunProcessAsync(string path, CancellationToken token)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TagEverything-Shell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, "preview.png");
        using var process = new Process();
        try
        {
            process.StartInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
                process.StartInfo.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            foreach (var argument in new[] { "--shell-preview", path, output }) process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            using var stop = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } });
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            if (process.ExitCode == 1) return null;
            if (process.ExitCode != 0 || !File.Exists(output)) throw new PreviewTransientException("系统预览进程未能完成读取。");
            return await File.ReadAllBytesAsync(output, token).ConfigureAwait(false);
        }
        finally
        {
            try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync().ConfigureAwait(false); } } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            Directory.Delete(directory, true);
        }
    }

    public static int RunWorker(string[] args)
    {
        if (args.Length != 3 || args[0] != "--shell-preview") return 2;
        var output = Path.GetFullPath(args[2]);
        var parent = Path.GetDirectoryName(output)!;
        if (Path.GetFileName(output) != "preview.png" || !Path.GetFileName(parent).StartsWith("TagEverything-Shell-", StringComparison.Ordinal) ||
            !parent.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) return 2;
        try
        {
            var bytes = Extract(args[1]);
            if (bytes == null) return 1;
            using var file = new FileStream(output, FileMode.CreateNew); file.Write(bytes); return 0;
        }
        catch { return 3; }
    }

    private static byte[]? Extract(string path)
    {
        if (File.Exists(path))
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            IShellItemImageFactory? factory = null;
            try
            {
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) >= 0 && factory != null)
                {
                    // Default flags: thumbnail if supported, otherwise the item's icon.
                    foreach (var flags in new uint[] { 0, 4 })
                    {
                        IntPtr bitmap = IntPtr.Zero;
                        try
                        {
                            if (factory.GetImage(new NativeSize { Width = 256, Height = 256 }, flags, out bitmap) >= 0 && bitmap != IntPtr.Zero)
                                return Encode(Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()));
                        }
                        finally { if (bitmap != IntPtr.Zero) DeleteObject(bitmap); }
                    }
                }
            }
            catch (COMException) { /* Use the associated type icon below. */ }
            finally { if (factory != null) Marshal.ReleaseComObject(factory); }
        }

        // USEFILEATTRIBUTES also works if the physical file is no longer present.
        var result = SHGetFileInfo(path, 0x80, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100 | 0x10);
        try
        {
            return result != IntPtr.Zero && info.Icon != IntPtr.Zero
                ? Encode(Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()))
                : null;
        }
        finally { if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon); }
    }

    private static byte[] Encode(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Width; public int Height; }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
}

public sealed class PreviewTransientException(string message, Exception? inner = null) : IOException(message, inner);
