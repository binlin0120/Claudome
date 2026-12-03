using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Input;
using System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace ClaudeSetup;

internal enum HyperVDesktopMode
{
    None,
    EmbeddedRdp,
    StandaloneRdp,
    FallbackVmConnect
}

internal readonly record struct HyperVRdpConnectionProfile(
    string Server,
    int Port,
    string VmId,
    string Pcb,
    int AuthenticationLevel,
    bool NegotiateSecurityLayer,
    bool EnableCredSspSupport,
    string AuthenticationServiceClass,
    bool DisableCredentialsDelegation,
    bool SmartSizing,
    bool RedirectDrives,
    bool RedirectPrinters,
    bool RedirectPorts,
    bool RedirectSmartCards,
    bool RedirectPosDevices,
    bool RedirectDevices,
    bool RedirectDynamicDevices,
    bool RedirectDynamicDrives,
    int AudioRedirectionMode,
    bool AudioCaptureRedirectionMode,
    bool RedirectClipboard)
{
    internal static HyperVRdpConnectionProfile CreateVerifiedBasic(string vmId)
    {
        if (!Guid.TryParseExact(vmId, "D", out var parsed))
            throw new SetupException("当前任务缺少已核验的虚拟机标识，无法建立 B 路线控制台连接。");
        var normalized = parsed.ToString("D");
        return new(
            Server: "localhost",
            Port: 2179,
            VmId: normalized,
            Pcb: normalized, // Basic VMRDP strictly omits ";EnhancedMode=1" so host Enhanced Session stays disabled.
            AuthenticationLevel: 0,
            NegotiateSecurityLayer: false,
            EnableCredSspSupport: true,
            AuthenticationServiceClass: "Microsoft Virtual Machine Console Service",
            DisableCredentialsDelegation: true,
            SmartSizing: true,
            RedirectDrives: false,
            RedirectPrinters: false,
            RedirectPorts: false,
            RedirectSmartCards: false,
            RedirectPosDevices: false,
            RedirectDevices: false,
            RedirectDynamicDevices: false,
            RedirectDynamicDrives: false,
            AudioRedirectionMode: 2,
            AudioCaptureRedirectionMode: false,
            RedirectClipboard: false);
    }

    internal bool EnhancedMode => Pcb.EndsWith(";EnhancedMode=1", StringComparison.OrdinalIgnoreCase);

    internal static HyperVRdpConnectionProfile CreateVerifiedEnhancedAudio(string vmId, bool audioPlayback, bool audioCapture)
    {
        var basic = CreateVerifiedBasic(vmId);
        if (!audioPlayback && !audioCapture) return basic;
        return basic with
        {
            Pcb = basic.VmId + ";EnhancedMode=1",
            AudioRedirectionMode = audioPlayback ? 0 : 2,
            AudioCaptureRedirectionMode = audioCapture
        };
    }
}

internal readonly record struct HyperVRdpFrameLayout(
    Rect Bounds,
    bool IsSource16By9,
    int SourceWidth,
    int SourceHeight,
    string StatusText);

internal static class HyperVRdpDisplayGeometry
{
    private const double Target16By9 = 16.0 / 9.0;
    private const double AspectTolerance = 0.03;

    internal static bool Is16By9(int width, int height) =>
        width > 0 && height > 0 && Math.Abs((width / (double)height) - Target16By9) <= AspectTolerance;

    internal static Rect ComputeCenteredAspectFrame(double availableWidth, double availableHeight, double aspectRatio)
    {
        if (availableWidth <= 0 || availableHeight <= 0 || aspectRatio <= 0 ||
            double.IsNaN(availableWidth) || double.IsNaN(availableHeight) ||
            double.IsInfinity(availableWidth) || double.IsInfinity(availableHeight))
            return new Rect(0, 0, 0, 0);

        var widthFromHeight = availableHeight * aspectRatio;
        double width;
        double height;
        if (widthFromHeight <= availableWidth)
        {
            width = Math.Floor(widthFromHeight);
            height = Math.Floor(availableHeight);
        }
        else
        {
            width = Math.Floor(availableWidth);
            height = Math.Floor(availableWidth / aspectRatio);
        }
        width = Math.Max(1, Math.Min(width, availableWidth));
        height = Math.Max(1, Math.Min(height, availableHeight));
        var x = Math.Max(0, Math.Floor((availableWidth - width) / 2.0));
        var y = Math.Max(0, Math.Floor((availableHeight - height) / 2.0));
        return new Rect(x, y, width, height);
    }

