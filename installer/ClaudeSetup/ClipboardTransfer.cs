using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ClaudeSetup;

internal static class ClipboardTransfer
{
    internal const int TextLimit = 16_384;
    internal const int ReportLimit = 128 * 1024;

    internal static string RequireText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains('\0'))
            throw new SetupException("剪贴板中没有可传送的纯文本。");
        if (text.Length > TextLimit)
            throw new SetupException("剪贴板文本超过 16,384 个字符，请分段复制。");
        return text;
    }

    internal static string ReadResult(string path, string runId, bool toGuest)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > ReportLimit)
            throw new SetupException("未取得有效的剪贴板回读结果。");
        var result = JsonFile.Read<ClipboardResult>(path);
        if (result.RunId != runId)
            throw new SetupException("剪贴板回读与本次操作不匹配。");
        return result.Status switch
        {
            "ok" => toGuest ? "" : RequireText(result.Text),
            "no-text" => throw new SetupException("来宾剪贴板中没有纯文本。"),
            "too-long" => throw new SetupException("来宾剪贴板超过 16,384 个字符，请分段复制。"),
            "no-desktop" => throw new SetupException("请先登录任务内的 Windows 桌面，再使用剪贴板。"),
            "busy" => throw new SetupException("来宾剪贴板暂时被占用，请稍后再试。"),
            _ => throw new SetupException("来宾剪贴板操作未确认完成。")
        };
    }

    internal static async Task<string> Transfer(SessionState state, Secrets credentials, bool toGuest, string? text, CancellationToken token)
    {
        if (!state.Completed.Contains("guest-ready") || !state.Completed.Contains("guest-files"))
            throw new SetupException("请先完成来宾 Windows 初始设置，并等待来宾工具与部署资源就绪。");
        var options = state.Options;
        if (!Guid.TryParseExact(state.VmId, "D", out _))
            throw new SetupException("请先载入本任务的虚拟机。");
        options.Validate(false);
        using var workspaceLock = WorkspaceLock.Acquire(state);
        await using var backend = Backends.Create(options.PlatformId);
        await backend.EnsureMachine(state, token);
        if (!await backend.IsRunning(state, token)) throw new SetupException("请先恢复本任务的虚拟桌面。");

        var runId = Guid.NewGuid().ToString("N");
        var profile = options.GuestSetupDirectory;
        var folder = profile + @"\clipboard-" + runId;
        var powerShell = profile + @"\pwsh\pwsh.exe";
        var remote = folder + @"\ClipboardTransfer.ps1";
        using var helper = new PrivateFile(options.Private, Catalog.EmbeddedText("ClipboardTransfer.ps1"), ".ps1");
        using var request = new PrivateFile(options.Private, JsonSerializer.Serialize(new { text = toGuest ? RequireText(text) : null }), ".json");
        var report = Paths.Under(options.Private, runId + ".clipboard-result.json");
        string[] profileArguments = string.IsNullOrEmpty(options.GuestLocalAppData) ? [] : ["-LocalAppData", options.GuestLocalAppData];
        var copiedHelper = false;
        try
        {
            await backend.EnsureGuestDirectory(state, credentials, folder, token);
            await backend.CopyTo(state, credentials, helper.FileName, remote, token);
            copiedHelper = true;
            await backend.CopyTo(state, credentials, request.FileName, folder + @"\request.json", token);
            await backend.GuestRun(state, credentials, powerShell,
                ["-NoProfile", "-File", remote, "-UserName", options.UserName, "-RunId", runId, "-Direction", toGuest ? "send" : "receive", ..profileArguments], token, 35);
            await backend.CopyFrom(state, credentials, folder + @"\result.json", report, token);
            return ReadResult(report, runId, toGuest);
        }
        finally
        {
            try
            {
                if (copiedHelper)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    await backend.GuestRun(state, credentials, powerShell,
                        ["-NoProfile", "-File", remote, "-UserName", options.UserName, "-RunId", runId, "-Cleanup", ..profileArguments], cleanup.Token, 10);
                }
            }
            // The guest also removes the request as soon as it consumes it; cleanup can fail after shutdown.
            catch (Exception error) when (error is SetupException or OperationCanceledException or IOException) { }
            finally { File.Delete(report); }
        }
    }

    private sealed record ClipboardResult(string RunId, string Status, string? Text);
}

