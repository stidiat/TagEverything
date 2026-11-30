using System.Diagnostics;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TagEverything.Core.Services;

public sealed record BackupProgress(string Stage, double Percent, bool CanCancel = true, string? Detail = null);

public sealed partial class LibraryBackupService
{
    private static void Report(IProgress<BackupProgress>? progress, string stage, double percent, bool canCancel = true, string? detail = null) =>
        progress?.Report(new(stage, Math.Clamp(percent, 0, 100), canCancel, detail));

    private static async Task CopyWithProgressAsync(Stream input, Stream output, long length, string stage,
        CancellationToken token, IProgress<BackupProgress>? progress)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long copied = 0;
            var clock = Stopwatch.StartNew();
            Report(progress, stage, 0);
            while (true)
            {
                var count = await input.ReadAsync(buffer, token);
                if (count == 0) break;
                copied = checked(copied + count);
                if (copied > length) throw new IOException("备份条目的实际大小超过声明大小。");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                if (clock.ElapsedMilliseconds >= 100)
                {
                    Report(progress, stage, copied * 100d / Math.Max(1, length), detail: $"{copied:N0} / {length:N0} 字节");
                    clock.Restart();
                }
            }
            if (copied != length) throw new IOException("备份条目不完整。");
            Report(progress, stage, 100);
            token.ThrowIfCancellationRequested();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<string> HashWithProgressAsync(Stream file, CancellationToken token, Action<long> report)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            var clock = Stopwatch.StartNew();
            long read = 0;
            while (true)
            {
                var count = await file.ReadAsync(buffer, token);
                if (count == 0) break;
                hash.AppendData(buffer, 0, count); read += count;
                if (clock.ElapsedMilliseconds >= 100) { report(read); clock.Restart(); }
            }
            report(read); token.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void CopySqlite(SqliteConnection source, SqliteConnection target, CancellationToken token,
        IProgress<BackupProgress>? progress, string stage, bool canCancel = true)
    {
        token.ThrowIfCancellationRequested();
        using var backup = raw.sqlite3_backup_init(target.Handle, "main", source.Handle, "main");
        if (backup == null || backup.IsInvalid) throw new SqliteException("无法创建数据库快照。", raw.sqlite3_errcode(target.Handle));
        var clock = Stopwatch.StartNew();
        var busy = Stopwatch.StartNew();
        Report(progress, stage, 0, canCancel);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = raw.sqlite3_backup_step(backup, 128);
            if (result == raw.SQLITE_DONE) break;
            if (result is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                if (busy.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("数据库繁忙，请稍后再试。");
                if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
                continue;
            }
            if (result != raw.SQLITE_OK) throw new SqliteException("复制数据库失败。", result);
            busy.Restart();
            if (clock.ElapsedMilliseconds >= 100)
            {
                var total = raw.sqlite3_backup_pagecount(backup);
                Report(progress, stage, (total - raw.sqlite3_backup_remaining(backup)) * 100d / Math.Max(1, total), canCancel);
                clock.Restart();
            }
        }
        var finished = raw.sqlite3_backup_finish(backup);
        if (finished != raw.SQLITE_OK) throw new SqliteException("提交数据库快照失败。", finished);
        Report(progress, stage, 100, canCancel);
    }

    private static long DatabaseSize(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString); connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private void RequireSpace(params (string Path, long Bytes)[] requirements)
    {
        foreach (var group in requirements.GroupBy(r => DiskVolume(r.Path), StringComparer.OrdinalIgnoreCase))
        {
            var path = group.First().Path;
            while (!Directory.Exists(path)) path = Path.GetDirectoryName(path) ?? throw new IOException("无法检查目标磁盘空间。");
            var bytes = group.Aggregate(0L, (sum, item) => checked(sum + item.Bytes));
            var required = checked(bytes + Math.Max(16L * 1024 * 1024, bytes / 20));
            var free = availableSpace?.Invoke(path) ?? FreeSpace(path);
            if (free < required) throw new IOException($"磁盘空间不足：{group.Key} 预计需要 {required / 1048576d:N1} MB，可用 {free / 1048576d:N1} MB。");
        }
    }

    private static string DiskVolume(string path)
    {
        path = Path.GetFullPath(path);
        while (!Directory.Exists(path)) path = Path.GetDirectoryName(path) ?? throw new IOException("无法检查目标磁盘。");
        if (!OperatingSystem.IsWindows()) return DriveInfo.GetDrives().Where(d => path.StartsWith(d.Name, StringComparison.Ordinal))
            .OrderByDescending(d => d.Name.Length).First().Name;
        var mount = new System.Text.StringBuilder(32768);
        if (!GetVolumePathName(path, mount, (uint)mount.Capacity)) throw new IOException("无法检查目标磁盘。", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        var volume = new System.Text.StringBuilder(128);
        return GetVolumeNameForVolumeMountPoint(mount.ToString(), volume, (uint)volume.Capacity) ? volume.ToString() : mount.ToString();
    }

    private static long FreeSpace(string path)
    {
        if (!OperatingSystem.IsWindows()) return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
        if (!GetDiskFreeSpaceEx(path, out var available, out _, out _)) throw new IOException("无法检查可用磁盘空间。", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        return (long)Math.Min(available, long.MaxValue);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, System.Text.StringBuilder volume, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, System.Text.StringBuilder volume, uint size);
}
