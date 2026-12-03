namespace ClaudeSetup;

internal enum AutoLogonSyncOutcome
{
    AllowImmediateEnable,
    AllowPendingEnable,
    AllowVerifiedDisable,
    BlockOfflineRevoke
}

internal readonly record struct AutoLogonSyncDecision(
    AutoLogonSyncOutcome Outcome,
    bool FinalAutoLogonGuest,
    bool FinalPendingSync,
    string Message);

internal static class AutoLogonSyncGate
{
    internal static AutoLogonSyncDecision Decide(bool wasEnabled, bool wasPendingSync, bool wantEnabled, bool onlineVerified)
    {
        if (!wantEnabled)
        {
            if (!wasEnabled && !wasPendingSync)
                return new(AutoLogonSyncOutcome.AllowVerifiedDisable, false, false, "");
            if (onlineVerified)
                return new(
                    AutoLogonSyncOutcome.AllowVerifiedDisable,
                    false,
                    false,
                    "已在线清除并回读确认来宾开机自动登录（LSA 机密已删除），下次冷启将停在锁屏登录界面。");
            return new(
                AutoLogonSyncOutcome.BlockOfflineRevoke,
                wasEnabled,
                wasPendingSync,
                "无法在关机或来宾离线状态下撤销开机自动登录：若此时仅改本地偏好，下次开机 Windows 仍会沿用来宾旧 LSA 机密自动登录一次。请先启动虚拟机待来宾就绪，再打开「同步虚拟机账号密码」取消勾选并保存以完成在线清除与回读确认。");
        }

        if (onlineVerified)
            return new(
                AutoLogonSyncOutcome.AllowImmediateEnable,
                true,
                false,
                "已在线写入并回读确认来宾开机自动登录（交由 Windows LSA 机密保存，下次开机生效）。");

        return new(
            AutoLogonSyncOutcome.AllowPendingEnable,
            true,
            true,
            "已保存开机自动登录偏好（待同步），下次开机连接来宾后将自动写入 LSA 机密并回读确认。");
    }
}

internal enum HyperVAudioSessionSurface
{
    NoRdpSession,
    NativeVmConnect,
    EmbeddedRdp,
    StandaloneRdp
}

internal readonly record struct AudioReconnectOutcome(
    bool Connected,
    bool FallbackOccurred,
    int DisconnectCode,
    string DisconnectDesc,
    bool CaptureActive = false);

internal readonly record struct AudioToggleOutcome(
    bool Succeeded,
    bool FinalAudio,
    bool FinalMic,
    bool PolicyPendingSync,
    bool OldSessionDisconnected,
    bool FallbackToBasic,
    bool IsStickyNotice,
    string StatusMessage);

internal sealed class StandaloneConnectAttempt : IDisposable
{
    private readonly CancellationTokenSource linkedCts;
    private readonly TaskCompletionSource<AudioReconnectOutcome> outcomeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object sync = new();
    private Task? workTask;
    private volatile bool cancelled;
    private string cancelReason = "";
    private bool disposed;

    public StandaloneConnectAttempt(CancellationToken lifetimeToken)
    {
        linkedCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
    }

    public bool IsCancelled => cancelled;
    public AudioReconnectOutcome? CompletedOutcome { get; private set; }
    public Task<AudioReconnectOutcome> WaitAsync(CancellationToken token) => outcomeTcs.Task.WaitAsync(token);

    public Task RunAsync(
        Func<CancellationToken, Task<AudioReconnectOutcome>> connectAsync,
        Func<Task<bool>> disconnectAndWaitAsync)
    {
        var task = RunCoreAsync(connectAsync, disconnectAndWaitAsync);
        lock (sync) workTask = task;
        return task;
    }