    internal static HyperVRdpFrameLayout ComputeForSource(double availableWidth, double availableHeight, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            var fallback = ComputeCenteredAspectFrame(availableWidth, availableHeight, Target16By9);
            return new(fallback, true, 0, 0, "桌面已连接，正在等待来宾分辨率。");
        }
        var is16By9 = Is16By9(sourceWidth, sourceHeight);
        var ratio = is16By9 ? Target16By9 : sourceWidth / (double)sourceHeight;
        var bounds = ComputeCenteredAspectFrame(availableWidth, availableHeight, ratio);
        var status = is16By9
            ? $"来宾桌面 {sourceWidth}×{sourceHeight}，按比例显示。"
            : $"已按原比例完整显示来宾桌面（源画面 {sourceWidth}×{sourceHeight}，非 16:9 无裁切 · 设备隔离已锁定）。";
        return new(bounds, is16By9, sourceWidth, sourceHeight, status);
    }

    internal static (int Width, int Height) RecommendInitialVideoLimit(int monitorWidth, int monitorHeight)
    {
        var frame = ComputeCenteredAspectFrame(monitorWidth, monitorHeight, Target16By9);
        if (frame.Width <= 1936 && frame.Height <= 1096) return (1920, 1080);
        if (frame.Width <= 2560 && frame.Height <= 1440) return (2560, 1440);
        return (3840, 2160);
    }

    internal static (int Width, int Height) FullscreenTier(double availableWidth, double availableHeight, DpiScale dpi,
        int sourceWidth, int sourceHeight)
    {
        var frame = ComputeCenteredAspectFrame(availableWidth * dpi.DpiScaleX, availableHeight * dpi.DpiScaleY, Target16By9);
        if (frame.Width <= 1936 && frame.Height <= 1096) return default;
        // Basic VMRDP can render a desktop without emitting a source-size event.
        var knownSource = sourceWidth > 0 && sourceHeight > 0;
        if (knownSource && frame.Width <= sourceWidth + 16 && frame.Height <= sourceHeight + 16) return default;
        if (knownSource && sourceWidth >= 3840 && sourceHeight >= 2160) return default;
        if (frame.Width <= 2560 && frame.Height <= 1440) return (2560, 1440);
        return (3840, 2160);
    }

    internal static bool ShouldUseRouteB(string platformId, bool guestReady, bool explicitFallbackToA) =>
        platformId == "hyperv" && guestReady && !explicitFallbackToA;
}

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpExtendedSettings
{
    void set_Property([MarshalAs(UnmanagedType.BStr)] string propertyName, [In] ref object value);
    void get_Property([MarshalAs(UnmanagedType.BStr)] string propertyName, out object value);
}

