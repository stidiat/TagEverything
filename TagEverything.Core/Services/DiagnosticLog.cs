using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TagEverything.Core.Services;

// Diagnostics must never interrupt importing or preview fallback, even on an unwritable disk.
public sealed class DiagnosticLog(string directory, long maximumBytes = 2 * 1024 * 1024, int retainedFiles = 3)
{
    private readonly object _gate = new();
    public static DiagnosticLog Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TagEverything", "logs"));

    public void Write(string operation, string? path, Exception? exception = null, string? message = null)
    {
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                TimestampUtc = DateTime.UtcNow, Operation = operation, Path = path,
                ErrorType = exception?.GetType().FullName, Message = message ?? exception?.Message,
                Exception = exception?.ToString()
            }) + Environment.NewLine;
            lock (_gate)
            {
                Directory.CreateDirectory(directory);
                var current = Path.Combine(directory, "diagnostic.log");
                if (File.Exists(current) && new FileInfo(current).Length + Encoding.UTF8.GetByteCount(line) > maximumBytes)
                {
                    var count = Math.Clamp(retainedFiles, 1, 10);
                    for (var i = count - 1; i >= 1; i--)
                    {
                        var source = i == 1 ? current : current + "." + (i - 1);
                        if (File.Exists(source)) File.Move(source, current + "." + i, true);
                    }
                    if (count == 1) File.Delete(current);
                }
                File.AppendAllText(current, line, new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }
    }
}

public sealed class DiagnosticTraceListener : TraceListener
{
    public override void Write(string? message) => WriteLine(message);
    public override void WriteLine(string? message) => DiagnosticLog.Default.Write("application", null, message: message);
}