public sealed partial class SetupWindow
{
    private TextBlock? clipboardActivity;
    private Button? nativeClipboardButton;
    private TextBlock? nativeClipboardStatus;
    private DateTime nextNativeClipboardCheck;
    private bool nativeClipboardReady, checkingNativeClipboard, hyperVClipboardSettingsVerified;
    private HyperVClipboardDirectSync? hyperVDirectClipboard;
    private string hyperVDirectClipboardVm = "";
    private Guid hyperVDirectClipboardServiceId;
    private byte[]? hyperVDirectClipboardKey;
    private long hyperVDirectClipboardGeneration;
    private bool hyperVDirectClipboardConnected;
    private CancellationTokenSource? hyperVDirectClipboardLaunch;
    private string? hyperVDirectClipboardFailure;

    private bool IsHyperVRouteBActiveOrPreferred() =>
        state.Options.PlatformId == "hyperv" &&
        (hyperVDesktopMode is HyperVDesktopMode.EmbeddedRdp or HyperVDesktopMode.StandaloneRdp ||
         HyperVRdpDisplayGeometry.ShouldUseRouteB("hyperv", state.Completed.Contains("guest-ready"), explicitHyperVFallbackToA));

    internal void StartHyperVDirectClipboardSync(string vmId)
    {
        if (state.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(vmId) || state.VmId != vmId)
        {
            StopHyperVDirectClipboardSync();
            return;
        }
        if (state.Options.DirectClipboardDisabled)
        {
            StopHyperVDirectClipboardSync();
            UpdateNativeClipboardControl("已按你的选择关闭 B 路线直贴纯文本剪贴板。仍可使用手动传送纯文本。");
            return;
        }
        if (hyperVDirectClipboard is not null && hyperVDirectClipboardVm == vmId)
        {
            if (!hyperVDirectClipboardConnected && hyperVDirectClipboardKey is { } existingKey)
                _ = LaunchGuestDirectClipboardAgentAsync(state, hyperVDirectClipboardServiceId, existingKey, Volatile.Read(ref hyperVDirectClipboardGeneration));
            UpdateNativeClipboardControl();
            return;
        }
        StopHyperVDirectClipboardSync();
        var spec = BusBoundary.TryReadSavedSpec(state);
        if (spec is null)
        {
            UpdateNativeClipboardControl("连接本任务受控网络后将自动启用 B 路线纯文本直贴（Ctrl+C / Ctrl+V）。当前可先使用手动传送纯文本。");
            return;
        }
        try
        {
            var clipServiceId = ClipboardProtocol.DeriveServiceId(Guid.Parse(spec.ServiceId));
            var key = Convert.FromBase64String(spec.Key);
            var gen = Interlocked.Increment(ref hyperVDirectClipboardGeneration);
            var sync = new HyperVClipboardDirectSync(Dispatcher, state.Options.WorkspaceId, vmId, clipServiceId, key, gen);
            sync.ConnectionChanged += connected =>
            {
                if (!ReferenceEquals(hyperVDirectClipboard, sync)) return;
                hyperVDirectClipboardConnected = connected;
                hyperVDirectClipboardFailure = connected ? null : "来宾剪贴板已断开，请点击「剪贴板」重试。";
                UpdateNativeClipboardControl();
            };
            hyperVDirectClipboard = sync;
            sync.Start();
            hyperVDirectClipboardVm = vmId;
            hyperVDirectClipboardServiceId = clipServiceId;
            hyperVDirectClipboardKey = [.. key];
            hyperVDirectClipboardConnected = false;
            UpdateNativeClipboardControl("正在建立 B 路线纯文本直贴通道（仅限纯文本，屏蔽文件/图片/设备）…");
            _ = LaunchGuestDirectClipboardAgentAsync(state, clipServiceId, key, gen);
        }
        catch (Exception ex)
        {
            StopHyperVDirectClipboardSync();
            hyperVDirectClipboardFailure = $"B 路线直贴剪贴板未能启动（{Redaction.SafeError(ex)}）。";
            UpdateNativeClipboardControl();
        }
    }