[ComImport, Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
internal interface IMsTscAxEvents
{
    [DispId(1)] void OnConnecting();
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(11)] void OnWarning(int warningCode);
    [DispId(12)] void OnRemoteDesktopSizeChange(int width, int height);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class HyperVRdpEventSink(Action<string, int, int> callback) : IMsTscAxEvents
{
    public void OnConnecting() => callback("OnConnecting", 0, 0);
    public void OnConnected() => callback("OnConnected", 0, 0);
    public void OnLoginComplete() => callback("OnLoginComplete", 0, 0);
    public void OnDisconnected(int discReason) => callback("OnDisconnected", discReason, 0);
    public void OnFatalError(int errorCode) => callback("OnFatalError", errorCode, 0);
    public void OnWarning(int warningCode) => callback("OnWarning", warningCode, 0);
    public void OnRemoteDesktopSizeChange(int width, int height) => callback("OnRemoteDesktopSizeChange", width, height);
}

internal sealed class HyperVRdpAxControl : WinForms.AxHost
{
    // Microsoft RDP Client Control - version 9 (public Basic VMRDP + SmartSizing + IMsRdpExtendedSettings)
    private const string Rdp9Clsid = "a3bc03a0-041d-42e3-ad22-882b7865c9c5";
    private object? ocx;
    private IConnectionPoint? eventPoint;
    private int eventCookie;
    private HyperVRdpEventSink? sink;

    internal Action<string, int, int>? EventReceived;

    public HyperVRdpAxControl() : base(Rdp9Clsid)
    {
        Dock = WinForms.DockStyle.Fill;
    }

    internal object? Ocx => ocx;

    protected override void AttachInterfaces()
    {
        ocx = GetOcx();
        if (ocx is IConnectionPointContainer cpc)
        {
            var iid = typeof(IMsTscAxEvents).GUID;
            try
            {
                cpc.FindConnectionPoint(ref iid, out eventPoint);
                if (eventPoint is not null)
                {
                    sink = new HyperVRdpEventSink((ev, a, b) => EventReceived?.Invoke(ev, a, b));
                    eventPoint.Advise(sink, out eventCookie);
                }
            }
            catch { }
        }
    }

    protected override void DetachSink()
    {
        if (eventPoint is not null && eventCookie != 0)
        {
            try { eventPoint.Unadvise(eventCookie); } catch { }
            eventCookie = 0;
            eventPoint = null;
        }
        base.DetachSink();
    }
}

internal sealed class HyperVRdpConsoleHost : IDisposable
{
    private readonly WindowsFormsHost host = new();
    private HyperVRdpAxControl? control;
    private TaskCompletionSource<bool>? pendingConnect;
    private TaskCompletionSource<bool>? pendingEnhancedStability;
    private TaskCompletionSource<bool>? pendingDisconnect;
    private long sessionGeneration;
    private bool intentionalDisconnect;
    private bool disposed;

    public FrameworkElement View => host;
    public bool IsConnected { get; private set; }
    public bool IsConnecting => pendingConnect is not null || pendingEnhancedStability is not null;
    public bool LastDisconnectedWasEnhanced { get; private set; }
    public string ConnectedVmId { get; private set; } = "";
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    internal long ActiveGeneration => Volatile.Read(ref sessionGeneration);

    public event Action<int, int>? SourceSizeChanged;
    public event Action<string>? Connected;
    public event Action<bool, int, string>? Disconnected;

    internal static bool ShouldProcessGenerationEvent(long eventGeneration, long currentGeneration) =>
        eventGeneration > 0 && eventGeneration == currentGeneration;

    private void EnsureControl()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (control is not null) return;
        var created = new HyperVRdpAxControl();
        control = created;
        created.EventReceived = (name, first, second) => HandleComEvent(created, name, first, second);
        host.Child = created;
        created.CreateControl();
    }

    private void HandleComEvent(HyperVRdpAxControl source, string name, int arg1, int arg2)
    {
        var eventGeneration = Volatile.Read(ref sessionGeneration);
        host.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || !ReferenceEquals(control, source) ||
                !ShouldProcessGenerationEvent(eventGeneration, Volatile.Read(ref sessionGeneration)))
                return;
            switch (name)
            {
                case "OnRemoteDesktopSizeChange":
                    if (arg1 > 0 && arg2 > 0)
                    {
                        SourceWidth = arg1;
                        SourceHeight = arg2;
                        SourceSizeChanged?.Invoke(arg1, arg2);
                    }
                    break;
                case "OnConnected":
                case "OnLoginComplete":
                    // Do NOT short-circuit pendingEnhancedStability on OnLoginComplete:
                    // Enhanced Session can drop immediately after OnLoginComplete (e.g. display driver ext=17),
                    // so stability must still hold through the bounded confirmation window.
                    if (!IsConnected)
                    {
                        IsConnected = true;
                        pendingConnect?.TrySetResult(true);
                        Connected?.Invoke(ConnectedVmId);
                    }
                    break;
                case "OnDisconnected":
                    var expected = intentionalDisconnect;
                    intentionalDisconnect = false;
                    IsConnected = false;
                    LastDisconnectedWasEnhanced = ActiveProfile?.EnhancedMode == true;
                    var desc = "";
                    try
                    {
                        if (control?.Ocx is not null)
                        {
                            dynamic ocx = control.Ocx;
                            int extReason = (int)ocx.ExtendedDisconnectReason;
                            desc = $"ext={extReason}:{(string)ocx.GetErrorDescription((uint)arg1, (uint)extReason)}";
                        }
                    }
                    catch { }
                    LastDisconnectCode = arg1;
                    LastDisconnectDesc = desc;
                    var duringConnect = IsConnecting;
                    pendingConnect?.TrySetResult(false);
                    pendingEnhancedStability?.TrySetResult(false);
                    pendingDisconnect?.TrySetResult(true);
                    if (!duringConnect)
                        Disconnected?.Invoke(expected, arg1, desc);
                    break;
                case "OnFatalError":
                    IsConnected = false;
                    LastDisconnectedWasEnhanced = ActiveProfile?.EnhancedMode == true;
                    LastDisconnectCode = arg1;
                    LastDisconnectDesc = $"FatalError({arg1})";
                    var duringFatalConnect = IsConnecting;
                    pendingConnect?.TrySetResult(false);
                    pendingEnhancedStability?.TrySetResult(false);
                    pendingDisconnect?.TrySetResult(true);
                    if (!duringFatalConnect)
                        Disconnected?.Invoke(false, arg1, $"RDP 控件致命错误 ({arg1})");
                    break;
            }
        });
    }

    public HyperVRdpConnectionProfile? ActiveProfile { get; private set; }
    public bool EnhancedFallbackOccurred { get; private set; }
    public int LastDisconnectCode { get; private set; }
    public string LastDisconnectDesc { get; private set; } = "";
    public int EnhancedDisconnectCode { get; private set; }
    public string EnhancedDisconnectDesc { get; private set; } = "";
    public string EnhancedFailureDetail { get; private set; } = "";
    public bool IsEnhancedAudioActive => IsConnected && ActiveProfile?.EnhancedMode == true;

    internal static string DescribeEnhancedAudioFallback(int disconnectCode, string disconnectDesc) =>
        disconnectCode == 3 && !string.IsNullOrEmpty(disconnectDesc) &&
        disconnectDesc.Contains("ext=17", StringComparison.OrdinalIgnoreCase)
            ? "增强音频会话被来宾显示驱动中止（code=3 / ext=17，已在当前 Windows 26300 + GPU-P 环境复现），已自动回退基础会话并保留原有共享 GPU 配置。如需使用增强会话声音/麦克风，可自行在「更多 ▾ → 共享 GPU」关闭后重启虚拟机。"
            : disconnectCode != 0
                ? $"增强音频会话已断开（code={disconnectCode}），已自动回退基础会话并停止音频/麦克风重定向（原有共享 GPU 配置已保留）。"
                : "增强音频会话暂不可用，已自动回退基础会话（原有共享 GPU 配置已保留；待来宾登录桌面且无显示驱动冲突时可再次开启）。";

    internal static async Task<bool> ConfirmEnhancedStabilityAsync(
        Task<bool> disconnectSignal, Func<bool> isStillConnected, TimeSpan window, CancellationToken token)
    {
        using var stableCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        stableCts.CancelAfter(window);
        try
        {
            return await disconnectSignal.WaitAsync(stableCts.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return isStillConnected();
        }
    }

    public async Task<bool> ConnectAsync(string vmId, CancellationToken token, bool audioPlayback = false, bool audioCapture = false)
    {
        EnhancedFallbackOccurred = false;
        EnhancedDisconnectCode = 0;
        EnhancedDisconnectDesc = "";
        EnhancedFailureDetail = "";
        if (audioPlayback || audioCapture)
        {
            var enhanced = HyperVRdpConnectionProfile.CreateVerifiedEnhancedAudio(vmId, audioPlayback, audioCapture);
            if (await ConnectProfileAsync(enhanced, token))
                return true;
            token.ThrowIfCancellationRequested();
            EnhancedDisconnectCode = LastDisconnectCode;
            EnhancedDisconnectDesc = LastDisconnectDesc;
            EnhancedFailureDetail = $"code={EnhancedDisconnectCode};desc={EnhancedDisconnectDesc}";
            EnhancedFallbackOccurred = true;
        }
        return await ConnectProfileAsync(HyperVRdpConnectionProfile.CreateVerifiedBasic(vmId), token);
    }

    private async Task<bool> ConnectProfileAsync(HyperVRdpConnectionProfile profile, CancellationToken token)
    {
        if (!await DisconnectAndWaitAsync(TimeSpan.FromSeconds(3)))
            throw new SetupException("未能确认上一个 B 路线桌面会话断开，已阻止重复连接以避免会话冲突。");
        token.ThrowIfCancellationRequested();

        // Do not reuse the previous paint surface or its events when opening a new RDP session.
        // Recreate it only after confirming the old connection is released.
        if (control is { } previous)
        {
            control = null;
            previous.EventReceived = null;
            host.Child = null;
            previous.Dispose();
        }
        EnsureControl();
        if (control?.Ocx is null)
            throw new SetupException("无法初始化本机 RDP 桌面控件，请回退原生控制台。");

        Interlocked.Increment(ref sessionGeneration);
        SourceWidth = 0;
        SourceHeight = 0;
        ConnectedVmId = profile.VmId;
        ActiveProfile = profile;
        intentionalDisconnect = false;
        LastDisconnectedWasEnhanced = false;
        LastDisconnectCode = 0;
        LastDisconnectDesc = "";
        pendingConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingEnhancedStability = profile.EnhancedMode
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        ApplyProfile(control.Ocx, profile);
        dynamic ocx = control.Ocx;
        ocx.Connect();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(profile.EnhancedMode ? TimeSpan.FromSeconds(25) : TimeSpan.FromSeconds(12));
        try
        {
            var ok = await pendingConnect.Task.WaitAsync(timeout.Token);
            if (ok && profile.EnhancedMode && pendingEnhancedStability is { } stability)
            {
                // Enhanced Session (VMBus) can fire OnConnected/OnLoginComplete and still drop ~1-1.5s later
                // with code=3 / ext=17 (ERRINFO_CLOSE_STACK_ON_DRIVER_FAILURE). Confirm stability before accepting.
                ok = await ConfirmEnhancedStabilityAsync(
                    stability.Task, () => IsConnected && IsOcxStillConnected(), TimeSpan.FromMilliseconds(2500), token);
            }
            if (!ok)
            {
                ActiveProfile = null;
                await DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
            }
            return ok;
        }
        catch (OperationCanceledException)
        {
            ActiveProfile = null;
            await DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
            if (token.IsCancellationRequested) throw;
            return false;
        }
        finally
        {
            pendingConnect = null;
            pendingEnhancedStability = null;
        }
    }

    private bool IsOcxStillConnected()
    {
        if (control?.Ocx is null) return false;
        try
        {
            dynamic ocx = control.Ocx;
            return (short)ocx.Connected != 0;
        }
        catch
        {
            return IsConnected;
        }
    }

    public async Task<bool> DisconnectAndWaitAsync(TimeSpan timeout)
    {
        if (disposed || control?.Ocx is null)
        {
            IsConnected = false;
            ConnectedVmId = "";
            return true;
        }
        var shouldDisconnect = IsConnected || IsOcxStillConnected();
        if (!shouldDisconnect)
        {
            IsConnected = false;
            ConnectedVmId = "";
            return true;
        }

        intentionalDisconnect = true;
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingDisconnect = waiter;
        var confirmed = false;
        try
        {
            dynamic ocx = control.Ocx;
            ocx.Disconnect();
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await waiter.Task.WaitAsync(cts.Token);
                confirmed = true;
            }
            catch (OperationCanceledException)
            {
                confirmed = !IsOcxStillConnected();
            }
        }
        catch
        {
            confirmed = !IsOcxStillConnected();
        }
        finally
        {
            pendingDisconnect = null;
            intentionalDisconnect = false;
            if (confirmed)
            {
                Interlocked.Increment(ref sessionGeneration);
                IsConnected = false;
                ConnectedVmId = "";
            }
        }
        return confirmed;
    }

    internal static void ApplyProfile(object rawOcx, HyperVRdpConnectionProfile p)
    {
        try
        {
            dynamic ocx = rawOcx;
            ocx.Server = p.Server;
            ocx.ColorDepth = 32;
            ocx.DesktopWidth = 1920;
            ocx.DesktopHeight = 1080;

            dynamic adv2 = ocx.AdvancedSettings2 ?? throw new SetupException("缺少 RDP AdvancedSettings2 接口。");
            adv2.RDPPort = p.Port;
            adv2.SmartSizing = p.SmartSizing;
            adv2.RedirectDrives = p.RedirectDrives;
            adv2.RedirectPrinters = p.RedirectPrinters;
            adv2.RedirectPorts = p.RedirectPorts;
            adv2.RedirectSmartCards = p.RedirectSmartCards;
            adv2.ConnectToServerConsole = false;

            dynamic adv5 = ocx.AdvancedSettings5 ?? throw new SetupException("缺少 RDP AdvancedSettings5 接口。");
            adv5.AuthenticationLevel = p.AuthenticationLevel;
            adv5.RedirectClipboard = p.RedirectClipboard;

            dynamic adv7 = ocx.AdvancedSettings7 ?? throw new SetupException("缺少 RDP AdvancedSettings7 接口。");
            adv7.PCB = p.Pcb;
            adv7.EnableCredSspSupport = p.EnableCredSspSupport;
            adv7.AudioRedirectionMode = p.AudioRedirectionMode;
            adv7.AudioCaptureRedirectionMode = p.AudioCaptureRedirectionMode;

            dynamic adv8 = ocx.AdvancedSettings8 ?? throw new SetupException("缺少 RDP AdvancedSettings8 接口。");
            adv8.NegotiateSecurityLayer = p.NegotiateSecurityLayer;

            dynamic adv9 = ocx.AdvancedSettings9 ?? throw new SetupException("缺少 RDP AdvancedSettings9 接口。");
            adv9.AuthenticationServiceClass = p.AuthenticationServiceClass;

            if (rawOcx is not IMsRdpExtendedSettings ext)
                throw new SetupException("RDP 控件不支持 IMsRdpExtendedSettings，无法锁定凭据隔离策略。");

            // DisableCredentialsDelegation is a verified mandatory IMsRdpExtendedSettings property on MsRdpClient9.
            SetMandatoryExt(ext, "DisableCredentialsDelegation", p.DisableCredentialsDelegation);

            // Optional hardening properties that vary by Windows build
            try { ocx.AdvancedSettings3.RedirectPOSDevices = p.RedirectPosDevices; } catch { }
            try { adv7.PublicMode = false; } catch { }
        }
        catch (SetupException) { throw; }
        catch (Exception ex)
        {
            throw new SetupException($"B 路线桌面隔离或目标绑定参数写入失败，已拒绝建立未锁定会话：{Redaction.SafeError(ex)}");
        }
    }

    private static void SetMandatoryExt(IMsRdpExtendedSettings ext, string name, object value)
    {
        try
        {
            var v = value;
            ext.set_Property(name, ref v);
        }
        catch (Exception ex)
        {
            throw new SetupException($"无法写入 B 路线强制安全参数 {name}：{Redaction.SafeError(ex)}");
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (control?.Ocx is not null)
            {
                intentionalDisconnect = true;
                dynamic ocx = control.Ocx;
                if ((short)ocx.Connected != 0) ocx.Disconnect();
            }
        }
        catch { }
        try { host.Child = null; } catch { }
        try { control?.Dispose(); } catch { }
        try { host.Dispose(); } catch { }
        control = null;
        IsConnected = false;
        ConnectedVmId = "";
    }
}