    private async Task RunCoreAsync(
        Func<CancellationToken, Task<AudioReconnectOutcome>> connectAsync,
        Func<Task<bool>> disconnectAndWaitAsync)
    {
        if (cancelled)
        {
            CompleteOutcome(new AudioReconnectOutcome(false, false, 0, cancelReason, CaptureActive: false));
            return;
        }

        AudioReconnectOutcome raw;
        try
        {
            raw = await connectAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            var reason = string.IsNullOrWhiteSpace(cancelReason) ? "standalone-connect-cancelled" : cancelReason;
            try { await disconnectAndWaitAsync(); } catch { }
            CompleteOutcome(new AudioReconnectOutcome(false, false, 0, reason, CaptureActive: false));
            return;
        }
        catch (Exception ex)
        {
            try { await disconnectAndWaitAsync(); } catch { }
            CompleteOutcome(new AudioReconnectOutcome(false, false, 0, Redaction.SafeError(ex), CaptureActive: false));
            return;
        }

        // Guard against late success arriving right after timeout/close/replacement cancellation.
        if (cancelled || linkedCts.IsCancellationRequested)
        {
            try { await disconnectAndWaitAsync(); } catch { }
            var reason = string.IsNullOrWhiteSpace(cancelReason) ? "standalone-connect-cancelled" : cancelReason;
            CompleteOutcome(new AudioReconnectOutcome(false, false, 0, reason, CaptureActive: false));
            return;
        }

        CompleteOutcome(raw);
    }

    public void Cancel(string reason)
    {
        lock (sync)
        {
            if (string.IsNullOrWhiteSpace(cancelReason))
                cancelReason = string.IsNullOrWhiteSpace(reason) ? "standalone-connect-cancelled" : reason;
            cancelled = true;
            if (!disposed)
            {
                try { linkedCts.Cancel(); } catch { }
            }
        }
        CompleteOutcome(new AudioReconnectOutcome(false, false, 0, cancelReason, CaptureActive: false));
    }

    public async Task<bool> CancelAndReleaseAsync(string reason, Func<Task<bool>> disconnectAndWaitAsync, TimeSpan waitTimeout)
    {
        Cancel(reason);
        Task? pending;
        lock (sync) pending = workTask;
        if (pending is not null)
        {
            try { await pending.WaitAsync(waitTimeout); }
            catch { }
        }
        try
        {
            return await disconnectAndWaitAsync();
        }
        catch
        {
            return false;
        }
    }

    private void CompleteOutcome(AudioReconnectOutcome outcome)
    {
        if (outcomeTcs.TrySetResult(outcome))
            CompletedOutcome = outcome;
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            try { linkedCts.Cancel(); } catch { }
            linkedCts.Dispose();
        }
    }
}

internal static class HyperVAudioToggleCoordinator
{
    internal static bool HasLiveRdpSurface(HyperVAudioSessionSurface surface) =>
        surface is HyperVAudioSessionSurface.EmbeddedRdp or HyperVAudioSessionSurface.StandaloneRdp;

    internal static bool CanToggleOnSurface(HyperVAudioSessionSurface surface, bool currentlyEnabled) =>
        currentlyEnabled || HasLiveRdpSurface(surface);

    internal static string FormatAudioButtonLabel(HyperVAudioSessionSurface surface, bool audioAuthorized) =>
        !audioAuthorized
            ? "🔇 声音关"
            : HasLiveRdpSurface(surface) ? "🔊 声音开" : "🔇 声音已授权 · 未连接";

    internal static string FormatMicrophoneButtonLabel(HyperVAudioSessionSurface surface, bool micAuthorized) =>
        !micAuthorized
            ? "🎙 麦关"
            : HasLiveRdpSurface(surface) ? "🎙 麦开" : "🎙 麦克风已授权 · 未连接";

    internal static string DescribeEnhancedDropRecovery(
        int disconnectCode,
        string disconnectDesc,
        bool basicReconnected,
        bool revertVerified,
        string revertError)
    {
        if (basicReconnected)
        {
            var okMsg = HyperVRdpConsoleHost.DescribeEnhancedAudioFallback(disconnectCode, disconnectDesc);
            if (!revertVerified)
                okMsg += $"（注意：来宾音频/麦克风策略回滚未确认：{revertError}，已标记待同步）";
            return okMsg;
        }

        var codePart = disconnectCode != 0 ? $"（code={disconnectCode}）" : "";
        var failMsg = $"增强音频会话已断开{codePart}，已停止音频/麦克风重定向，但回退基础会话重连失败（当前未连接桌面）。请点击「重新连接桌面」重试。";
        if (!revertVerified)
            failMsg += $"（注意：来宾音频/麦克风策略回滚未确认：{revertError}，已标记待同步）";
        return failMsg;
    }

