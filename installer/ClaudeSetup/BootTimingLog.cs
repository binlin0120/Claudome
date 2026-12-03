using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ClaudeSetup;

internal static class BootTimingLog
{
    private static readonly object Gate = new();
    private static readonly AsyncLocal<string?> CurrentRunId = new();

    internal static string BeginRun(SetupOptions options, string kind)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        CurrentRunId.Value = id;
        Record(options, "run_begin", 0, kind);
        return id;
    }

    internal static void Record(SetupOptions? options, string stage, long elapsedMs, string detail = "")
    {
        if (options is null || string.IsNullOrWhiteSpace(options.Root)) return;
        try
        {
            var privateDir = options.Private;
            if (!Directory.Exists(privateDir)) return;
            var file = Path.Combine(privateDir, "boot-timings.jsonl");
            var line = JsonSerializer.Serialize(new
            {
                utc = DateTime.UtcNow.ToString("O"),
                run = CurrentRunId.Value ?? "",
                stage,
                ms = elapsedMs,
                detail
            });
            lock (Gate)
            {
                if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                {
                    var keep = File.ReadLines(file).TakeLast(200).ToArray();
                    File.WriteAllLines(file, keep, new UTF8Encoding(false));
                }
                File.AppendAllText(file, line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch
        {
            // Timing logs are diagnostic only and must never fail boot or validation.
        }
    }

    internal static async Task<T> MeasureAsync<T>(SetupOptions? options, string stage, Func<Task<T>> action, Func<T, string>? describe = null)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await action();
            Record(options, stage, sw.ElapsedMilliseconds, describe?.Invoke(result) ?? "ok");
            return result;
        }
        catch (Exception ex)
        {
            Record(options, stage, sw.ElapsedMilliseconds, "error:" + ex.GetType().Name);
            throw;
        }
    }

    internal static async Task MeasureAsync(SetupOptions? options, string stage, Func<Task> action, string detail = "ok")
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await action();
            Record(options, stage, sw.ElapsedMilliseconds, detail);
        }
        catch (Exception ex)
        {
            Record(options, stage, sw.ElapsedMilliseconds, "error:" + ex.GetType().Name);
            throw;
        }
    }
}