internal sealed class HyperVStandaloneRdpWindow : Window
{
    private readonly Grid root = new();
    private readonly Border topBar;
    private readonly TextBlock statusText;
    private readonly Button fullscreenBtn, returnBtn;
    private readonly Border frameBorder;
    private readonly HyperVRdpConsoleHost rdpHost = new();
    private readonly Func<Task> onReturnToEmbedded;
    private readonly Func<int, int, CancellationToken, Task<FullscreenAdaptationResult?>> adaptResolution;
    private readonly FullscreenResolutionRequest displayRequest = new();
    private readonly StickyDesktopNoticeState stickyStatus = new();
    private readonly TaskCompletionSource<AudioReconnectOutcome> initialConnectTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly string vmId;
    private readonly bool audioPlayback;
    private readonly bool audioCapture;
    private bool isFullscreen;
    private WindowStyle savedStyle = WindowStyle.SingleBorderWindow;
    private WindowState savedState = WindowState.Normal;
    private ResizeMode savedResize = ResizeMode.CanResize;
    private bool returning;
    private bool closingWindow;

    public bool IsConnected => rdpHost.IsConnected;
    public bool IsEnhancedAudioActive => rdpHost.IsEnhancedAudioActive;
    public bool IsCaptureActive => rdpHost.IsConnected && rdpHost.ActiveProfile?.AudioCaptureRedirectionMode == true;
    public AudioReconnectOutcome? InitialConnectOutcome { get; private set; }
    public event Action<int, string>? UnexpectedEnhancedAudioDropped;

