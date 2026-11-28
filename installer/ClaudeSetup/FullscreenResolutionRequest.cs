using System.Windows;

namespace ClaudeSetup;

internal sealed record FullscreenAdaptationResult(string Message, string? GuestMode = null);

internal sealed class FullscreenResolutionRequest
{
    private CancellationTokenSource? pending;
    private readonly SemaphoreSlim requestGate = new(1);
    private (long Generation, int Width, int Height) lastRequest;
    public string? GuestModeReadback { get; private set; }

    public void Cancel()
    {
        lastRequest = default;
        GuestModeReadback = null;
        pending?.Cancel();
    }

    public async Task TryAdaptAsync(double width, double height, DpiScale dpi, HyperVRdpConsoleHost host,
        Func<int, int, CancellationToken, Task<FullscreenAdaptationResult?>> adapt, Action<string> display, bool explicitRequest = false)
    {
        var tier = HyperVRdpDisplayGeometry.FullscreenTier(width, height, dpi, host.SourceWidth, host.SourceHeight);
        if (tier.Width == 0)
        {
            if (explicitRequest)
                display(host.SourceWidth > 0 && host.SourceHeight > 0
                    ? $"来宾画面 {host.SourceWidth}×{host.SourceHeight} 已满足当前全屏尺寸。"
                    : "来宾会话未报告源分辨率。当前可用画面区域没有超过 1080p。");
            return;
        }
        var requested = (Generation: host.ActiveGeneration, tier.Width, tier.Height);
        if (!explicitRequest && lastRequest == requested) return;
        Cancel();
        lastRequest = requested;
        using var current = new CancellationTokenSource();
        pending = current;
        try
        {
            await Task.Delay(250, current.Token);
            display($"正在请求来宾分辨率 {tier.Width}×{tier.Height}…");
            await requestGate.WaitAsync(current.Token);
            FullscreenAdaptationResult? result;
            try { result = await adapt(tier.Width, tier.Height, current.Token); }
            finally { requestGate.Release(); }
            if (!current.IsCancellationRequested && host.ActiveGeneration == requested.Generation && result is not null)
            {
                GuestModeReadback = result.GuestMode;
                display(result.Message);
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!current.IsCancellationRequested && host.ActiveGeneration == requested.Generation)
                display("来宾分辨率暂未适配，已保留当前画面。 " + Redaction.SafeError(ex) +
                    (explicitRequest ? "" : " 可在「更多 → 适配显示区域」手动重试。"));
        }
        finally { if (ReferenceEquals(pending, current)) pending = null; }
    }
}