    private async Task LaunchGuestDirectClipboardAgentAsync(SessionState target, Guid serviceId, byte[] key, long generation)
    {
        if (hyperVDirectClipboardLaunch is not null || hyperVDirectClipboard is not { } sync) return;
        using var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        hyperVDirectClipboardLaunch = attempt;
        hyperVDirectClipboardFailure = null;
        var launchKey = key.ToArray();
        bool IsCurrent() => ReferenceEquals(state, target) && ReferenceEquals(hyperVDirectClipboard, sync);
        UpdateNativeClipboardControl();
        try
        {
            var backend = BoundaryRuntime.BackendFor(target) as HyperV;
            if (backend is null || !backend.HasManagementConnection || !ReferenceEquals(state, target))
            {
                hyperVDirectClipboardFailure = "请先点击「一键连接网络」，再重试纯文本剪贴板。";
                return;
            }
            var credentials = new Secrets { VmPassword = CurrentGuestPassword(), VmMicrosoftAddress = guestMicrosoftAddress };
            bool HasLogin() => target.Options.HasUsableGuestPassword(credentials.VmPassword) &&
                (!target.Options.UsesMicrosoftGuestAccount || SetupOptions.IsMicrosoftGuestAddress(credentials.VmMicrosoftAddress));
            if (!HasLogin() && target.Options.Remember && SecretStore.Load(target) is { } saved)
            {
                credentials.VmPassword = saved.VmPassword;
                credentials.VmMicrosoftAddress = saved.VmMicrosoftAddress;
            }
            if (!HasLogin())
            {
                hyperVDirectClipboardFailure = "缺少虚拟机登录密码，请先同步虚拟机账号密码。";
                return;
            }
            await HyperVClipboardDirectSync.LaunchGuestAgentAsync(backend, target, credentials, serviceId, launchKey, generation, attempt.Token);
            while (!hyperVDirectClipboardConnected && hyperVDirectClipboardFailure is null)
                await Task.Delay(150, attempt.Token);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent() && !hyperVDirectClipboardConnected)
                hyperVDirectClipboardFailure = "剪贴板连接超时。请确认虚拟机已登录，再点击「剪贴板」重试。";
        }
        catch (Exception ex)
        {
            if (IsCurrent() && !hyperVDirectClipboardConnected)
                hyperVDirectClipboardFailure = $"来宾剪贴板启动未完成（{Redaction.SafeError(ex)}）。";
        }
        finally
        {
            Array.Clear(launchKey);
            if (ReferenceEquals(hyperVDirectClipboardLaunch, attempt)) hyperVDirectClipboardLaunch = null;
            if (IsCurrent()) UpdateNativeClipboardControl();
        }
    }

    internal void StopHyperVDirectClipboardSync()
    {
        var pending = hyperVDirectClipboardLaunch;
        hyperVDirectClipboardLaunch = null;
        hyperVDirectClipboardFailure = null;
        hyperVDirectClipboardVm = "";
        hyperVDirectClipboardConnected = false;
        if (hyperVDirectClipboardKey is { } oldKey)
        {
            Array.Clear(oldKey, 0, oldKey.Length);
            hyperVDirectClipboardKey = null;
        }
        var current = hyperVDirectClipboard;
        hyperVDirectClipboard = null;
        pending?.Cancel();
        if (current is not null)
            _ = current.DisposeAsync().AsTask();
    }

    private FrameworkElement CreateClipboardControls()
    {
        clipboardActivity = Text("复制文字后选择方向，再在目标电脑粘贴。", 11);
        nativeClipboardButton = Action("启用双向剪贴板", async (_, _) => await ToggleNativeClipboard());
        nativeClipboardStatus = Text("", 11);
        var manual = new Expander
        {
            Header = "手动传送纯文本（排障回退）", IsExpanded = false, Foreground = Ink, Background = Surface,
            Content = new StackPanel
            {
                Children =
                {
                    Action("主机 → 虚拟机", async (_, _) => await TransferClipboard(true)),
                    Action("虚拟机 → 主机", async (_, _) => await TransferClipboard(false)),
                    clipboardActivity
                }
            }
        };
        UpdateNativeClipboardControl();
        return new StackPanel { Children = { nativeClipboardButton, nativeClipboardStatus, manual } };
    }

    private bool WantsNativeClipboard(SessionState target) => target.Options.PlatformId switch
    {
        "virtualbox" => VirtualBoxClipboard.WantsSharedClipboard(target),
        "hyperv" => target.Options.SharedClipboardEnabled && !target.Options.HyperVBasicConsoleConfirmed,
        _ => false
    };

    private void UpdateNativeClipboardControl(string? status = null)
    {
        if (nativeClipboardButton is null || nativeClipboardStatus is null) return;
        var platformId = state.Options.PlatformId;
        var visible = platformId is "virtualbox" or "hyperv";
        nativeClipboardButton.Visibility = nativeClipboardStatus.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        if (IsHyperVRouteBActiveOrPreferred())
        {
            var directOn = !state.Options.DirectClipboardDisabled;
            nativeClipboardButton.Visibility = Visibility.Visible;
            nativeClipboardButton.Content = directOn ? "关闭直贴纯文本剪贴板" : "开启直贴纯文本剪贴板";
            nativeClipboardStatus.Text = status ?? (directOn
                ? (hyperVDirectClipboardConnected
                    ? "纯文本剪贴板已就绪（可直接 Ctrl+C / Ctrl+V；严格屏蔽文件、图片、磁盘与宿主增强会话）。"
                    : hyperVDirectClipboardFailure ?? (hyperVDirectClipboardLaunch is not null
                        ? "纯文本剪贴板正在连接。"
                        : "纯文本剪贴板尚未连接。可在桌面工具栏连接，仅同步纯文本，不改宿主全局增强会话。"))
                : "已关闭 B 路线直贴纯文本剪贴板（所有设备与文件保持隔离）。需要时可随时重新开启或使用手动传送纯文本。");
            UpdateDesktopClipboardBadge();
            return;
        }
        var allowed = WantsNativeClipboard(state);
        nativeClipboardButton.Content = allowed ? "关闭双向剪贴板" : "启用双向剪贴板";
        nativeClipboardStatus.Text = status ?? (platformId == "hyperv"
            ? (allowed
                ? (hyperVClipboardSettingsVerified
                    ? "宿主与来宾剪贴板设置已核验。请在 VMConnect 工具栏确认增强会话已连接，再用普通文字双向试贴。"
                    : "已设为允许双向剪贴板，等待来宾策略和增强会话设置核验。可使用手动传送纯文本。")
                : "本任务的双向剪贴板设置已关闭。如原会话仍在使用，请重连到基本会话。")
            : (allowed ? "来宾工具就绪后自动开启双向剪贴板。" : "双向剪贴板已关闭。"));
        UpdateDesktopClipboardBadge();
    }

    internal static bool AreHyperVClipboardSettingsVerified(bool guestReady, bool hostEnhanced, bool hvSocket, bool guestPolicyVerified) =>
        guestReady && hostEnhanced && hvSocket && guestPolicyVerified;

    // This reads settings, not the negotiated VMConnect session. Use only a worker
    // already opened for this task, so background refresh cannot request elevation.
    private async Task RefreshHyperVClipboardSettings(HyperV? connected = null)
    {
        if (busy || checkingNativeClipboard || hyperVClipboardSettingsVerified || closingDesktop ||
            state.Options.PlatformId != "hyperv" || !WantsNativeClipboard(state) ||
            !state.Completed.Contains("guest-ready") || string.IsNullOrEmpty(state.VmId) ||
            consoleHost is not { IsAttached: true } host || DateTime.UtcNow < nextNativeClipboardCheck) return;

        var target = state;
        var window = host.GuestWindow;
        var backend = connected ?? BoundaryRuntime.BackendFor(target) as HyperV;
        if (backend is null || !backend.HasManagementConnection) return;
        checkingNativeClipboard = true;
        nextNativeClipboardCheck = DateTime.UtcNow.AddSeconds(15);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(desktopConnectionCancellation?.Token ?? CancellationToken.None);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var status = await backend.ReadClipboardHostStatus(target, timeout.Token);
            var guestVerified = status.HostEnhanced && status.HvSocket &&
                await CheckHyperVGuestClipboardPolicy(backend, target, "ReadEnabled", timeout.Token);
            if (timeout.IsCancellationRequested || !ReferenceEquals(state, target) ||
                consoleHost != host || !host.IsAttached || host.GuestWindow != window || !WantsNativeClipboard(target)) return;
            hyperVClipboardSettingsVerified = AreHyperVClipboardSettingsVerified(
                target.Completed.Contains("guest-ready"), status.HostEnhanced, status.HvSocket, guestVerified);
            UpdateNativeClipboardControl();
        }
        catch (Exception error) when (error is SetupException or IOException or OperationCanceledException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            // A lost management connection leaves the UI pending until an explicit reconnect.
        }
        finally { checkingNativeClipboard = false; }
    }

    private async Task RefreshDefaultNativeClipboard()
    {
        if (nativeClipboardReady || checkingNativeClipboard || closingDesktop || DateTime.UtcNow < nextNativeClipboardCheck) return;
        if (state.Options.PlatformId != "virtualbox") return;
        if (consoleHost is not { IsAttached: true, IsVisible: true } host || !VirtualBoxClipboard.WantsSharedClipboard(state)) return;

        var original = state;
        var guestWindow = host.GuestWindow;
        bool SameDesktop() => state.VmId == original.VmId && consoleHost == host && host.IsAttached && host.GuestWindow == guestWindow;
        checkingNativeClipboard = true;
        nextNativeClipboardCheck = DateTime.UtcNow.AddSeconds(8);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(desktopConnectionCancellation?.Token ?? CancellationToken.None);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await using var box = new VirtualBox(new CommandRunner());
            var enabled = await VirtualBoxClipboard.RestoreDefault(box, original, timeout.Token);
            if (!SameDesktop()) return;
            nativeClipboardReady = enabled;
            if (enabled) UpdateNativeClipboardControl("双向剪贴板已开启，可直接复制粘贴。");
        }
        catch (Exception error) when (error is SetupException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (SameDesktop()) UpdateNativeClipboardControl("双向剪贴板暂未确认，助手会自动重试。");
        }
        finally { checkingNativeClipboard = false; }
    }

    private async Task ToggleNativeClipboard()
    {
        if (nativeClipboardButton is null) return;
        var original = state;
        if (IsHyperVRouteBActiveOrPreferred())
        {
            if (busy || connectingConsole || checkingNativeClipboard)
            {
                UpdateNativeClipboardControl("请等待当前操作完成，再调整直贴剪贴板。");
                return;
            }
            var enableDirect = original.Options.DirectClipboardDisabled;
            original.Options.DirectClipboardDisabled = !enableDirect;
            try
            {
                if (!string.IsNullOrEmpty(original.VmId) && File.Exists(original.Options.StatePath))
                {
                    using var taskLock = WorkspaceLock.Acquire(original);
                    original.Save();
                }
            }
            catch { }
            if (enableDirect)
            {
                StartHyperVDirectClipboardSync(original.VmId);
            }
            else
            {
                StopHyperVDirectClipboardSync();
                if (BoundaryRuntime.BackendFor(original) is HyperV activeHv && activeHv.HasManagementConnection)
                {
                    var creds = new Secrets { VmPassword = CurrentGuestPassword(), VmMicrosoftAddress = guestMicrosoftAddress };
                    if (!original.Options.HasUsableGuestPassword(creds.VmPassword) && original.Options.Remember && SecretStore.Load(original) is { } saved)
                        creds.VmPassword = saved.VmPassword;
                    if (original.Options.HasUsableGuestPassword(creds.VmPassword))
                    {
                        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                        _ = HyperVClipboardDirectSync.StopGuestAgentAsync(activeHv, original, creds, stopCts.Token);
                    }
                }
                UpdateNativeClipboardControl("已关闭 B 路线直贴纯文本剪贴板，停止同步。仍可使用手动传送纯文本。");
            }
            return;
        }
        if (original.Options.PlatformId != "hyperv" && consoleHost?.IsAttached != true)
        {
            UpdateNativeClipboardControl("请先连接本任务的虚拟机桌面。");
            return;
        }
        if (original.Options.PlatformId == "hyperv" && string.IsNullOrEmpty(original.VmId))
        {
            UpdateNativeClipboardControl("请先创建或载入本任务的 Hyper-V 虚拟机。");
            return;
        }
        if (busy || connectingConsole || checkingNativeClipboard)
        {
            UpdateNativeClipboardControl("请等待当前操作完成，再调整双向剪贴板。");
            return;
        }
        var enabled = !WantsNativeClipboard(original);
        if (original.Options.PlatformId == "hyperv")
        {
            var prompt = enabled
                ? "启用后，将开启 Hyper-V 增强会话以支持直接复制粘贴（来宾内仍禁止磁盘、USB 与设备重定向）。注意主机会话模式会影响同机其他 Hyper-V 虚拟机，重连控制台即可生效。"
                : "关闭后，将切回 Hyper-V 基本会话并立即禁用来宾剪贴板同步（重启或重连控制台后恢复纯基本会话）。注意主机会话模式会影响同机其他 Hyper-V 虚拟机。";
            if (MessageBox.Show(this, prompt, enabled ? "启用 Hyper-V 双向剪贴板" : "关闭 Hyper-V 双向剪贴板",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        }
        else if (enabled && MessageBox.Show(this,
            "启用后，这台虚拟机与主机可互读可共享的剪贴板内容。剪贴板文件传输保持关闭。你可以随时关闭。",
            "启用双向剪贴板", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        nativeClipboardButton.IsEnabled = false;
        checkingNativeClipboard = true;
        try
        {
            if (original.Options.PlatformId == "hyperv")
            {
                if (!ReferenceEquals(state, original)) return;
                using var taskLock = WorkspaceLock.Acquire(original);
                await using var hv = new HyperV();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));

                // Verify the guest policy before enabling the host-wide Enhanced Session option.
                // Disabling the host option is still useful if the guest cannot be queried.
                var guestVerified = await CheckHyperVGuestClipboardPolicy(hv, original,
                    enabled ? "Enable" : "Disable", timeout.Token);
                if (enabled && !guestVerified)
                    throw new SetupException("未确认来宾剪贴板及设备隔离策略，尚未启用主机增强会话。请完成来宾配置后重试。");
                var hostReadback = await hv.SetEnhancedSessionClipboard(original, enabled, timeout.Token);
                if (!hostReadback.Valid || hostReadback.HostEnhanced != enabled || (enabled && !hostReadback.HvSocket))
                    throw new SetupException("未能回读预期的 Hyper-V 会话设置，请检查 VMConnect 后重试。");
                original.Options.SharedClipboardEnabled = enabled;
                original.Options.HyperVBasicConsoleConfirmed = !enabled;
                original.Save();
                if (!ReferenceEquals(state, original)) return;
                hyperVClipboardSettingsVerified = enabled && guestVerified;
                UpdateNativeClipboardControl(enabled ? null
                    : guestVerified
                        ? "已回读来宾禁用策略并停止来宾剪贴板进程。请重连到基本会话。"
                        : "宿主已关闭增强会话。未能确认原来宾会话已停止同步，请关闭原控制台并重连基本会话。");
            }
            else
            {
                await using var box = new VirtualBox(new CommandRunner());
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                await VirtualBoxClipboard.Change(box, original, enabled, timeout.Token);
                if (state.VmId == original.VmId)
                {
                    nativeClipboardReady = enabled;
                    UpdateNativeClipboardControl(enabled ? "双向剪贴板已开启，可直接复制粘贴。" : "双向剪贴板已关闭。");
                }
            }
        }
        catch (Exception error)
        {
            hyperVClipboardSettingsVerified = false;
            UpdateNativeClipboardControl(error is OperationCanceledException ? "剪贴板设置未完成，未确认当前状态，请重连后核对。" : Redaction.SafeError(error));
        }
        finally
        {
            checkingNativeClipboard = false;
            if (nativeClipboardButton is not null) nativeClipboardButton.IsEnabled = true;
        }
    }

    private async Task<bool> CheckHyperVGuestClipboardPolicy(HyperV hv, SessionState target, string mode, CancellationToken token)
    {
        if (!target.Completed.Contains("guest-ready") || !ReferenceEquals(state, target)) return false;
        try
        {
            var credentials = new Secrets { VmPassword = CurrentGuestPassword(), VmMicrosoftAddress = guestMicrosoftAddress };
            bool HasLogin() => target.Options.HasUsableGuestPassword(credentials.VmPassword) &&
                (!target.Options.UsesMicrosoftGuestAccount || SetupOptions.IsMicrosoftGuestAddress(credentials.VmMicrosoftAddress));
            if (!HasLogin() && target.Options.Remember && SecretStore.Load(target) is { } saved)
            {
                credentials.VmPassword = saved.VmPassword;
                credentials.VmMicrosoftAddress = saved.VmMicrosoftAddress;
            }
            if (!HasLogin() || !await hv.IsRunning(target, token)) return false;
            var script = Catalog.EmbeddedText("HyperVClipboardPolicy.ps1");
            var flags = "-Mode " + mode
                + (target.Options.AudioPlaybackEnabled ? " -AllowAudioPlayback" : "")
                + (target.Options.MicrophoneEnabled ? " -AllowAudioCapture" : "");
            var command = "& {\n" + script + "\n} " + flags;
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
            var output = await hv.GuestRun(target, credentials, "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded], token, 30);
            return output.Trim().Equals("CLIP_POLICY_OK", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is SetupException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task TransferClipboard(bool toGuest)
    {
        void Status(string message) { if (clipboardActivity is not null) clipboardActivity.Text = message; }
        if (busy) { Status("请等待当前任务结束，或保存并暂停后再用剪贴板。"); return; }
        if (consoleHost?.IsAttached != true && hyperVRdpHost?.IsConnected != true && standaloneRdpWindow is null)
        { Status("请先连接原虚拟机桌面。"); return; }
        if (!state.Completed.Contains("guest-files")) { Status("来宾尚在安装，请完成 Windows 初始设置并等待来宾工具与部署资源就绪。"); return; }
        try
        {
            var credentials = new Secrets
            {
                VmPassword = CurrentGuestPassword(),
                VmMicrosoftAddress = guestMicrosoftAddress
            };
            bool HasLogin() => state.Options.HasUsableGuestPassword(credentials.VmPassword) &&
                (!state.Options.UsesMicrosoftGuestAccount || SetupOptions.IsMicrosoftGuestAddress(credentials.VmMicrosoftAddress));
            if (!HasLogin() && state.Options.Remember && SecretStore.Load(state) is { } saved)
            {
                credentials.VmPassword = saved.VmPassword;
                credentials.VmMicrosoftAddress = saved.VmMicrosoftAddress;
            }
            if (!HasLogin()) { Status("请先在虚拟机桌面同步本任务的 Windows 账号，再使用剪贴板。"); return; }
            var text = toGuest ? ClipboardTransfer.RequireText(Clipboard.GetText(TextDataFormat.UnicodeText)) : null;
            busy = true;
            cancellation = new(TimeSpan.FromSeconds(95));
            AllowEditing(false);
            Status("正在传送纯文本…");
            var received = await ClipboardTransfer.Transfer(state, credentials, toGuest, text, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!toGuest) Clipboard.SetText(received, TextDataFormat.UnicodeText);
            Status(toGuest ? "文字已放入虚拟机剪贴板。点击虚拟机内输入框后按 Ctrl+V。" : "文字已放入主机剪贴板，可以在主机按 Ctrl+V。");
            if (toGuest && !closeAfterPause) consoleHost?.FocusGuest();
        }
        catch (ExternalException) { Status("主机剪贴板暂时无法读取或写入，请稍后再试。"); }
        catch (OperationCanceledException) { Status("剪贴板操作已中止或超时，可以确认来宾桌面后重试。"); }
        catch (SetupException error) { Status(Redaction.SafeError(error)); }
        catch (Exception) { Status("剪贴板传送未确认完成。请确认来宾已登录、来宾工具在运行，并检查任务目录权限。"); }
        finally
        {
            busy = false; cancellation?.Dispose(); cancellation = null;
            AllowEditing(true); CompleteCloseAfterPause();
        }
    }
}