    public Task<AudioReconnectOutcome> WaitForInitialConnectAsync(CancellationToken token) =>
        initialConnectTcs.Task.WaitAsync(token);

    internal static AudioReconnectOutcome BuildConnectOutcome(
        bool connectReturnedTrue,
        bool isConnected,
        bool fallbackOccurred,
        int enhancedCode,
        string enhancedDesc,
        int lastCode,
        string lastDesc,
        bool activeCaptureMode)
    {
        var connected = connectReturnedTrue && isConnected;
        return new AudioReconnectOutcome(
            Connected: connected,
            FallbackOccurred: fallbackOccurred,
            DisconnectCode: fallbackOccurred ? enhancedCode : lastCode,
            DisconnectDesc: fallbackOccurred ? enhancedDesc : lastDesc,
            CaptureActive: connected && activeCaptureMode);
    }

    public void SetStatusNotice(string message, bool isSticky = false, bool clearSticky = false)
    {
        void Apply() => statusText.Text = stickyStatus.Resolve(message, isSticky: isSticky, clearSticky: clearSticky);
        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(Apply);
    }

    public HyperVStandaloneRdpWindow(string vmName, string vmId, Func<Task> onReturnToEmbedded,
        Func<int, int, CancellationToken, Task<FullscreenAdaptationResult?>> adaptResolution,
        bool audioPlayback = false, bool audioCapture = false)
    {
        this.vmId = vmId;
        this.audioPlayback = audioPlayback;
        this.audioCapture = audioCapture;
        this.onReturnToEmbedded = onReturnToEmbedded;
        this.adaptResolution = adaptResolution;
        Title = $"Claudome 独立桌面 · {vmName}";
        Width = 1360;
        Height = 820;
        MinWidth = 760;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(20, 18, 16));
        FontFamily = new FontFamily("Microsoft YaHei UI");

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        statusText = new TextBlock
        {
            Text = "正在连接独立桌面…",
            FontSize = 12,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        fullscreenBtn = MakeButton("⛶ 全屏", (_, _) => SetFullscreen(!isFullscreen));
        returnBtn = MakeButton("返回内嵌桌面", async (_, _) => await ReturnToEmbeddedAsync());
        var rightBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightBar.Children.Add(fullscreenBtn);
        rightBar.Children.Add(returnBtn);

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(rightBar, Dock.Right);
        dock.Children.Add(rightBar);
        dock.Children.Add(statusText);

        topBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(32, 29, 27)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(64, 58, 54)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 5, 12, 5),
            Child = dock
        };
        topBar.SizeChanged += (_, _) => UpdateFrame();
        root.Children.Add(topBar);

        frameBorder = new Border
        {
            Background = Brushes.Black,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = rdpHost.View
        };
        Grid.SetRow(frameBorder, 1);
        root.Children.Add(frameBorder);
        Content = root;

        rdpHost.SourceSizeChanged += (w, h) =>
        {
            var layout = HyperVRdpDisplayGeometry.ComputeForSource(root.ActualWidth, Math.Max(0, root.ActualHeight - topBar.ActualHeight), w, h);
            SetStatusNotice(layout.StatusText);
            UpdateFrame();
        };
        rdpHost.Connected += _ =>
        {
            var layout = HyperVRdpDisplayGeometry.ComputeForSource(root.ActualWidth, Math.Max(0, root.ActualHeight - topBar.ActualHeight), rdpHost.SourceWidth, rdpHost.SourceHeight);
            SetStatusNotice(layout.StatusText);
            UpdateFrame();
        };
        rdpHost.Disconnected += (expected, code, desc) =>
        {
            if (expected || closingWindow) return;
            if (rdpHost.LastDisconnectedWasEnhanced)
            {
                SetStatusNotice(HyperVRdpConsoleHost.DescribeEnhancedAudioFallback(code, desc), isSticky: true);
                UnexpectedEnhancedAudioDropped?.Invoke(code, desc);
                return;
            }
            SetStatusNotice(string.IsNullOrWhiteSpace(desc) ? $"独立桌面连接已断开（{code}）。" : $"独立桌面连接已断开：{desc}");
        };

        SizeChanged += (_, _) => UpdateFrame();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && isFullscreen)
            {
                SetFullscreen(false);
                e.Handled = true;
            }
        };
        Loaded += async (_, _) =>
        {
            if (closingWindow) return;
            UpdateFrame();
            AudioReconnectOutcome outcome;
            try
            {
                var ok = await rdpHost.ConnectAsync(this.vmId, lifetimeCts.Token, this.audioPlayback, this.audioCapture);
                outcome = BuildConnectOutcome(
                    ok,
                    rdpHost.IsConnected,
                    rdpHost.EnhancedFallbackOccurred,
                    rdpHost.EnhancedDisconnectCode,
                    rdpHost.EnhancedDisconnectDesc,
                    rdpHost.LastDisconnectCode,
                    rdpHost.LastDisconnectDesc,
                    rdpHost.ActiveProfile?.AudioCaptureRedirectionMode == true);
                if (!outcome.Connected)
                    SetStatusNotice("未能连接到独立桌面，可点击「返回内嵌桌面」或回退原生控制台。", isSticky: true);
                else if (outcome.FallbackOccurred)
                    SetStatusNotice(HyperVRdpConsoleHost.DescribeEnhancedAudioFallback(outcome.DisconnectCode, outcome.DisconnectDesc), isSticky: true);
            }
            catch (OperationCanceledException)
            {
                outcome = new AudioReconnectOutcome(false, false, 0, "standalone-connect-cancelled", CaptureActive: false);
                SetStatusNotice("独立桌面连接已取消。", isSticky: true);
            }
            catch (Exception ex)
            {
                var safe = Redaction.SafeError(ex);
                outcome = new AudioReconnectOutcome(false, false, 0, safe, CaptureActive: false);
                SetStatusNotice(safe, isSticky: true);
            }
            InitialConnectOutcome = outcome;
            initialConnectTcs.TrySetResult(outcome);
        };
        Closing += (_, _) =>
        {
            closingWindow = true;
            initialConnectTcs.TrySetResult(new AudioReconnectOutcome(false, false, 0, "standalone-closed-before-connect", CaptureActive: false));
            try { lifetimeCts.Cancel(); } catch { }
            displayRequest.Cancel();
            rdpHost.Dispose();
            lifetimeCts.Dispose();
        };
    }

    private static Button MakeButton(string text, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(6, 0, 0, 0),
            FontSize = 11.5,
            Background = new SolidColorBrush(Color.FromRgb(54, 49, 46)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(92, 84, 78)),
            Cursor = Cursors.Hand
        };
        btn.Click += onClick;
        return btn;
    }

    private void SetFullscreen(bool enabled)
    {
        if (isFullscreen == enabled) return;
        isFullscreen = enabled;
        if (enabled)
        {
            savedStyle = WindowStyle;
            savedState = WindowState;
            savedResize = ResizeMode;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = savedStyle;
            ResizeMode = savedResize;
            WindowState = savedState;
        }
        fullscreenBtn.Content = isFullscreen ? "✕ 退出全屏" : "⛶ 全屏";
        if (!enabled) displayRequest.Cancel();
        UpdateLayout();
        UpdateFrame();
    }

    private void UpdateFrame()
    {
        var availW = root.ActualWidth;
        var availH = Math.Max(0, root.ActualHeight - topBar.ActualHeight);
        if (availW <= 0 || availH <= 0) return;
        var layout = HyperVRdpDisplayGeometry.ComputeForSource(availW, availH, rdpHost.SourceWidth, rdpHost.SourceHeight);
        if (layout.Bounds.Width > 0 && layout.Bounds.Height > 0)
        {
            frameBorder.Width = layout.Bounds.Width;
            frameBorder.Height = layout.Bounds.Height;
        }
        if (isFullscreen && rdpHost.IsConnected)
            _ = displayRequest.TryAdaptAsync(availW, availH, VisualTreeHelper.GetDpi(root), rdpHost, adaptResolution,
                message => SetStatusNotice(message));
    }

    public async Task<bool> ReconnectBasicAsync(CancellationToken token)
    {
        if (closingWindow || !IsVisible) return false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetimeCts.Token);
            return await rdpHost.ConnectAsync(vmId, linked.Token, audioPlayback: false, audioCapture: false);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> DisconnectAndWaitAsync(TimeSpan timeout) =>
        await rdpHost.DisconnectAndWaitAsync(timeout);

    public async Task<bool> CloseCleanlyAsync()
    {
        var disconnected = await rdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(3));
        if (!disconnected)
        {
            SetStatusNotice("未能确认独立桌面断开，已保留当前窗口以避免会话冲突。请稍后重试。", isSticky: true);
            return false;
        }
        closingWindow = true;
        initialConnectTcs.TrySetResult(new AudioReconnectOutcome(false, false, 0, "standalone-closed", CaptureActive: false));
        rdpHost.Dispose();
        if (IsVisible) Close();
        return true;
    }

    internal async Task ReturnToEmbeddedAsync()
    {
        if (returning) return;
        returning = true;
        try
        {
            var disconnected = await rdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(3));
            if (!disconnected)
            {
                SetStatusNotice("未能确认独立桌面断开，已保留当前窗口以避免会话冲突。请稍后重试。", isSticky: true);
                return;
            }
            closingWindow = true;
            initialConnectTcs.TrySetResult(new AudioReconnectOutcome(false, false, 0, "standalone-returned-embedded", CaptureActive: false));
            rdpHost.Dispose();
            Close();
            await onReturnToEmbedded();
        }
        finally { returning = false; }
    }
}