    internal static async Task<AudioToggleOutcome> ExecuteAsync(
        bool prevAudio,
        bool prevMic,
        bool wantAudio,
        bool wantMic,
        bool hadActiveEnhancedSession,
        bool togglePlayback,
        Func<Task<bool>> disconnectOldSession,
        Func<bool, bool, Task<HyperV.HyperVAudioHostStatus>> applyPolicy,
        Func<bool, bool, Task<AudioReconnectOutcome>> reconnectDesktop,
        HyperVAudioSessionSurface surface = HyperVAudioSessionSurface.EmbeddedRdp)
    {
        var revoking = (prevMic && !wantMic) || (prevAudio && !wantAudio);
        var oldDisconnected = false;

        if (!revoking && !HasLiveRdpSurface(surface))
        {
            var blockMsg = surface == HyperVAudioSessionSurface.NativeVmConnect
                ? "当前正在使用原生控制台（VMConnect），不支持直接建立内嵌/独立增强音频会话。请先点击「重新连接桌面」切回内嵌或独立桌面后再开启声音/麦克风。"
                : "当前没有已连接的虚拟机 RDP 桌面会话，无法建立或确认增强音频会话。请先连接内嵌或独立桌面后再开启声音/麦克风。";
            return new(
                Succeeded: false,
                FinalAudio: prevAudio,
                FinalMic: prevMic,
                PolicyPendingSync: false,
                OldSessionDisconnected: false,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: blockMsg);
        }

        if (revoking)
        {
            // Safety-first revocation ordering: always terminate any active enhanced/capture RDP session
            // BEFORE mutating guest policy so host mic capture stops even if guest policy write fails.
            if (hadActiveEnhancedSession)
            {
                try { oldDisconnected = await disconnectOldSession(); }
                catch { oldDisconnected = false; }
                if (!oldDisconnected)
                {
                    return new(
                        Succeeded: false,
                        FinalAudio: prevAudio,
                        FinalMic: prevMic,
                        PolicyPendingSync: true,
                        OldSessionDisconnected: false,
                        FallbackToBasic: false,
                        IsStickyNotice: true,
                        StatusMessage: "未能确认旧音频/麦克风会话已断开，已保留待处理状态；请先关闭桌面窗口或重试撤销。");
                }
            }

            var policyVerified = false;
            var policyError = "";
            try
            {
                var status = await applyPolicy(wantAudio, wantMic);
                policyVerified = status.IsOnlineVerified(wantAudio, wantMic);
                if (!policyVerified)
                    policyError = string.IsNullOrWhiteSpace(status.GuestError) ? "GUEST_READBACK_UNVERIFIED" : status.GuestError;
            }
            catch (Exception ex)
            {
                policyVerified = false;
                policyError = Redaction.SafeError(ex);
            }

            // Revoking saved audio/mic authorization when no managed RDP session is active (e.g. disconnected
            // or native VMConnect) still cleans up guest/host policy without pretending an RDP session connected.
            if (!HasLiveRdpSurface(surface))
            {
                if (!policyVerified)
                {
                    return new(
                        Succeeded: false,
                        FinalAudio: wantAudio,
                        FinalMic: wantMic,
                        PolicyPendingSync: true,
                        OldSessionDisconnected: oldDisconnected,
                        FallbackToBasic: false,
                        IsStickyNotice: true,
                        StatusMessage: $"已撤回本地音麦偏好，但来宾策略回读未确认（{policyError}，撤销待同步）；请保持来宾在线后重试以完成策略清除。");
                }
                var noRdpMsg = surface == HyperVAudioSessionSurface.NativeVmConnect
                    ? "已清理并回读确认来宾音频/麦克风授权（当前为原生控制台，未切换桌面会话）。"
                    : "已清理并回读确认已保存的音频/麦克风授权（当前无已连接 RDP 桌面会话）。";
                return new(
                    Succeeded: true,
                    FinalAudio: wantAudio,
                    FinalMic: wantMic,
                    PolicyPendingSync: false,
                    OldSessionDisconnected: oldDisconnected,
                    FallbackToBasic: false,
                    IsStickyNotice: false,
                    StatusMessage: noRdpMsg);
            }

            AudioReconnectOutcome reconnect;
            try
            {
                reconnect = await reconnectDesktop(wantAudio, wantMic);
            }
            catch (Exception ex)
            {
                try { await disconnectOldSession(); } catch { }
                var suffix = policyVerified ? "" : "；且来宾策略回读未确认（撤销待同步）";
                return new(
                    Succeeded: false,
                    FinalAudio: wantAudio,
                    FinalMic: wantMic,
                    PolicyPendingSync: !policyVerified,
                    OldSessionDisconnected: true,
                    FallbackToBasic: false,
                    IsStickyNotice: true,
                    StatusMessage: $"已断开旧音频/麦克风采集会话，但重连桌面失败（{Redaction.SafeError(ex)}）{suffix}。请点击「重新连接桌面」重试。");
            }

            if (reconnect.FallbackOccurred)
            {
                if (!reconnect.Connected)
                {
                    try { await disconnectOldSession(); } catch { }
                }
                var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy);
                var msg = DescribeEnhancedDropRecovery(
                    reconnect.DisconnectCode,
                    reconnect.DisconnectDesc,
                    basicReconnected: reconnect.Connected,
                    revertVerified,
                    revertDetail);
                return new(
                    Succeeded: false,
                    FinalAudio: false,
                    FinalMic: false,
                    PolicyPendingSync: !revertVerified,
                    OldSessionDisconnected: true,
                    FallbackToBasic: reconnect.Connected,
                    IsStickyNotice: true,
                    StatusMessage: msg);
            }

            if (!reconnect.Connected || (!wantMic && reconnect.CaptureActive))
            {
                try { await disconnectOldSession(); } catch { }
                return new(
                    Succeeded: false,
                    FinalAudio: wantAudio,
                    FinalMic: wantMic,
                    PolicyPendingSync: !policyVerified,
                    OldSessionDisconnected: true,
                    FallbackToBasic: false,
                    IsStickyNotice: true,
                    StatusMessage: "已断开旧采集会话，但未能确认新桌面会话不含麦克风采集，已保持断开状态；请点击「重新连接桌面」重试。");
            }

            if (!policyVerified)
            {
                return new(
                    Succeeded: false,
                    FinalAudio: wantAudio,
                    FinalMic: wantMic,
                    PolicyPendingSync: true,
                    OldSessionDisconnected: true,
                    FallbackToBasic: false,
                    IsStickyNotice: true,
                    StatusMessage: $"已断开旧采集会话并切回无采集桌面，但来宾策略回读未确认（{policyError}，撤销待同步）；请保持来宾在线后重试以完成策略清除。");
            }

            var okMsg = !wantAudio && !wantMic
                ? "已关闭声音外放与麦克风，回退基础会话并回读确认来宾音频重定向已撤回。"
                : togglePlayback
                    ? "已关闭虚拟机声音外放并回读确认来宾策略生效。"
                    : "已断开旧采集会话、关闭虚拟机麦克风并回读确认来宾策略已撤回。";
            return new(
                Succeeded: true,
                FinalAudio: wantAudio,
                FinalMic: wantMic,
                PolicyPendingSync: false,
                OldSessionDisconnected: true,
                FallbackToBasic: !wantAudio && !wantMic,
                IsStickyNotice: false,
                StatusMessage: okMsg);
        }

        // Enabling audio playback and/or microphone
        HyperV.HyperVAudioHostStatus enableStatus;
        try
        {
            enableStatus = await applyPolicy(wantAudio, wantMic);
        }
        catch (Exception ex)
        {
            // Worker writes host NeedsEnhanced / global policy before mutating guest keys, so any
            // enable-path exception may leave host or partial guest state dirty; roll back and read back.
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, prevAudio, prevMic);
            var msg = revertVerified
                ? $"未能应用宿主机与来宾音频/麦克风策略（{Redaction.SafeError(ex)}），已回滚并回读确认恢复原宿主机与来宾设置。"
                : $"未能应用宿主机与来宾音频/麦克风策略（{Redaction.SafeError(ex)}），且恢复原宿主机/来宾策略未确认（{revertDetail}，已标记待同步）；请保持来宾在线后重试以完成策略对账。";
            return new(
                Succeeded: false,
                FinalAudio: prevAudio,
                FinalMic: prevMic,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: false,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: msg);
        }

        if (!enableStatus.IsOnlineVerified(wantAudio, wantMic))
        {
            var errDetail = string.IsNullOrWhiteSpace(enableStatus.GuestError) ? "来宾策略回读未通过" : enableStatus.GuestError;
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, prevAudio, prevMic);
            var msg = revertVerified
                ? $"未能在线确认来宾音频/麦克风策略生效（{errDetail}），已回滚并回读确认恢复原宿主机与来宾设置。"
                : $"未能在线确认来宾音频/麦克风策略生效（{errDetail}），且恢复原宿主机/来宾策略未确认（{revertDetail}，已标记待同步）；请保持来宾在线后重试以完成策略对账。";
            return new(
                Succeeded: false,
                FinalAudio: prevAudio,
                FinalMic: prevMic,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: false,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: msg);
        }

        AudioReconnectOutcome enableReconnect;
        try
        {
            enableReconnect = await reconnectDesktop(wantAudio, wantMic);
        }
        catch (Exception ex)
        {
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, prevAudio, prevMic);
            return new(
                Succeeded: false,
                FinalAudio: prevAudio,
                FinalMic: prevMic,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: false,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: "重连桌面应用音频/麦克风设置失败：" + Redaction.SafeError(ex) + (revertVerified ? "（已回滚恢复原策略）" : $"（策略回滚待同步：{revertDetail}）"));
        }

        if (enableReconnect.FallbackOccurred)
        {
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy);
            var fallbackMsg = DescribeEnhancedDropRecovery(
                enableReconnect.DisconnectCode,
                enableReconnect.DisconnectDesc,
                basicReconnected: enableReconnect.Connected,
                revertVerified,
                revertDetail);
            return new(
                Succeeded: false,
                FinalAudio: false,
                FinalMic: false,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: true,
                FallbackToBasic: enableReconnect.Connected,
                IsStickyNotice: true,
                StatusMessage: fallbackMsg);
        }

        if (!enableReconnect.Connected || (wantMic && !enableReconnect.CaptureActive))
        {
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, prevAudio, prevMic);
            var reason = !enableReconnect.Connected
                ? "未能建立增强音频会话连接"
                : "桌面连接已建立，但未能确认麦克风音频采集通道已激活";
            return new(
                Succeeded: false,
                FinalAudio: prevAudio,
                FinalMic: prevMic,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: false,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: revertVerified
                    ? $"{reason}，已回滚并回读确认恢复原设置。"
                    : $"{reason}，且恢复原宿主机/来宾策略未确认（{revertDetail}，已标记待同步）。");
        }

        return new(
            Succeeded: true,
            FinalAudio: wantAudio,
            FinalMic: wantMic,
            PolicyPendingSync: false,
            OldSessionDisconnected: false,
            FallbackToBasic: false,
            IsStickyNotice: false,
            StatusMessage: togglePlayback
                ? "已开启虚拟机声音外放（增强音频会话已连接并完成来宾策略回读）。"
                : "已开启虚拟机麦克风语音输入（增强音频会话已连接并完成来宾策略回读）。");
    }

    internal static async Task<AudioToggleOutcome> ReconcileStandaloneConnectAsync(
        bool requestedAudio,
        bool requestedMic,
        AudioReconnectOutcome connectOutcome,
        Func<bool, bool, Task<HyperV.HyperVAudioHostStatus>> applyPolicy)
    {
        if (connectOutcome.FallbackOccurred)
        {
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, false, false);
            var msg = DescribeEnhancedDropRecovery(
                connectOutcome.DisconnectCode,
                connectOutcome.DisconnectDesc,
                basicReconnected: connectOutcome.Connected,
                revertVerified,
                revertDetail);
            return new(
                Succeeded: false,
                FinalAudio: false,
                FinalMic: false,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: true,
                FallbackToBasic: connectOutcome.Connected,
                IsStickyNotice: true,
                StatusMessage: msg);
        }

        if (!connectOutcome.Connected)
        {
            var releaseUnconfirmed = connectOutcome.DisconnectDesc.Contains("release-unconfirmed", StringComparison.OrdinalIgnoreCase);
            if (requestedAudio || requestedMic)
            {
                var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, false, false);
                var pending = !revertVerified || releaseUnconfirmed;
                var msg = !pending
                    ? "独立桌面窗口已打开但增强音频会话连接失败，已自动回滚并回读确认关闭声音/麦克风策略。"
                    : releaseUnconfirmed
                        ? "独立桌面连接超时且未能确认旧会话释放，请关闭独立窗口后重试（已标记待同步）。"
                        : $"独立桌面窗口已打开但增强音频会话连接失败，且策略回滚未确认（{revertDetail}，已标记待同步）。";
                return new(
                    Succeeded: false,
                    FinalAudio: false,
                    FinalMic: false,
                    PolicyPendingSync: pending,
                    OldSessionDisconnected: !releaseUnconfirmed,
                    FallbackToBasic: false,
                    IsStickyNotice: true,
                    StatusMessage: msg);
            }
            return new(
                Succeeded: false,
                FinalAudio: false,
                FinalMic: false,
                PolicyPendingSync: releaseUnconfirmed,
                OldSessionDisconnected: !releaseUnconfirmed,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: releaseUnconfirmed
                    ? "独立桌面连接超时且未能确认旧会话释放，请关闭独立窗口或点击「返回内嵌桌面」重试。"
                    : "独立桌面窗口已打开，但未能建立桌面连接。可点击「返回内嵌桌面」或重试。");
        }

        if (requestedMic && !connectOutcome.CaptureActive)
        {
            var (revertVerified, revertDetail) = await TryRevertPolicyAsync(applyPolicy, false, false);
            var msg = revertVerified
                ? "独立桌面已连接但未能确认麦克风采集通道激活，已回滚关闭音频/麦克风重定向。"
                : $"独立桌面已连接但未能确认麦克风采集通道激活，且策略回滚未确认（{revertDetail}，已标记待同步）。";
            return new(
                Succeeded: false,
                FinalAudio: false,
                FinalMic: false,
                PolicyPendingSync: !revertVerified,
                OldSessionDisconnected: false,
                FallbackToBasic: false,
                IsStickyNotice: true,
                StatusMessage: msg);
        }

        return new(
            Succeeded: true,
            FinalAudio: requestedAudio,
            FinalMic: requestedMic,
            PolicyPendingSync: false,
            OldSessionDisconnected: false,
            FallbackToBasic: false,
            IsStickyNotice: false,
            StatusMessage: "已在独立窗口显示 Hyper-V 桌面（支持连续缩放与全屏）。点击独立窗「返回内嵌桌面」可回到程序内。");
    }

    internal static async Task<(bool Verified, string Error)> TryRevertPolicyAsync(
        Func<bool, bool, Task<HyperV.HyperVAudioHostStatus>> applyPolicy,
        bool targetAudio = false,
        bool targetMic = false)
    {
        try
        {
            var reverted = await applyPolicy(targetAudio, targetMic);
            if (reverted.IsOnlineVerified(targetAudio, targetMic)) return (true, "");
            return (false, string.IsNullOrWhiteSpace(reverted.GuestError) ? "GUEST_READBACK_UNVERIFIED" : reverted.GuestError);
        }
        catch (Exception ex)
        {
            return (false, Redaction.SafeError(ex));
        }
    }
}

internal sealed class StickyDesktopNoticeState
{
    public string ActiveStickyNotice { get; private set; } = "";
    public bool HasSticky => !string.IsNullOrEmpty(ActiveStickyNotice);

    public string SetSticky(string message)
    {
        ActiveStickyNotice = message ?? "";
        return ActiveStickyNotice;
    }

    public void Clear() => ActiveStickyNotice = "";

    public string Resolve(string incoming, bool isSticky = false, bool clearSticky = false)
    {
        if (clearSticky)
        {
            ActiveStickyNotice = "";
            return incoming;
        }
        if (isSticky)
        {
            ActiveStickyNotice = incoming ?? "";
            return ActiveStickyNotice;
        }
        return !string.IsNullOrEmpty(ActiveStickyNotice) ? ActiveStickyNotice : incoming;
    }
}
