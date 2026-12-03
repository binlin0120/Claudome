using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Claudome.Transport;

namespace ClaudeSetup;

internal sealed class GuestCopySessionPendingException()
    : SetupException("暂时无法建立虚拟机管理连接。可点击「一键连接网络」重试。");

internal enum HyperVGuestStatus
{
    StatusUnavailable, Ready, WindowsSetup, SessionUnavailable, CredentialsRejected, AccessDenied, BootstrapMissing,
    Initializing, PreparingBootstrap, PreparingRemoting, PreparingLoopback, VerifyingEndpoint, EndpointUnavailable,
    FailedInitializing, FailedPreparingBootstrap, FailedPreparingRemoting, FailedPreparingLoopback, FailedVerifyingEndpoint, RepairFailed
}

internal enum HyperVWindowsInstallState
{
    Empty,
    ImageReady,
    Ready,
    NeedsRecovery
}

public sealed record HyperVDisplaySyncResult(string Before, string After, string Applied, double SelectedZoom, string[] Modes,
    bool PowerOffRequired = false, int MaximumWidth = 0, int MaximumHeight = 0,
    string? WorkerError = null, long? TaskResult = null);
internal sealed record HyperVVideoLimitResult(string Status, int Width, int Height);

internal sealed record HyperVWindowsInstallDiagnosis(
    HyperVWindowsInstallState State,
    string Reason,
    int SnapshotCount,
    bool ChainMatchesBase,
    string BaseDiskPath);

// A single elevated, current-user-only pipe session avoids repeated UAC prompts.
// Passwords travel in the protected pipe; command lines contain only the pipe name.
public sealed class HyperV : IVmBackend
{
    private readonly HyperV? launcher;
    private readonly bool displayOnly;
    private readonly bool useCurrentDisplayToken;
    private readonly bool spawnerOnly;
    private readonly Func<SetupOptions, CancellationToken, Task<Stream>>? connectFixture;
    private readonly Func<SetupOptions, CancellationToken, Task<Stream>>? displayConnectFixture;
    private readonly Func<SetupOptions, CancellationToken, Task<Stream>>? spawnerConnectFixture;
    private readonly Func<SetupOptions, CancellationToken, Task<Stream>>? recoveryConnectFixture;
    private readonly bool displayColdStartViaLauncher;
    private readonly bool skipInitialSpawnerAttach;
    private readonly bool recoveryChannelOnly;
    private readonly SemaphoreSlim spawnerRecoveryGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> pendingLaunchRequestIds = new(StringComparer.Ordinal);
    private HyperV? verifier;
    private HyperV? displayHelper;
    private HyperV? displaySpawner;
    private HyperV? recoveryChannel;
    private string? activeRecoveryPipeName;
    private readonly IProgress<InstallationProgress>? progress;
    private Action<string, int?>? diskExpansionProgress;
    internal TimeSpan LaunchVerifierTimeout { get; set; } = TimeSpan.FromSeconds(8);
    internal TimeSpan SpawnerAttachTimeout { get; set; } = TimeSpan.FromSeconds(6);
    internal TimeSpan? OuterLaunchWaitOverride { get; set; }
    public HyperV(IProgress<InstallationProgress>? progress = null) { this.progress = progress; }
    internal HyperV(Func<SetupOptions, CancellationToken, Task<Stream>> connectFixture, IProgress<InstallationProgress>? progress = null,
        Func<SetupOptions, CancellationToken, Task<Stream>>? displayConnectFixture = null, bool displayOnly = false,
        bool displayColdStartViaLauncher = false,
        Func<SetupOptions, CancellationToken, Task<Stream>>? spawnerConnectFixture = null, bool spawnerOnly = false,
        bool skipInitialSpawnerAttach = false,
        Func<SetupOptions, CancellationToken, Task<Stream>>? recoveryConnectFixture = null, bool recoveryChannelOnly = false)
    {
        this.connectFixture = connectFixture;
        this.displayConnectFixture = displayConnectFixture;
        this.spawnerConnectFixture = spawnerConnectFixture;
        this.recoveryConnectFixture = recoveryConnectFixture;
        this.displayOnly = displayOnly;
        this.spawnerOnly = spawnerOnly;
        this.recoveryChannelOnly = recoveryChannelOnly;
        this.displayColdStartViaLauncher = displayColdStartViaLauncher;
        this.skipInitialSpawnerAttach = skipInitialSpawnerAttach;
        this.progress = progress;
    }
    private HyperV(HyperV launcher, bool displayOnly = false, Func<SetupOptions, CancellationToken, Task<Stream>>? connectFixture = null)
    {
        this.launcher = launcher;
        this.displayOnly = displayOnly;
        this.connectFixture = connectFixture;
    }
    private HyperV(bool displayOnly, bool useCurrentDisplayToken = false)
    {
        this.displayOnly = displayOnly;
        this.useCurrentDisplayToken = useCurrentDisplayToken;
    }
    private HyperV(Stream connectedPipe, bool spawnerOnly, Process? workerProcess = null, PrivateFile? ownedWorkerFile = null, bool recoveryChannelOnly = false)
    {
        this.spawnerOnly = spawnerOnly;
        this.recoveryChannelOnly = recoveryChannelOnly;
        pipe = connectedPipe;
        worker = workerProcess;
        workerFile = ownedWorkerFile;
        reader = new(pipe, Encoding.UTF8, false, 4096, true);
        writer = new(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        ConnectionSequence = 1;
    }
    private Stream? pipe;
    private StreamReader? reader;
    private StreamWriter? writer;
    private Process? worker;
    private PrivateFile? workerFile;
    private readonly SemaphoreSlim serial = new(1, 1);
    private int disposed;
    private volatile bool faultedOrAborted;
    private readonly List<string> disposeTrace = [];
    internal IReadOnlyList<string> DisposeTrace => disposeTrace;
    internal int ConnectionSequence { get; private set; }
    internal int ManagementWorkerLaunchCount { get; private set; }
    internal int ElevatedPromptCount { get; private set; }
    internal int SpawnerRecoveryCount { get; private set; }
    internal int DisposedTempSpawnerCount { get; private set; }
    internal int StaleReplyDiscardedCount { get; private set; }
    internal int VerifiedOrphanChildKilledCount { get; private set; }

    internal static bool TryKillVerifiedOwnedPwshChild(int pid, DateTime launchSentUtc)
    {
        if (pid <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            if (!string.Equals(proc.ProcessName, "pwsh", StringComparison.OrdinalIgnoreCase)) return false;
            var startedUtc = proc.StartTime.ToUniversalTime();
            if (startedUtc < launchSentUtc.AddSeconds(-2) || startedUtc > DateTime.UtcNow.AddSeconds(5)) return false;
            proc.Kill(entireProcessTree: true);
            return true;
        }
        catch { return false; }
    }
    internal bool HasManagementConnection => Volatile.Read(ref disposed) == 0 && !faultedOrAborted && pipe is { CanRead: true, CanWrite: true } && (pipe is not NamedPipeServerStream nps || nps.IsConnected) && writer is not null;

    internal static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static bool IsCancellableReadOperation(string operation) => operation is
        "ready" or "running" or "windows-install-state" or "windows-install-diagnose" or
        "clipboard-status" or "gpu-status" or "disk-expansion-inspect" or "boundary-verify" or "ensure-checkpoint-policy" or "sync-display";

    private TimeSpan? TimeoutForOperation(string operation) => operation switch
    {
        "init" => (spawnerOnly || displayOnly || recoveryChannelOnly) ? SpawnerAttachTimeout : TimeSpan.FromSeconds(30),
        "ready" => TimeSpan.FromSeconds(30),
        "repair-guest-session" => TimeSpan.FromSeconds(90),
        "sync-display" => TimeSpan.FromSeconds(30),
        "set-display-limit" => TimeSpan.FromSeconds(20),
        "launch-verifier" => LaunchVerifierTimeout,
        "disk-expansion-inspect" => TimeSpan.FromSeconds(45),
        "disk-expansion-apply" => TimeSpan.FromMinutes(25),
        "disk-expansion-delete-backup" => TimeSpan.FromSeconds(30),
        "gpu-enable" => TimeSpan.FromMinutes(15),
        "gpu-disable" or "gpu-repair" => TimeSpan.FromMinutes(3),
        "gpu-login-display" => TimeSpan.FromSeconds(80),
        _ when IsCancellableReadOperation(operation) => TimeSpan.FromSeconds(30),
        _ => null
    };

    private void AbortPipeUnsafely()
    {
        faultedOrAborted = true;
        var p = Interlocked.Exchange(ref pipe, null);
        var r = Interlocked.Exchange(ref reader, null);
        var w = Interlocked.Exchange(ref writer, null);
        // Dispose the underlying stream FIRST so any blocked ReadLineAsync unblocks immediately
        // without deadlocking on StreamReader / StreamWriter synchronous Flush locks.
        if (p is not null) try { p.Dispose(); } catch { }
        if (r is not null) try { r.Dispose(); } catch { }
        if (w is not null) try { w.Dispose(); } catch { }
    }

    private async Task Connect(SetupOptions o, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (pipe is not null && !faultedOrAborted) return;
        AbortPipeUnsafely();
        if (worker is { } staleWorker)
        {
            worker = null;
            try { if (!staleWorker.HasExited) staleWorker.Kill(entireProcessTree: true); } catch { }
            try { staleWorker.Dispose(); } catch { }
        }
        workerFile?.Dispose();
        workerFile = null;
        faultedOrAborted = false;

        if (connectFixture is not null)
        {
            if (launcher is not null)
            {
                var fixturePipe = "ClaudeSetup-" + Guid.NewGuid().ToString("N");
                var fixtureScript = Paths.Under(o.Private, "HyperVWorker-fixture.ps1");
                _ = await launcher.LaunchChildWorkerAsync(o, fixturePipe, fixtureScript, token);
            }
            pipe = await connectFixture(o, token);
            reader = new(pipe, Encoding.UTF8, false, 4096, true);
            writer = new(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            ConnectionSequence++;
            ManagementWorkerLaunchCount++;
            await CallLocked(o, "init", new { options = o, verificationOnly = launcher is not null && !displayOnly && !spawnerOnly, displayOnly, spawnerOnly }, token);
            if (launcher is null && !displayOnly && !spawnerOnly && !recoveryChannelOnly && spawnerConnectFixture is not null && !skipInitialSpawnerAttach)
            {
                if (displaySpawner is not null) { try { await displaySpawner.DisposeAsync(); } catch { } displaySpawner = null; }
                try
                {
                    displaySpawner = await AttachSpawnerFixtureAsync(o, spawnerConnectFixture, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || Volatile.Read(ref disposed) != 0) { throw; }
                catch { displaySpawner = null; }
            }
            return;
        }

        if (spawnerOnly || recoveryChannelOnly)
            throw new SetupException("显示子通道启动器已失效，将通过隔离恢复通道无弹窗重建。");

        var connectSw = Stopwatch.StartNew();
        var lane = displayOnly ? "display" : (launcher is not null ? "verifier" : "main");
        var resource = Catalog.Resources.Single(r => r.Id == "pwsh");
        var archive = Paths.Under(o.Cache, resource.FileName);
        var hashSw = Stopwatch.StartNew();
        if (!File.Exists(archive) || await Downloader.Hash(archive, token) != resource.Sha256) throw new SetupException("请先下载并核验 PowerShell 组件，再使用 Hyper-V 自动部署。");
        BootTimingLog.Record(o, $"hyperv_connect_archive_hash_{lane}", hashSw.ElapsedMilliseconds);
        var runtime = Paths.Under(o.Private, "host-pwsh");
        SecretStore.RestrictDirectory(o.Private);
        // Always extract from the verified archive; do not trust an unrelated system pwsh.
        Paths.RejectLinks(runtime);
        var extractSw = Stopwatch.StartNew();
        HostRuntime.ExtractVerified(archive, runtime);
        BootTimingLog.Record(o, $"hyperv_connect_extract_{lane}", extractSw.ElapsedMilliseconds);
        var name = "ClaudeSetup-" + Guid.NewGuid().ToString("N");
        var serverPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe = serverPipe;
        workerFile = new PrivateFile(o.Private, Catalog.EmbeddedText("HyperVWorker.ps1"), ".ps1");
        var isMainWorker = launcher is null && !displayOnly && !spawnerOnly && !recoveryChannelOnly;
        var alreadyElevated = IsCurrentProcessElevated();
        NamedPipeServerStream? spawnerPipe = null;
        string? spawnerPipeName = null;
        string? recoveryPipeName = null;
        if (isMainWorker && !alreadyElevated)
        {
            spawnerPipeName = "ClaudeSetup-" + Guid.NewGuid().ToString("N");
            recoveryPipeName = "ClaudeSetup-" + Guid.NewGuid().ToString("N");
            spawnerPipe = new NamedPipeServerStream(spawnerPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        try
        {
            if (launcher is null || (displayOnly && alreadyElevated))
            {
                var useRunAs = !alreadyElevated && !useCurrentDisplayToken;
                var start = useRunAs
                    ? new ProcessStartInfo(Path.Combine(runtime, "pwsh.exe")) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }
                    : new ProcessStartInfo(Path.Combine(runtime, "pwsh.exe")) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-File", workerFile.FileName, "-PipeName", name }) start.ArgumentList.Add(arg);
                if (spawnerPipeName is not null)
                {
                    start.ArgumentList.Add("-SpawnerPipeName");
                    start.ArgumentList.Add(spawnerPipeName);
                }
                if (recoveryPipeName is not null)
                {
                    start.ArgumentList.Add("-RecoveryPipeName");
                    start.ArgumentList.Add(recoveryPipeName);
                }
                if (useRunAs) ElevatedPromptCount++;
                ManagementWorkerLaunchCount++;
                worker = Process.Start(start) ?? throw new SetupException("未启动 Hyper-V 管理组件，请确认管理员提示。");
            }
            else
            {
                var id = await launcher.LaunchChildWorkerAsync(o, name, workerFile.FileName, token);
                worker = Process.GetProcessById(int.Parse(id));
            }
            var spawnSw = Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
            timeout.CancelAfter(displayOnly ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(3));
            await serverPipe.WaitForConnectionAsync(timeout.Token);
            BootTimingLog.Record(o, $"hyperv_connect_pipe_{lane}", spawnSw.ElapsedMilliseconds);
            reader = new(pipe, Encoding.UTF8, false, 4096, true); writer = new(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            ConnectionSequence++;
            var initSw = Stopwatch.StartNew();
            await CallLocked(o, "init", new { options = o, verificationOnly = launcher is not null && !displayOnly && !spawnerOnly && !recoveryChannelOnly, displayOnly, spawnerOnly }, token);
            BootTimingLog.Record(o, $"hyperv_connect_init_{lane}", initSw.ElapsedMilliseconds);
            if (recoveryPipeName is not null) activeRecoveryPipeName = recoveryPipeName;

            if (spawnerPipe is not null)
            {
                if (displaySpawner is not null) { try { await displaySpawner.DisposeAsync(); } catch { } displaySpawner = null; }
                var initialPipe = spawnerPipe;
                spawnerPipe = null;
                var spawnerSw = Stopwatch.StartNew();
                try
                {
                    displaySpawner = await AttachSpawnerPipeAsync(o, initialPipe, spawnerProc: null, ownedScript: null, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || Volatile.Read(ref disposed) != 0) { throw; }
                catch { displaySpawner = null; }
                BootTimingLog.Record(o, $"hyperv_connect_spawner_{lane}", spawnerSw.ElapsedMilliseconds);
            }
            BootTimingLog.Record(o, $"hyperv_connect_total_{lane}", connectSw.ElapsedMilliseconds);
        }
        finally
        {
            if (spawnerPipe is not null) try { spawnerPipe.Dispose(); } catch { }
        }
    }

    private async Task<HyperV> AttachSpawnerPipeAsync(SetupOptions o, NamedPipeServerStream spawnerPipe, Process? spawnerProc, PrivateFile? ownedScript, CancellationToken token)
    {
        HyperV? tempSpawner = null;
        using var attachCts = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
        attachCts.CancelAfter(SpawnerAttachTimeout);
        try
        {
            await spawnerPipe.WaitForConnectionAsync(attachCts.Token);
            tempSpawner = new HyperV(spawnerPipe, spawnerOnly: true, workerProcess: spawnerProc, ownedWorkerFile: ownedScript)
            {
                LaunchVerifierTimeout = LaunchVerifierTimeout,
                SpawnerAttachTimeout = SpawnerAttachTimeout,
                OuterLaunchWaitOverride = OuterLaunchWaitOverride
            };
            spawnerPipe = null!;
            spawnerProc = null;
            ownedScript = null;
            await tempSpawner.CallLocked(o, "init", new { options = o, verificationOnly = false, displayOnly = false, spawnerOnly = true },
                attachCts.Token, honorCancelToken: true, timeoutOverride: SpawnerAttachTimeout);
            if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested)
                throw new OperationCanceledException("Hyper-V 实例已关闭或请求已取消。");
            var ready = tempSpawner;
            tempSpawner = null;
            return ready;
        }
        catch (Exception ex)
        {
            if (tempSpawner is not null)
            {
                DisposedTempSpawnerCount++;
                try { await tempSpawner.DisposeAsync(); } catch { }
            }
            if (spawnerProc is not null) { try { if (!spawnerProc.HasExited) spawnerProc.Kill(entireProcessTree: true); spawnerProc.Dispose(); } catch { } }
            if (spawnerPipe is not null) { try { spawnerPipe.Dispose(); } catch { } }
            ownedScript?.Dispose();
            if (ex is OperationCanceledException && !token.IsCancellationRequested && !disposeCts.IsCancellationRequested && attachCts.IsCancellationRequested)
                throw new SetupException("连接或初始化 Hyper-V 显示子通道启动器超时，已释放临时资源。");
            throw;
        }
    }

    private async Task<HyperV> AttachSpawnerFixtureAsync(SetupOptions o, Func<SetupOptions, CancellationToken, Task<Stream>> fixture, CancellationToken token)
    {
        HyperV? tempSpawner = null;
        Stream? rawStream = null;
        using var attachCts = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
        attachCts.CancelAfter(SpawnerAttachTimeout);
        try
        {
            rawStream = await fixture(o, attachCts.Token);
            tempSpawner = new HyperV(rawStream, spawnerOnly: true)
            {
                LaunchVerifierTimeout = LaunchVerifierTimeout,
                SpawnerAttachTimeout = SpawnerAttachTimeout,
                OuterLaunchWaitOverride = OuterLaunchWaitOverride
            };
            rawStream = null;
            await tempSpawner.CallLocked(o, "init", new { options = o, verificationOnly = false, displayOnly = false, spawnerOnly = true },
                attachCts.Token, honorCancelToken: true, timeoutOverride: SpawnerAttachTimeout);
            if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested)
                throw new OperationCanceledException("Hyper-V 实例已关闭或请求已取消。");
            var ready = tempSpawner;
            tempSpawner = null;
            return ready;
        }
        catch (Exception ex)
        {
            if (tempSpawner is not null)
            {
                DisposedTempSpawnerCount++;
                try { await tempSpawner.DisposeAsync(); } catch { }
            }
            if (rawStream is not null) { try { rawStream.Dispose(); } catch { } }
            if (ex is OperationCanceledException && !token.IsCancellationRequested && !disposeCts.IsCancellationRequested && attachCts.IsCancellationRequested)
                throw new SetupException("连接或初始化 Hyper-V 显示子通道启动器超时，已释放临时资源。");
            throw;
        }
    }

    internal async Task<string> LaunchChildWorkerAsync(SetupOptions options, string pipeName, string scriptPath, CancellationToken callerToken, bool spawnAsSpawner = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var outerWait = OuterLaunchWaitOverride ?? LaunchVerifierTimeout;
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        waitCts.CancelAfter(outerWait);
        try
        {
            await serial.WaitAsync(waitCts.Token);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("已取消 Hyper-V 子通道启动，主管理通道保持可用。", callerToken);
        }
        catch (OperationCanceledException)
        {
            if (spawnerOnly) AbortPipeUnsafely();
            throw new SetupException("等待 Hyper-V 显示子通道启动器超时，主管理通道保持未中断。");
        }

        // Once the pipe lock is acquired, do NOT bind callerToken to abort the main pipe on cancel.
        // If this instance is an isolated spawnerOnly or recoveryChannelOnly channel and the outer timeout fires BEFORE
        // the inner RPC timeout, immediately retire ONLY this isolated channel (NEVER touching the main pipe).
        var launchSentUtc = DateTime.UtcNow;
        var rpcTask = RunLaunchVerifierLockedAsync(options, pipeName, scriptPath, spawnAsSpawner);
        try
        {
            return await rpcTask.WaitAsync(waitCts.Token);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            _ = CleanupLateLaunchedChildAsync(rpcTask, launchSentUtc);
            throw new OperationCanceledException("已取消 Hyper-V 子通道启动，主管理通道保持可用。", callerToken);
        }
        catch (OperationCanceledException)
        {
            if (spawnerOnly || recoveryChannelOnly) AbortPipeUnsafely();
            _ = CleanupLateLaunchedChildAsync(rpcTask, launchSentUtc);
            throw new SetupException("启动 Hyper-V 显示子通道超时，已放弃本次冷启动。");
        }
        catch (TimeoutException)
        {
            if (spawnerOnly || recoveryChannelOnly) AbortPipeUnsafely();
            _ = CleanupLateLaunchedChildAsync(rpcTask, launchSentUtc);
            throw new SetupException("启动 Hyper-V 显示子通道超时，已放弃本次冷启动。");
        }
    }

    private async Task<string> RunLaunchVerifierLockedAsync(SetupOptions options, string pipeName, string scriptPath, bool spawnAsSpawner)
    {
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (pipe is null || faultedOrAborted)
            {
                if ((spawnerOnly || recoveryChannelOnly) && connectFixture is null)
                    throw new SetupException("显示子通道启动器已失效，需要经隔离恢复通道重建。");
                using var connectCts = new CancellationTokenSource(LaunchVerifierTimeout);
                await Connect(options, connectCts.Token);
            }
            return await CallLocked(options, "launch-verifier", new { pipeName, scriptPath, spawnerOnly = spawnAsSpawner }, CancellationToken.None);
        }
        finally
        {
            try { if (Volatile.Read(ref disposed) == 0) serial.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task<HyperV> EnsureRecoveryChannelAsync(SetupOptions o, CancellationToken token)
    {
        if (recoveryChannel is { faultedOrAborted: false } existing && existing.HasManagementConnection)
        {
            existing.LaunchVerifierTimeout = LaunchVerifierTimeout;
            existing.SpawnerAttachTimeout = SpawnerAttachTimeout;
            existing.OuterLaunchWaitOverride = OuterLaunchWaitOverride;
            return existing;
        }
        if (recoveryChannel is { } stale)
        {
            recoveryChannel = null;
            try { await stale.DisposeAsync(); } catch { }
        }

        if (recoveryConnectFixture is not null)
        {
            Stream? raw = null;
            HyperV? temp = null;
            using var attachCts = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
            attachCts.CancelAfter(SpawnerAttachTimeout);
            try
            {
                raw = await recoveryConnectFixture(o, attachCts.Token);
                temp = new HyperV(raw, spawnerOnly: false, recoveryChannelOnly: true)
                {
                    LaunchVerifierTimeout = LaunchVerifierTimeout,
                    SpawnerAttachTimeout = SpawnerAttachTimeout,
                    OuterLaunchWaitOverride = OuterLaunchWaitOverride
                };
                raw = null;
                await temp.CallLocked(o, "init", new { options = o, verificationOnly = false, displayOnly = false, spawnerOnly = false },
                    attachCts.Token, honorCancelToken: true, timeoutOverride: SpawnerAttachTimeout);
                if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested)
                    throw new OperationCanceledException("Hyper-V 恢复通道建立已取消。");
                recoveryChannel = temp;
                temp = null;
                return recoveryChannel;
            }
            catch (Exception ex)
            {
                if (temp is not null) { try { await temp.DisposeAsync(); } catch { } }
                if (raw is not null) { try { raw.Dispose(); } catch { } }
                if (ex is OperationCanceledException && !token.IsCancellationRequested && !disposeCts.IsCancellationRequested && attachCts.IsCancellationRequested)
                    throw new SetupException("连接或初始化 Hyper-V 显示恢复通道超时，主管理连接保持完好。");
                throw;
            }
        }

        if (string.IsNullOrEmpty(activeRecoveryPipeName))
            throw new SetupException("Hyper-V 显示恢复通道未启用，请使用「独立窗口查看」。");

        NamedPipeServerStream? recPipe = null;
        HyperV? tempRec = null;
        using var recCts = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
        recCts.CancelAfter(SpawnerAttachTimeout);
        try
        {
            recPipe = new NamedPipeServerStream(activeRecoveryPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await recPipe.WaitForConnectionAsync(recCts.Token);
            tempRec = new HyperV(recPipe, spawnerOnly: false, recoveryChannelOnly: true)
            {
                LaunchVerifierTimeout = LaunchVerifierTimeout,
                SpawnerAttachTimeout = SpawnerAttachTimeout,
                OuterLaunchWaitOverride = OuterLaunchWaitOverride
            };
            recPipe = null;
            await tempRec.CallLocked(o, "init", new { options = o, verificationOnly = false, displayOnly = false, spawnerOnly = false },
                recCts.Token, honorCancelToken: true, timeoutOverride: SpawnerAttachTimeout);
            if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested)
                throw new OperationCanceledException("Hyper-V 恢复通道建立已取消。");
            recoveryChannel = tempRec;
            tempRec = null;
            return recoveryChannel;
        }
        catch (Exception ex)
        {
            if (tempRec is not null) { try { await tempRec.DisposeAsync(); } catch { } }
            if (recPipe is not null) { try { recPipe.Dispose(); } catch { } }
            if (ex is OperationCanceledException && !token.IsCancellationRequested && !disposeCts.IsCancellationRequested && recCts.IsCancellationRequested)
                throw new SetupException("连接或初始化 Hyper-V 显示恢复通道超时，主管理连接保持完好。");
            throw;
        }
    }

    private async Task<HyperV> EnsureDisplaySpawnerAsync(SetupOptions o, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (displaySpawner is { faultedOrAborted: false } current && current.HasManagementConnection)
        {
            current.LaunchVerifierTimeout = LaunchVerifierTimeout;
            current.SpawnerAttachTimeout = SpawnerAttachTimeout;
            current.OuterLaunchWaitOverride = OuterLaunchWaitOverride;
            return current;
        }

        using var linkedToken = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
        await spawnerRecoveryGate.WaitAsync(linkedToken.Token);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (displaySpawner is { faultedOrAborted: false } raced && raced.HasManagementConnection)
            {
                raced.LaunchVerifierTimeout = LaunchVerifierTimeout;
                raced.SpawnerAttachTimeout = SpawnerAttachTimeout;
                raced.OuterLaunchWaitOverride = OuterLaunchWaitOverride;
                return raced;
            }

            if (displaySpawner is { } stale)
            {
                displaySpawner = null;
                try { await stale.DisposeAsync(); } catch { }
            }

            if (!HasManagementConnection)
                throw new SetupException("Hyper-V 主管理连接尚未就绪，暂无法重建显示子通道启动器。");

            // Always request replacement spawner over the isolated recovery channel (NEVER over main management pipe!)
            // so a no-reply or late reply during rebuild can NEVER close or desync the main management pipe.
            HyperV? rec = null;
            if (recoveryConnectFixture is not null || !string.IsNullOrEmpty(activeRecoveryPipeName))
                rec = await EnsureRecoveryChannelAsync(o, linkedToken.Token);

            if (spawnerConnectFixture is not null)
            {
                var fixturePipe = "ClaudeSetup-" + Guid.NewGuid().ToString("N");
                var fixtureScript = Paths.Under(o.Private, "HyperVWorker-spawner-fixture.ps1");
                if (rec is not null)
                {
                    try
                    {
                        _ = await rec.LaunchChildWorkerAsync(o, fixturePipe, fixtureScript, linkedToken.Token, spawnAsSpawner: true);
                        StaleReplyDiscardedCount += rec.StaleReplyDiscardedCount;
                        rec.StaleReplyDiscardedCount = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        if (rec.faultedOrAborted && ReferenceEquals(recoveryChannel, rec))
                        {
                            recoveryChannel = null;
                            try { await rec.DisposeAsync(); } catch { }
                        }
                        throw;
                    }
                }
                else
                {
                    _ = await LaunchChildWorkerAsync(o, fixturePipe, fixtureScript, linkedToken.Token, spawnAsSpawner: true);
                }

                var recovered = await AttachSpawnerFixtureAsync(o, spawnerConnectFixture, linkedToken.Token);
                if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested)
                {
                    DisposedTempSpawnerCount++;
                    try { await recovered.DisposeAsync(); } catch { }
                    throw new OperationCanceledException("Hyper-V 实例已关闭，已回收迟到的显示启动器。");
                }
                SpawnerRecoveryCount++;
                displaySpawner = recovered;
                return recovered;
            }

            if (rec is null)
                throw new SetupException("Hyper-V 显示恢复通道不可用，主管理连接保持完好，请使用「独立窗口查看」。");

            var spawnerPipeName = "ClaudeSetup-" + Guid.NewGuid().ToString("N");
            var spawnerPipe = new NamedPipeServerStream(spawnerPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            PrivateFile? ownedScript = null;
            Process? spawnerProc = null;
            try
            {
                string scriptPath;
                if (workerFile is not null && File.Exists(workerFile.FileName))
                    scriptPath = workerFile.FileName;
                else
                {
                    ownedScript = new PrivateFile(o.Private, Catalog.EmbeddedText("HyperVWorker.ps1"), ".ps1");
                    scriptPath = ownedScript.FileName;
                }
                string id;
                try
                {
                    id = await rec.LaunchChildWorkerAsync(o, spawnerPipeName, scriptPath, linkedToken.Token, spawnAsSpawner: true);
                    StaleReplyDiscardedCount += rec.StaleReplyDiscardedCount;
                    rec.StaleReplyDiscardedCount = 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    if (rec.faultedOrAborted && ReferenceEquals(recoveryChannel, rec))
                    {
                        recoveryChannel = null;
                        try { await rec.DisposeAsync(); } catch { }
                    }
                    throw;
                }
                if (int.TryParse(id, out var pid) && pid > 0)
                {
                    try { spawnerProc = Process.GetProcessById(pid); } catch { }
                }
                var pipeToAttach = spawnerPipe;
                var procToAttach = spawnerProc;
                var scriptToAttach = ownedScript;
                spawnerPipe = null!;
                spawnerProc = null;
                ownedScript = null;
                var recovered = await AttachSpawnerPipeAsync(o, pipeToAttach, procToAttach, scriptToAttach, linkedToken.Token);
                if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested)
                {
                    DisposedTempSpawnerCount++;
                    try { await recovered.DisposeAsync(); } catch { }
                    throw new OperationCanceledException("Hyper-V 实例已关闭，已回收迟到的显示启动器。");
                }
                SpawnerRecoveryCount++;
                displaySpawner = recovered;
                return recovered;
            }
            catch
            {
                if (spawnerProc is not null) { try { if (!spawnerProc.HasExited) spawnerProc.Kill(entireProcessTree: true); spawnerProc.Dispose(); } catch { } }
                if (spawnerPipe is not null) { try { spawnerPipe.Dispose(); } catch { } }
                ownedScript?.Dispose();
                throw;
            }
        }
        finally
        {
            spawnerRecoveryGate.Release();
        }
    }

    private async Task CleanupLateLaunchedChildAsync(Task<string> rpcTask, DateTime launchSentUtc)
    {
        try
        {
            var idText = await rpcTask;
            if (int.TryParse(idText, out var pid) && TryKillVerifiedOwnedPwshChild(pid, launchSentUtc))
                VerifiedOrphanChildKilledCount++;
        }
        catch { }
    }
    private async Task<string> Call(SetupOptions options, string operation, object? data, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await serial.WaitAsync(token);
        try {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (pipe is null || faultedOrAborted) await Connect(options, token);
            return await CallLocked(options, operation, data, token);
        } finally {
            try { if (Volatile.Read(ref disposed) == 0) serial.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task<string> CallLocked(SetupOptions options, string operation, object? data, CancellationToken token, bool honorCancelToken = false, TimeSpan? timeoutOverride = null)
    {
        token.ThrowIfCancellationRequested();
        var cancellableRead = honorCancelToken || IsCancellableReadOperation(operation) ||
            ((spawnerOnly || displayOnly || recoveryChannelOnly) && operation == "init");
        var opTimeout = timeoutOverride ?? TimeoutForOperation(operation);
        var activeWriter = writer ?? throw new SetupException("Hyper-V 管理通道未就绪，请重试。");
        var activeReader = reader ?? throw new SetupException("Hyper-V 管理通道未就绪，请重试。");
        var requestId = Guid.NewGuid().ToString("N");
        var isLaunchRequest = operation == "launch-verifier";
        if (isLaunchRequest) pendingLaunchRequestIds[requestId] = DateTime.UtcNow;
        var payload = JsonSerializer.Serialize(new { id = requestId, operation, data });
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellableRead ? token : CancellationToken.None, disposeCts.Token);
            await activeWriter.WriteLineAsync(payload.AsMemory(), writeCts.Token)
                .WaitAsync(TimeSpan.FromSeconds(10), writeCts.Token);
        }
        catch (OperationCanceledException) when (cancellableRead && token.IsCancellationRequested)
        {
            AbortPipeUnsafely();
            throw new OperationCanceledException("已暂停当前 Hyper-V 检查，原任务保留。", token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException)
        {
            AbortPipeUnsafely();
            throw new SetupException("Hyper-V 管理通道发送请求失败，原任务已保留，请继续部署。");
        }

        JsonDocument result;
        while (true) {
            string? line;
            using var timeoutCts = opTimeout is { } d ? new CancellationTokenSource(d) : null;
            using var linkedCts = cancellableRead
                ? (timeoutCts is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token, disposeCts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token))
                : (timeoutCts is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, disposeCts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token));
            try { line = await activeReader.ReadLineAsync(linkedCts.Token); }
            catch (OperationCanceledException) when (Volatile.Read(ref disposed) != 0)
            {
                AbortPipeUnsafely();
                throw new OperationCanceledException("Hyper-V 管理通道已关闭。");
            }
            catch (OperationCanceledException) when (cancellableRead && token.IsCancellationRequested)
            {
                AbortPipeUnsafely();
                throw new OperationCanceledException("已暂停当前 Hyper-V 检查，原任务保留。", token);
            }
            catch (OperationCanceledException) when (timeoutCts?.IsCancellationRequested == true)
            {
                AbortPipeUnsafely();
                if (operation is "launch-verifier" or "init" && (spawnerOnly || displayOnly || recoveryChannelOnly))
                    throw new SetupException("启动或初始化 Hyper-V 显示子通道超时，已放弃本次冷启动。");
                if (operation == "launch-verifier")
                    throw new SetupException("启动 Hyper-V 显示子通道超时，已放弃本次冷启动。");
                if (operation is "ready" or "repair-guest-session")
                    throw new HandoffException(new("Hyper-V 来宾初始化检查超时",
                        [operation == "ready" ? "来宾 PowerShell Direct 未在 30 秒内返回状态。" : "来宾会话修复未在 90 秒内返回结果。",
                         "请保留原虚拟机和当前安装进度，确认 Windows 桌面及初始化状态后继续原任务。"], "guest-wait"));
                if (operation is "gpu-enable" or "gpu-disable" or "gpu-repair")
                    throw new SetupException("共享 GPU 操作超时。请等待虚拟机状态稳定，再重新检查共享 GPU 状态。");
                if (operation == "sync-display")
                    throw new SetupException("已确认显示档位，但来宾显示调整未在 30 秒内回报结果。保留当前画面。");
                if (operation == "set-display-limit")
                    throw new SetupException("未能确认分辨率上限的设置结果，请确认虚拟机已关机后再检查。");
                throw new HandoffException(new("Hyper-V 状态查询超时",
                    ["宿主机未在 30 秒内完成当前只读状态回读，已安全断开本次通道。",
                     "原虚拟机与磁盘保留完好，请确认 Hyper-V 管理器状态后继续原任务。"], "guest-wait"));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                AbortPipeUnsafely();
                if (Volatile.Read(ref disposed) != 0 || (cancellableRead && token.IsCancellationRequested))
                    throw new OperationCanceledException("已暂停当前 Hyper-V 检查，原任务保留。", token);
                throw new SetupException("Hyper-V 管理通道已结束，原任务会保留，请继续部署。");
            }
            if (line is null)
            {
                AbortPipeUnsafely();
                if (Volatile.Read(ref disposed) != 0 || (cancellableRead && token.IsCancellationRequested))
                    throw new OperationCanceledException("已暂停当前 Hyper-V 检查，原任务保留。", token);
                throw new SetupException("Hyper-V 管理通道已结束，原任务会保留，请继续部署。");
            }
            result = JsonDocument.Parse(line);
            if (!result.RootElement.TryGetProperty("event", out var kind))
            {
                if (result.RootElement.TryGetProperty("id", out var respIdProp) &&
                    respIdProp.ValueKind == JsonValueKind.String &&
                    respIdProp.GetString() is { Length: > 0 } respId &&
                    !string.Equals(respId, requestId, StringComparison.Ordinal))
                {
                    StaleReplyDiscardedCount++;
                    // Only reclaim a late PID when respId belongs to a launch-verifier request WE issued on this channel,
                    // AND the target process identity (pwsh + launch time window) is verified to prevent killing unrelated PIDs.
                    if (pendingLaunchRequestIds.TryRemove(respId, out var orphanLaunchUtc) &&
                        result.RootElement.TryGetProperty("value", out var lateVal) &&
                        lateVal.ValueKind == JsonValueKind.String &&
                        int.TryParse(lateVal.GetString(), out var orphanPid) &&
                        TryKillVerifiedOwnedPwshChild(orphanPid, orphanLaunchUtc))
                    {
                        VerifiedOrphanChildKilledCount++;
                    }
                    result.Dispose();
                    continue;
                }
                if (isLaunchRequest) pendingLaunchRequestIds.TryRemove(requestId, out _);
                break;
            }
            using (result) {
                var eventKind = kind.GetString();
                if (eventKind == "disk-expansion-progress" && operation == "disk-expansion-apply")
                {
                    var message = result.RootElement.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String
                        ? mp.GetString() ?? "" : "";
                    int? percent = result.RootElement.TryGetProperty("percent", out var pp) && pp.ValueKind == JsonValueKind.Number
                        ? pp.GetInt32() : null;
                    diskExpansionProgress?.Invoke(message, percent);
                    continue;
                }
                if (eventKind != "install-progress" || operation is not ("windows" or "cleanup-recovery")) throw new SetupException("安装进度与当前操作不符。");
                progress?.Report(InstallationProgress.FromWorker(result.RootElement));
            }
        }
            using var completedResponse = result;
            if (!result.RootElement.GetProperty("ok").GetBoolean()) {
                var code = result.RootElement.GetProperty("code").GetString();
                if(code is "HYPERV_DISK_RECOVERY" or "HYPERV_DISK_MOUNTED") throw new HandoffException(new("原安装磁盘需要确认",["程序已支持安装检查点恢复，并保留中断磁盘；本次检测到无法自动接管的挂载、附加关系或文件缺失。","请确认本任务虚拟机已正常关机，并在磁盘管理中分离本任务仍被主机挂载的 VHDX（不要删除文件）。","核对并恢复原磁盘/任务文件后，回到助手继续；不会格式化原磁盘或覆盖已有系统。"],"hyperv-disk-recovery"));
                if(code=="GUEST_LOGIN_REQUIRED") throw new HandoffException(new("先登录虚拟机 Windows 桌面",["打开本任务的虚拟机窗口，用保存的虚拟机账号登录 Windows 桌面。","保持桌面登录状态，再回到助手继续；程序会在来宾桌面完成应用配置，不需要开启增强会话。"],"guest-login"));
                if(code=="HYPERV_CONSOLE_CONSENT") throw new HandoffException(new("确认 Hyper-V 基本会话保护",["Hyper-V 增强会话可能共享主机剪贴板和设备，本项目使用基本会话。","继续将关闭这台主机的增强会话策略；这会影响主机上的其他 Hyper-V 虚拟机。程序保存原值，在所有受保护环境正常关机后，可从安装环境最后一页恢复。","如果不接受此项主机设置变化，请选择 VirtualBox 或 VMware；不会自动替你切换。"],"hyperv-console"));
                if(code=="HYPERV_CONSOLE_SHUTDOWN") throw new HandoffException(new("正常关机后调整会话保护",["请保存虚拟机内的工作，关闭其连接窗口并正常关机。","关机后回到助手继续，程序不会强制关机或丢弃保存的数据。"],"hyperv-console-shutdown"));
                var detail = code switch {
                    "HYPERV_RESTART" => "Hyper-V 功能变更需要重启。请保存工作并自行重启电脑，再载入此任务继续。",
                    "HYPERV_EDITION" => "当前 Windows 版本不支持 Hyper-V，请升级专业版或选择其他方案。",
                    "HYPERV_SWITCH" => "未找到 Windows 默认虚拟交换机，请确认 Hyper-V 启用并重启后重试；程序没有修改物理网卡。",
                    "VM_COLLISION" => "同名虚拟机或磁盘目录已存在，未覆盖。请载入原任务或另选名称和目录。",
                    "GPU_CHANGE_IN_PROGRESS" => "已有共享 GPU 操作正在处理。请等待完成后刷新状态。",
                    "GPU_VM_SCOPE" => "共享 GPU 仅支持没有虚拟网卡的第二代 Hyper-V 虚拟机。",
                    "GPU_VM_STATE" => "当前虚拟机状态不允许修改共享 GPU。请刷新状态后重试。",
                    "GPU_UNSUPPORTED" => "没有找到一张可用于此功能的 NVIDIA 显卡。请点击“刷新状态”查看具体的显卡筛选原因。",
                    "GPU_MULTIPLE_CANDIDATES" => "检测到多张满足条件的 NVIDIA 可分区显卡，当前版本仅支持单张目标 NVIDIA 显卡。",
                    "GPU_MARKER_MISMATCH" or "GPU_NOT_MANAGED" => "无法确认此前的 GPU 配置由 Claudome 创建，已停止操作。",
                    "GPU_VM_SHUTDOWN" => "虚拟机未能正常关机。请在来宾内保存工作，关闭拦截关机的应用后重试。",
                    "GPU_REPAIR_NOT_REQUIRED" => "当前显卡状态已变化，请刷新状态。",
                    "GPU_REPAIR_FLAGS" => "无法安全更新虚拟机内的显卡兼容设置。",
                    "GPU_DRIVER_PERMISSIONS" => "无法修复虚拟机内的显卡驱动权限。请刷新状态后重试。",
                    "GPU_GUEST_DISK_FULL" => "虚拟机系统盘空间不足，无法复制显卡驱动。",
                    "GPU_GUEST_DRIVER_CONFLICT" or "GPU_DRIVER_VERIFY_FAILED" or "GPU_DRIVER_PATH" => "显卡驱动文件核对失败。请检查驱动状态后重试。",
                    "VM_SCOPE" => "Hyper-V 虚拟机身份或目录与任务不符，已停止。",
                    "VM_SECURITY" => "Hyper-V 安全启动或虚拟 TPM 回读未通过，未继续安装。",
                    "VM_KEY_PROTECTOR_READ_FAILED" => "无法读取本任务的 Hyper-V 密钥保护器。请查看同一时间的 Hyper-V-VMMS 管理日志。",
                    "VM_KEY_PROTECTOR_SETUP_FAILED" => "未能创建或回读本任务的本地密钥保护器。请保留原任务并查看 Hyper-V-VMMS 管理日志。",
                    "VM_TPM_ENABLE_FAILED" => "Hyper-V 未能启用虚拟 TPM。已保留原密钥保护器，请查看 Hyper-V-VMMS 管理日志。",
                    "VM_CHECKPOINT_POLICY" => "Hyper-V 未能关闭当前虚拟机的自动检查点设置，请确认虚拟机已正常关机且无未合并检查点后重试。",
                    "HYPERV_CHECKPOINT_ACTIVE" => "当前虚拟机存在尚未合并的检查点或差分盘（.avhdx）。请保持原盘不要删除，先正常关机并在 Hyper-V 管理器合并检查点后继续。",
                    "EXPAND_OWNERSHIP" => "不能同时确认 Claudome 任务归属、原 VM ID 和系统盘，或任务不符合首版扩容范围。",
                    "EXPAND_CHECKPOINT" => "存在检查点或自动检查点已开启。本程序不会自动删除、合并检查点，未改动磁盘。",
                    "EXPAND_ENCRYPTED" => "来宾 BitLocker、虚拟机或磁盘加密状态不支持或无法确认。未更改加密设置，未改动磁盘。",
                    "EXPAND_HOST_SPACE" => "无法确认本地宿主卷，或宿主卷剩余空间不足（需至少覆盖增加量再加 512 MiB 余量）。",
                    "EXPAND_BACKUP" => "备份未通过核对。请选择位于虚拟机目录之外、未挂载、同盘标识且容量等于扩容前原盘的离线 VHDX 备份。",
                    "EXPAND_SHARED_DISK" => "原盘被其他虚拟机或检查点引用，或无法确认磁盘未被共享，已停止扩容。",
                    "EXPAND_LAYOUT" => "来宾 C 盘身份、容量或布局不符合要求。首版仅支持 EFI、MSR、C 盘依序排列的单 GPT/NTFS 系统盘，C 盘后不得有恢复分区等阻挡分区。",
                    "EXPAND_GUEST_CHANNEL" => "未能建立任务虚拟机的 PowerShell Direct 来宾管理会话。请确认 Windows 已启动及来宾管理员密码正确。",
                    "EXPAND_GUEST_READBACK" => "未确认来宾 C 盘已按目标扩大。若虚拟硬盘已扩大，请重开「扩容系统盘」继续完成 C 盘扩展，不要重新填写增加量。",
                    "EXPAND_VHD" => "未确认原 VHDX 达到记录中的绝对目标，不会再次累加空间。请重开扩容窗口核对状态。",
                    "EXPAND_POWER" => "未能确认正常关机或当前电源状态不支持，未执行强制断电。",
                    "EXPAND_BUSY" => "同一虚拟机的扩容操作正在进行，请稍后重新核对。",
                    "EXPAND_CHANGED" => "确认后虚拟机状态、目标盘或容量已发生变化，已停止操作。请重新查看实际状态。",
                    "EXPAND_BACKUP_CLEANUP_BLOCKED" => "当前历史记录缺少可核验的备份身份或任务状态不支持一键清理，已保留原文件。",
                    "EXPAND_BACKUP_CLEANUP_REFERENCED" => "该备份文件当前已挂载或正被虚拟机/检查点引用，已停止清理并保留文件。",
                    "EXPAND_BACKUP_CLEANUP_MISMATCH" => "目标路径上的文件已被替换、移动或与登记的备份身份不符，已停止清理并保留现有文件。",
                    "RESOURCES_BUSY" => "同一虚拟机的资源或磁盘维护操作正在进行，请稍后重试。",
                    "RESOURCES_VM_NOT_OFF" => "虚拟机尚未关机。请先在来宾 Windows 内正常关机后再修改 CPU 和内存；本入口不会强制断电。",
                    "RESOURCES_INVALID_RANGE" => "请填写有效的 CPU 核数（2 核至宿主机逻辑处理器上限）和内存（4096–32768 MB）。",
                    "RESOURCES_DYNAMIC_RANGE" => "当前虚拟机启用了动态内存，启动内存必须落在现有动态内存最小/最大范围内（不会私自更改内存模式）。",
                    "RESOURCES_WRITE_FAILED" => "未能写入新的 Hyper-V CPU/内存设置，已尝试回滚至原值，请重新核对。",
                    "RESOURCES_READBACK_MISMATCH" => "Hyper-V 资源修改回读未通过，已尝试回滚至原值，请重新核对。",
                    "RESOURCES_ROLLBACK_FAILED" => "Hyper-V 资源修改及自动回滚均未完全确认，请重新载入任务并核对当前实际 CPU/内存值。",
                    "DISK_SCOPE" => "虚拟磁盘身份校验失败，未执行分区或格式化。",
                    "HYPERV_NOT_READY" => "Hyper-V 尚未就绪。请在宿主机排查：1) 进入主板 BIOS 确认开启 VT-x / AMD-V 与 SLAT 虚拟化；2) 在「启用或关闭 Windows 功能」勾选全部 Hyper-V 项并重启电脑；3) 以管理员身份重新运行 Claudome。",
                    "HYPERV_MODULE_UNAVAILABLE" => "已启用 Hyper-V，但未能加载 PowerShell Hyper-V 模块。请在宿主机打开「控制面板 → 程序 → 启用或关闭 Windows 功能」，勾选「Hyper-V 管理工具（Hyper-V Module for Windows PowerShell）」并重启后继续。",
                    "HYPERV_VMMS_MISSING" => "找不到 Hyper-V 虚拟机管理服务（vmms）。请确认宿主机系统为 Windows 11 专业版/企业版（非家庭版），并在「Windows 功能」完整安装「Hyper-V 平台」。",
                    "HYPERV_VMMS_DISABLED" => "Hyper-V 虚拟机管理服务（vmms）已被禁用。请在宿主机运行 services.msc 找到“Hyper-V 虚拟机管理”，将启动类型改为“自动”后启动该服务。",
                    "HYPERV_VMMS_STOPPED" => "Hyper-V 虚拟机管理服务（vmms）当前未运行。请在管理员 PowerShell 执行 Start-Service vmms 启动服务后重试。",
                    "HYPERV_FEATURE_NOT_FOUND" => "当前系统找不到 Windows 可选功能「Microsoft-Hyper-V-All」。请在本机打开「控制面板 → 启用或关闭 Windows 功能」核对 Hyper-V 项是否存在；若缺失，请使用微软官方 Windows 11 专业版 ISO 执行保留应用与文件的原位修复安装。",
                    "HYPERV_FEATURE_QUERY_FAILED" => "查询本机 Hyper-V 可选功能状态失败。请确认已通过管理员授权、DISM 服务未被安全软件拦截，并查看 C:\\Windows\\Logs\\DISM\\dism.log。",
                    "GUEST_SHUTDOWN_PENDING" => "尚未确认 Windows 已关机，请检查来宾状态和正在关闭的应用。",
                    "BOUNDARY_NICS" => "Hyper-V 仍存在普通虚拟网卡，请正常关机后继续，由程序核对专用通道。",
                    "BOUNDARY_SERVICE" => "Hyper-V 专用通道注册与当前任务不符，未开放联网。",
                    "BOUNDARY_METADATA" => "Hyper-V 数据交换服务禁用状态无法确认，未开放联网。",
                    "HYPERV_CONSOLE_POLICY" => "Hyper-V 基本会话保护发生变化，当前通道保持关闭。",
                    "WINDOWS_MEDIA_UNSUPPORTED" => "所选 Windows 镜像不支持此安装流程，请重新核对镜像版本。",
                    "WINDOWS_IMAGE_APPLY_FAILED" => "系统映像写入未完成，保留原磁盘与安装检查点，请查看原任务后继续。",
                    "WINDOWS_BOOT_FILES_FAILED" => "Windows 启动文件写入未完成，保留原磁盘，请查看原任务后继续。",
                    "GUEST_COMMAND_FAILED" => "来宾命令未完成，请查看来宾中的管理员提示和软件状态。",
                    "GUEST_BRIDGE_20" => "来宾网络组件的管理员确认已取消，请重试并确认本次授权。",
                    "GUEST_BRIDGE_21" => "来宾网络组件安装前校验或暂存失败，请检查组件文件和来宾磁盘空间。",
                    "GUEST_BRIDGE_22" => "来宾网络组件旧进程未能正常结束。",
                    "GUEST_BRIDGE_23" => "来宾网络组件文件切换失败，请检查文件占用。",
                    "GUEST_BRIDGE_24" => "来宾网络组件计划任务注册失败。",
                    "GUEST_BRIDGE_25" => "来宾网络组件计划任务启动失败。",
                    "GUEST_BRIDGE_26" => "来宾网络组件启动后未完成与宿主机的握手。",
                    "GUEST_BRIDGE_27" => "来宾网络组件未能自动恢复，已保留原组件文件备份。",
                    "GUEST_BRIDGE_28" => "另一轮来宾网络组件安装仍在进行，请等待结束后重试。",
                    "GUEST_BRIDGE_29" => "来宾网络组件文件未通过 SHA-256 核验，请重新传送该组件。",
                    "GUEST_BRIDGE_30" => "来宾网络组件的任务或虚拟机身份未通过校验。",
                    "GUEST_BRIDGE_31" => "来宾网络组件提权启动失败，请核对原来宾账号权限。",
                    "GUEST_COPY_INVALID" => "来宾资源传输清单不完整。",
                    "GUEST_COPY_SOURCE" => "宿主机上的传送源文件已不存在，请重新下载并核验后重试。",
                    "GUEST_COPY_DIRECTORY" => "来宾资源目录不存在，请核对来宾账号和初始化状态。",
                    "GUEST_COPY_DISK_FULL" => "来宾磁盘空间不足，旧文件已保留。",
                    "GUEST_COPY_HASH" => "收到的来宾资源未通过大小或 SHA-256 核验，旧文件已保留。",
                    "HYPERV_STEP_FAILED" when operation == "windows" => "请核对客户机同一时间的 Hyper-V 或 DISM 日志，原任务已保留。",
                    "HYPERV_STEP_FAILED" => FallbackOperationDetail(operation),
                    _ => FallbackOperationDetail(operation)
                };
                if (operation == "windows") detail = CommandFailure.HyperVWindowsStage(result.RootElement) + detail;
                if (code == "VM_TPM_ENABLE_FAILED" && result.RootElement.TryGetProperty("tpmErrorHResult", out var tpmResult) &&
                    tpmResult.TryGetInt32(out var tpmNativeCode))
                    detail += $" TPM 诊断：0x{tpmNativeCode:X8}。";
                if (IsPendingGuestCopySession(operation, code, result.RootElement))
                    throw new GuestCopySessionPendingException();
                if ((operation is "copy-to" or "copy-from") &&
                    result.RootElement.TryGetProperty("copyErrorCategory", out var copyCategory) &&
                    copyCategory.GetString() is { Length: > 0 and <= 32 } category &&
                    category.All(char.IsAsciiLetter) &&
                    result.RootElement.TryGetProperty("copyErrorHResult", out var copyHResult) &&
                    copyHResult.TryGetInt32(out var nativeCode))
                {
                    var phase = result.RootElement.TryGetProperty("copyErrorStage", out var copyStage) ? copyStage.GetString() switch
                    {
                        "session" => "建立来宾会话",
                        "source" => "核对宿主源文件",
                        "destination" => "核对目标目录或可用空间",
                        "verify" => "核验并保存来宾文件",
                        _ => "传送文件"
                    } : "传送文件";
                    detail = $"在「{phase}」未完成。{detail} 诊断：{category} / 0x{nativeCode:X8}。";
                }
                else if (code is "HYPERV_STEP_FAILED" or "HYPERV_FEATURE_NOT_FOUND" or "HYPERV_FEATURE_QUERY_FAILED")
                {
                    detail += FormatSafeHyperVDiagnostic(result.RootElement);
                }
                throw new SetupException(CommandFailure.HyperV(operation, code, detail));
            }
            return result.RootElement.GetProperty("value").GetString() ?? "";
    }
    internal static bool IsPendingGuestCopySession(string operation, string? code, JsonElement response) =>
        operation is "copy-to" or "sync-validation-bundle" or "guest" && code == "HYPERV_STEP_FAILED" &&
        response.TryGetProperty("copyErrorStage", out var stage) && stage.ValueKind == JsonValueKind.String && stage.ValueEquals("session") &&
        response.TryGetProperty("copyErrorCategory", out var category) && category.ValueKind == JsonValueKind.String && category.ValueEquals("OpenError") &&
        response.TryGetProperty("copyErrorHResult", out var error) && error.ValueKind == JsonValueKind.Number &&
        error.TryGetInt32(out var hresult) && hresult is unchecked((int)0x80004005) or unchecked((int)0x80131501);

    internal static string FallbackOperationDetail(string operation) => operation switch
    {
        "init" or "prepare" => "宿主机检查或启用 Hyper-V 功能未完成。请核对：1) 本机系统为完整 Windows 11 专业版/企业版且硬件虚拟化已开启；2) 已通过管理员确认且未被安全软件拦截；3) 若下方附带错误码，请据此排查系统功能或 DISM 日志。",
        "ensure" or "windows-install-state" => "在宿主机创建虚拟机或核对系统盘检查点时未完成。请检查目标工作区目录权限、剩余空间及 Hyper-V 虚拟机管理服务（vmms）状态。",
        "configure" => "在配置虚拟机的 CPU、静态内存、安全启动或虚拟 TPM 时未完成。请确认虚拟机处于关机状态、可用内存充足，并检查 Hyper-V-VMMS 管理日志。",
        "open" or "running" or "shutdown" => "在读取、启动或关闭虚拟机状态时未完成。请在宿主机确认 Hyper-V 虚拟机管理服务（vmms）和虚拟机当前状态后继续。",
        "boundary-prepare" or "boundary-verify" or "boundary-offline" => "在配置或核验 Hyper-V 受控总线边界时未完成。请核对宿主机管理员权限及 Hyper-V 服务状态。",
        "set-clipboard" or "clipboard-status" or "console-restore" => "在读写宿主机 Hyper-V 会话或剪贴板设置时未完成。请确认管理员权限与虚拟机状态后重试。",
        "disk-expansion-inspect" or "disk-expansion-apply" => "系统盘扩容未完成回读确认，请重开扩容窗口核对实际状态，不要手动再次叠加空间。",
        "windows" => "在写入 Windows 系统盘或配置启动引导时未完成。请核对目标盘剩余空间、ISO 完整性与宿主机 DISM 日志，原任务已保留。",
        "guest" or "ready" or "repair-guest-session" or "copy-to" or "copy-from" or "file-exists" => "在虚拟机内执行命令或传输资源时未完成。请查看来宾中的管理员提示、Windows 登录状态与磁盘空间后再继续。",
        _ => "该 Hyper-V 管理操作未完成。请核对宿主机管理员权限、vmms 服务与当前任务状态后继续。"
    };

    internal static string FormatSafeHyperVDiagnostic(JsonElement report)
    {
        var parts = new List<string>();
        if (report.TryGetProperty("errorSubstage", out var substageEl) && substageEl.ValueKind == JsonValueKind.String)
        {
            var label = CommandFailure.HyperVSubstageLabel(substageEl.GetString());
            if (!string.IsNullOrEmpty(label)) parts.Add($"子步骤「{label}」");
        }
        if (report.TryGetProperty("errorCategory", out var catEl) && catEl.ValueKind == JsonValueKind.String &&
            catEl.GetString() is { Length: > 0 and <= 32 } cat && cat.All(char.IsAsciiLetter))
        {
            parts.Add(cat);
        }
        if (report.TryGetProperty("errorHResult", out var hrEl) && hrEl.ValueKind == JsonValueKind.Number && hrEl.TryGetInt32(out var hr))
        {
            parts.Add($"0x{unchecked((uint)hr):X8}");
        }
        if (report.TryGetProperty("errorNativeCode", out var nativeEl) && nativeEl.ValueKind == JsonValueKind.Number && nativeEl.TryGetInt32(out var native))
        {
            parts.Add($"退出码 {native}");
        }
        return parts.Count > 0 ? " 诊断：" + string.Join(" · ", parts) + "。" : "";
    }

    public Task Prepare(SetupOptions options, CancellationToken token) =>
        Call(options, "prepare", new { userSid = Machine.CurrentUserSid }, token);
    public async Task<string> EnsureMachine(SessionState state, CancellationToken token)
    {
        var intentPath = Paths.Under(state.Options.Private, "pending-hyperv-create.json");
        if (string.IsNullOrEmpty(state.VmId))
        {
            Directory.CreateDirectory(state.Options.Private);
            JsonFile.Write(intentPath, new
            {
                schema = 1,
                vmName = state.Options.VmName,
                workspaceId = state.Options.WorkspaceId,
                machinePath = state.Options.VmDirectory,
                createdUtc = DateTime.UtcNow
            });
        }
        state.VmId = await Call(state.Options, "ensure",
            new { vmId = state.VmId, videoLimitWidth = state.Options.HyperVVideoLimitWidth }, token);
        state.Save();
        if (File.Exists(intentPath)) try { File.Delete(intentPath); } catch { }
        return state.VmId;
    }

    internal Task<DiskExpansionPreview> InspectDiskExpansion(SessionState target, string? guestPassword, CancellationToken token) =>
        DiskExpansionCall<DiskExpansionPreview>(target, "disk-expansion-inspect",
            new { vmId = target.VmId, password = string.IsNullOrEmpty(guestPassword) ? null : guestPassword }, token);

    internal async Task<DiskExpansionResult> ExpandDisk(SessionState target, string password, DiskExpansionPreview preview,
        long targetBytes, string backupPath, CancellationToken token, bool autoBackup = false, string backupDirectory = "",
        Action<string, int?>? onProgress = null)
    {
        diskExpansionProgress = onProgress;
        try
        {
            return await DiskExpansionCall<DiskExpansionResult>(target, "disk-expansion-apply", new
            {
                vmId = target.VmId, password, preview.FromBytes, targetBytes, preview.DiskId, preview.DiskPath,
                preview.LeaveOff, initialState = preview.State, backupPath, autoBackup, backupDirectory
            }, token);
        }
        finally { diskExpansionProgress = null; }
    }

    internal Task<DiskExpansionDeleteBackupResult> DeleteDiskExpansionBackup(SessionState target, DiskExpansionBackupCleanupRequest request, CancellationToken token) =>
        DiskExpansionCall<DiskExpansionDeleteBackupResult>(target, "disk-expansion-delete-backup",
            new
            {
                vmId = target.VmId,
                backupPath = request.BackupPath,
                expectedRecordId = request.ExpectedRecordId,
                expectedDiskId = request.ExpectedDiskId,
                expectedFrom = request.ExpectedFrom,
                expectedTo = request.ExpectedTo,
                expectedCompletedUtc = request.ExpectedCompletedUtc,
                expectedFsVolumeSerial = request.ExpectedFsVolumeSerial,
                expectedFsFileId = request.ExpectedFsFileId,
                expectedHeaderSha256 = request.ExpectedHeaderSha256
            }, token);

    internal Task<HyperVResourcesSnapshot> InspectHyperVResources(SessionState target, CancellationToken token) =>
        DiskExpansionCall<HyperVResourcesSnapshot>(target, "hyperv-resources-inspect",
            new { vmId = target.VmId }, token);

    internal Task<HyperVResourcesApplyResult> ApplyHyperVResources(SessionState target, int cpuCount, int memoryMb, CancellationToken token) =>
        DiskExpansionCall<HyperVResourcesApplyResult>(target, "hyperv-resources-apply",
            new { vmId = target.VmId, cpuCount, memoryMb }, token);

    private async Task<T> DiskExpansionCall<T>(SessionState target, string operation, object data, CancellationToken token)
    {
        if (!ProductProfile.IsHyperVStandalone || !target.SetupFinished || target.Options.PlatformId != "hyperv" ||
            !Guid.TryParse(target.VmId, out var id) || id == Guid.Empty)
            throw new SetupException("仅限已完成的 Claudome Hyper-V 专线任务。");
        return JsonSerializer.Deserialize<T>(await Call(target.Options, operation, data, token), JsonFile.Format)
            ?? throw new SetupException("缺少系统盘扩容回读结果。");
    }

    private object Context(SessionState s, Secrets? secrets = null) => new { vmId = s.VmId, password = secrets?.VmPassword };
    public Task Configure(SessionState s, CancellationToken token) => Call(s.Options, "configure", Context(s), token);
    public Task PrepareBoundary(SessionState s, BridgeSpec spec, CancellationToken token)
    {
        var clipServiceId = ClipboardProtocol.DeriveServiceId(Guid.Parse(spec.ServiceId)).ToString("D");
        return Call(s.Options, "boundary-prepare", new { vmId = s.VmId, serviceId = spec.ServiceId, clipboardServiceId = clipServiceId, workspaceId = spec.WorkspaceId }, token);
    }
    public Task VerifyBoundary(SessionState s, BridgeSpec spec, CancellationToken token)
    {
        verifier ??= new HyperV(this);
        var clipServiceId = ClipboardProtocol.DeriveServiceId(Guid.Parse(spec.ServiceId)).ToString("D");
        return verifier.Call(s.Options, "boundary-verify", new { vmId = s.VmId, serviceId = spec.ServiceId, clipboardServiceId = clipServiceId, workspaceId = spec.WorkspaceId }, token);
    }
    internal async Task WarmVerifierAsync(SetupOptions options, CancellationToken token)
    {
        verifier ??= new HyperV(this);
        await verifier.Connect(options, token);
    }
    public Task VerifyOffline(SessionState s, CancellationToken token) => Call(s.Options,"boundary-offline",Context(s),token);
    public Task<string> RestoreConsole(SessionState s,CancellationToken token)=>Call(s.Options,"console-restore",Context(s),token);
    internal sealed record HyperVClipboardHostStatus(bool HostEnhanced, bool HvSocket, bool Valid = false);

    internal static HyperVClipboardHostStatus ParseClipboardHostStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(false, false);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(false, false);
            if (!root.TryGetProperty("hostEnhanced", out var hostEnhanced) ||
                !root.TryGetProperty("hvSocket", out var hvSocket) ||
                hostEnhanced.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                hvSocket.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new(false, false);
            return new(hostEnhanced.GetBoolean(), hvSocket.GetBoolean(), Valid: true);
        }
        catch (JsonException)
        {
            return new(false, false);
        }
    }

    internal async Task<HyperVClipboardHostStatus> SetEnhancedSessionClipboard(SessionState s, bool enabled, CancellationToken token) =>
        ParseClipboardHostStatus(await Call(s.Options, "set-clipboard", new { vmId = s.VmId, enabled }, token));

    internal sealed record HyperVAudioHostStatus(
        bool HostEnhanced,
        bool HvSocket,
        bool GuestApplied,
        bool AudioPlayback,
        bool Microphone,
        bool Valid = false,
        string GuestError = "")
    {
        internal bool IsOnlineVerified(bool expectedAudio, bool expectedMic) =>
            Valid &&
            GuestApplied &&
            AudioPlayback == expectedAudio &&
            Microphone == expectedMic &&
            (!(expectedAudio || expectedMic) || (HostEnhanced && HvSocket));
    }

    internal static HyperVAudioHostStatus ParseAudioHostStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(false, false, false, false, false);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(false, false, false, false, false);
            var hostEnhanced = root.TryGetProperty("hostEnhanced", out var he) && he.ValueKind == JsonValueKind.True;
            var hvSocket = root.TryGetProperty("hvSocket", out var hv) && hv.ValueKind == JsonValueKind.True;
            var guestApplied = root.TryGetProperty("guestApplied", out var ga) && ga.ValueKind == JsonValueKind.True;
            var audio = root.TryGetProperty("audioPlayback", out var ap) && ap.ValueKind == JsonValueKind.True;
            var mic = root.TryGetProperty("microphone", out var mc) && mc.ValueKind == JsonValueKind.True;
            var guestError = root.TryGetProperty("guestError", out var ge) && ge.ValueKind == JsonValueKind.String ? ge.GetString() ?? "" : "";
            return new(hostEnhanced, hvSocket, guestApplied, audio, mic, Valid: true, GuestError: guestError);
        }
        catch (JsonException) { return new(false, false, false, false, false); }
    }

    internal async Task<HyperVAudioHostStatus> SetAudioRedirectionPolicyAsync(SessionState s, Secrets? secrets,
        bool audioPlayback, bool microphone, bool sharedClipboard, CancellationToken token) =>
        ParseAudioHostStatus(await Call(s.Options, "set-audio-policy", new
        {
            vmId = s.VmId,
            audioPlayback,
            microphone,
            sharedClipboard,
            password = secrets?.VmPassword ?? ""
        }, token));

    internal Task<string> SetGuestAutoLogonAsync(SessionState s, Secrets secrets, bool enabled, CancellationToken token) =>
        Call(s.Options, "set-autologon", new { vmId = s.VmId, password = secrets.VmPassword, enabled }, token);

    internal async Task<HyperVClipboardHostStatus> ReadClipboardHostStatus(SessionState s, CancellationToken token) =>
        HasManagementConnection
            ? ParseClipboardHostStatus(await Call(s.Options, "clipboard-status", new { vmId = s.VmId }, token))
            : new(false, false);
    public async Task InstallWindows(SessionState s, Secrets secrets, CancellationToken token)
    {
        Machine.CheckRun(s.Options, true);
        using var initialize = new PrivateFile(s.Options.Private, Catalog.EmbeddedText("HyperVInitialize.ps1"), ".ps1");
        await Call(s.Options, "windows", new { vmId = s.VmId, password = secrets.VmPassword, pwshFile = Catalog.Resources.Single(r => r.Id == "pwsh").FileName, bootstrapScript = initialize.FileName }, token);
        await Open(s,token);
    }
    internal Task ShutdownOriginal(SessionState state, CancellationToken token) =>
        Call(state.Options, "shutdown", Context(state), token);
    public async Task<bool> IsRunning(SessionState s, CancellationToken token) => await Call(s.Options, "running", Context(s), token) == "True";
    internal Task<string> EnsureCheckpointPolicy(SessionState s, CancellationToken token) =>
        Call(s.Options, "ensure-checkpoint-policy", Context(s), token);
    internal async Task<HyperVWindowsInstallState> ProbeWindowsInstallState(SessionState s, CancellationToken token) =>
        ParseWindowsInstallState(await Call(s.Options, "windows-install-state", Context(s), token));

    internal async Task<HyperVWindowsInstallDiagnosis> DiagnoseWindowsInstallState(SessionState s, CancellationToken token)
    {
        var raw = await Call(s.Options, "windows-install-diagnose", Context(s), token);
        return ParseWindowsInstallDiagnosis(raw);
    }

    internal static HyperVWindowsInstallDiagnosis ParseWindowsInstallDiagnosis(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new(HyperVWindowsInstallState.NeedsRecovery, "empty-response", 0, false, "");
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var state = root.TryGetProperty("state", out var st) ? ParseWindowsInstallState(st.GetString() ?? "") : HyperVWindowsInstallState.NeedsRecovery;
            var reason = root.TryGetProperty("reason", out var rs) ? rs.GetString() ?? "" : "";
            var snaps = root.TryGetProperty("snapshotCount", out var sc) && sc.TryGetInt32(out var sVal) ? sVal : 0;
            var match = root.TryGetProperty("chainMatchesBase", out var cm) && cm.ValueKind == JsonValueKind.True;
            var basePath = root.TryGetProperty("baseDiskPath", out var bp) ? bp.GetString() ?? "" : "";
            return new(state, reason, snaps, match, basePath);
        }
        catch (JsonException)
        {
            return new(ParseWindowsInstallState(raw), "", 0, false, "");
        }
    }

    internal static HyperVWindowsInstallState ParseWindowsInstallState(string value) => value switch
    {
        "empty" => HyperVWindowsInstallState.Empty,
        "image-ready" => HyperVWindowsInstallState.ImageReady,
        "ready" => HyperVWindowsInstallState.Ready,
        _ => HyperVWindowsInstallState.NeedsRecovery
    };
    public async Task<bool> GuestReady(SessionState s, Secrets secrets, CancellationToken token) =>
        await ReadGuestStatus(s, secrets, token) == HyperVGuestStatus.Ready;

    internal Task<HyperVGuestStatus> ReadGuestStatus(SessionState s, Secrets secrets, CancellationToken token) =>
        ReadGuestStatus(s, secrets, token, timeoutMs: 12000, wakeWinRm: false);

    internal async Task<HyperVGuestStatus> ReadGuestStatus(SessionState s, Secrets secrets, CancellationToken token, int timeoutMs, bool wakeWinRm) =>
        ParseGuestStatus(await Call(s.Options, "ready", new
        {
            vmId = s.VmId,
            password = secrets.VmPassword,
            timeoutMs = Math.Clamp(timeoutMs, 2000, 20000),
            wakeWinRm
        }, token));

    internal async Task<string> SyncValidationBundleAsync(SessionState s, Secrets secrets,
        IReadOnlyList<(string Name, string Content, string Sha256)> scripts,
        string inputContent, string inputSha256, CancellationToken token)
    {
        var utf8 = new UTF8Encoding(false);
        var scriptPayload = scripts.Select(item => new
        {
            name = item.Name,
            sha256 = item.Sha256,
            contentBase64 = Convert.ToBase64String(utf8.GetBytes(item.Content))
        }).ToArray();
        var request = new
        {
            vmId = s.VmId,
            password = secrets.VmPassword,
            scripts = scriptPayload,
            inputBase64 = Convert.ToBase64String(utf8.GetBytes(inputContent)),
            inputSha256
        };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await Call(s.Options, "sync-validation-bundle", request, token);
            }
            catch (GuestCopySessionPendingException) when (attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), token);
            }
        }
    }

    internal async Task<HyperVGuestStatus> TryRepairGuestSession(SessionState s, Secrets secrets, CancellationToken token) =>
        ParseGuestStatus(await Call(s.Options, "repair-guest-session", new
        {
            vmId = s.VmId,
            password = secrets.VmPassword,
            bootstrap = Catalog.EmbeddedText("HyperVInitialize.ps1")
        }, token));

    internal static HyperVGuestStatus ParseGuestStatus(string value) =>
        Enum.TryParse<HyperVGuestStatus>(value, out var status) && status.ToString() == value
            ? status : HyperVGuestStatus.StatusUnavailable;

    internal static bool CanRepairGuestStatus(HyperVGuestStatus status) => status is
        HyperVGuestStatus.EndpointUnavailable or HyperVGuestStatus.FailedInitializing or
        HyperVGuestStatus.FailedPreparingBootstrap or HyperVGuestStatus.FailedPreparingRemoting or
        HyperVGuestStatus.FailedPreparingLoopback or HyperVGuestStatus.FailedVerifyingEndpoint;

    internal static string DescribeGuestStatus(HyperVGuestStatus status) => status switch
    {
        HyperVGuestStatus.Ready => "来宾 PowerShell.7 会话已就绪",
        HyperVGuestStatus.WindowsSetup => "Windows 仍在安装或首次设置",
        HyperVGuestStatus.SessionUnavailable => "等待首次登录或 PowerShell Direct 会话可用",
        HyperVGuestStatus.CredentialsRejected => "来宾 Windows 登录凭据未通过验证",
        HyperVGuestStatus.AccessDenied => "来宾拒绝建立 PowerShell Direct 会话，请核对账号权限",
        HyperVGuestStatus.BootstrapMissing => "来宾缺少任务初始化文件，请核对原虚拟机",
        HyperVGuestStatus.Initializing => "正在初始化虚拟机",
        HyperVGuestStatus.PreparingBootstrap => "正在初始化虚拟机：准备来宾管理组件",
        HyperVGuestStatus.PreparingRemoting => "正在初始化虚拟机：配置来宾本地 PowerShell 管理",
        HyperVGuestStatus.PreparingLoopback => "正在初始化虚拟机：核验来宾回环监听",
        HyperVGuestStatus.VerifyingEndpoint => "正在初始化虚拟机：核验 PowerShell.7 会话",
        HyperVGuestStatus.EndpointUnavailable => "Windows 已就绪，PowerShell.7 会话尚不可用",
        HyperVGuestStatus.FailedPreparingBootstrap => "来宾初始化失败：准备管理组件",
        HyperVGuestStatus.FailedPreparingRemoting => "来宾初始化失败：配置本地 PowerShell 管理",
        HyperVGuestStatus.FailedPreparingLoopback => "来宾初始化失败：设置或核验来宾回环监听",
        HyperVGuestStatus.FailedVerifyingEndpoint => "来宾初始化失败：PowerShell.7 命名会话核验",
        HyperVGuestStatus.FailedInitializing or HyperVGuestStatus.RepairFailed => "来宾初始化或会话修复未完成",
        _ => "暂时无法读取来宾初始化状态"
    };

    public async Task<RecoveryCleanupResult> CleanupRecovery(SessionState s, Secrets secrets, CancellationToken token) =>
        JsonSerializer.Deserialize<RecoveryCleanupResult>(await Call(s.Options, "cleanup-recovery", Context(s,secrets), token), JsonFile.Format) ?? throw new SetupException("旧盘清理结果缺失。");
    public Task CleanupWindowsMedia(SessionState s, CancellationToken token) => Call(s.Options, "cleanup", Context(s), token);
    public async Task<string> GuestRun(SessionState s, Secrets secrets, string executable, IEnumerable<string> args, CancellationToken token, int seconds = 300)
    {
        var arguments=args.ToArray(); var interactive=arguments.Any(a=>new[]{"Configure.ps1","BridgeInstall.ps1","Rollback.ps1","Validate.ps1"}.Contains(Path.GetFileName(a)));
        var request = new{vmId=s.VmId,password=secrets.VmPassword,executable,arguments,interactiveScript=interactive?Catalog.EmbeddedText("InteractiveRun.ps1"):null,seconds=Math.Clamp(seconds,30,1800)};
        for (var attempt = 1; ; attempt++)
        {
            try { return await Call(s.Options, "guest", request, token); }
            catch (GuestCopySessionPendingException) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), token);
            }
        }
    }
    internal static async Task<HyperVDisplaySyncResult?> SyncLocalFullscreenDisplayAsync(SessionState state,
        Secrets secrets, int width, int height, CancellationToken token, bool allowElevation = false)
    {
        // PowerShell Direct uses the local Hyper-V host. Restricted worker accepts only sync-display.
        await using var display = new HyperV(displayOnly: true, useCurrentDisplayToken: !allowElevation);
        return await display.ReadDisplayModeAsync(state, secrets, width, height, fullscreen: true, token);
    }

    internal static async Task<HyperVVideoLimitResult> SetLocalVideoLimitAsync(SessionState state,
        int width, int height, CancellationToken token)
    {
        await using var display = new HyperV(displayOnly: true);
        var raw = await display.Call(state.Options, "set-display-limit",
            new { vmId = state.VmId, width, height }, token);
        return JsonSerializer.Deserialize<HyperVVideoLimitResult>(raw, JsonFile.Format)
            ?? throw new SetupException("未读取到虚拟机分辨率上限。");
    }

    private async Task<HyperVDisplaySyncResult?> ReadDisplayModeAsync(SessionState state, Secrets secrets,
        int width, int height, bool fullscreen, CancellationToken token)
    {
        var raw = await Call(state.Options, "sync-display", new { vmId = state.VmId, password = secrets.VmPassword,
            width, height, fullscreen }, token);
        return JsonSerializer.Deserialize<HyperVDisplaySyncResult>(raw, JsonFile.Format);
    }

    public async Task<HyperVDisplaySyncResult?> SyncGuestDisplayMode(SessionState s, Secrets secrets, int targetWidth, int targetHeight, CancellationToken token, bool fullscreen = false)
    {
        // Always isolate display sync AND its cold-start child spawner away from the shared main management pipe.
        // In elevated mode, displayHelper spawns pwsh directly (zero UAC, zero main-pipe dependency).
        // In non-elevated mode, displayHelper spawns via the dedicated displaySpawner sidecar pipe created at main boot,
        // so even a completely hung cold-start launch-verifier NEVER aborts, blocks, or replaces the main management worker.
        HyperV helper;
        HyperV? usedSpawner = null;
        if (displayHelper is not null)
        {
            helper = displayHelper;
        }
        else if (displayConnectFixture is not null)
        {
            if (displayColdStartViaLauncher)
            {
                usedSpawner = await EnsureDisplaySpawnerAsync(s.Options, token);
                helper = new HyperV(usedSpawner, displayOnly: true, connectFixture: displayConnectFixture);
            }
            else
            {
                helper = new HyperV(displayConnectFixture, displayOnly: true);
            }
            displayHelper = helper;
        }
        else if (IsCurrentProcessElevated())
        {
            helper = new HyperV(displayOnly: true);
            displayHelper = helper;
        }
        else
        {
            usedSpawner = await EnsureDisplaySpawnerAsync(s.Options, token);
            helper = new HyperV(usedSpawner, displayOnly: true);
            displayHelper = helper;
        }

        try
        {
            return await helper.ReadDisplayModeAsync(s, secrets, targetWidth, targetHeight, fullscreen, token);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(displayHelper, helper)) displayHelper = null;
            try { await helper.DisposeAsync(); } catch { }
            // Retire a failed/timed-out spawner immediately (even if outer wait fired before inner RPC timeout)
            // so the next display sync rebuilds a clean spawner via the live main worker with zero UAC.
            if (usedSpawner is not null &&
                (usedSpawner.faultedOrAborted || ex is not OperationCanceledException || !token.IsCancellationRequested))
            {
                if (ReferenceEquals(displaySpawner, usedSpawner)) displaySpawner = null;
                try { await usedSpawner.DisposeAsync(); } catch { }
            }
            throw;
        }
    }
    public async Task<bool> GuestFileExists(SessionState s, Secrets secrets, string file, CancellationToken token)
    {
        var value = await Call(s.Options, "file-exists", new { vmId = s.VmId, password = secrets.VmPassword, file }, token);
        return bool.TryParse(value, out var exists) ? exists : throw new SetupException("未取得来宾文件核对结果。");
    }
    internal sealed record GpuSharingStatus(
        bool Supported,
        string Model,
        string Mode,
        bool Running,
        int? ProblemCode,
        string ReasonCode = "",
        string ReasonDetail = "",
        bool CommandAvailable = true,
        int EnumeratedCount = 0,
        int EligibleCount = 0);

    internal Task<GpuSharingStatus> ReadGpuSharingStatus(SessionState target, Secrets? credentials, CancellationToken token) =>
        RequestGpuSharing(target, "gpu-status", credentials, token);

    internal Task<GpuSharingStatus> ChangeGpuSharing(SessionState target, bool enable, Secrets? credentials) =>
        RequestGpuSharing(target, enable ? "gpu-enable" : "gpu-disable", credentials, CancellationToken.None);

    internal Task<GpuSharingStatus> RepairGpuSharing(SessionState target, Secrets credentials) =>
        RequestGpuSharing(target, "gpu-repair", credentials, CancellationToken.None);

    internal Task<string> RepairGpuLoginDisplay(SessionState target, Secrets credentials, CancellationToken token) =>
        Call(target.Options, "gpu-login-display", Context(target, credentials), token);

    internal static async Task<string> RepairGpuLoginDisplayWithCurrentToken(SessionState target, Secrets credentials, CancellationToken token)
    {
        await using var display = new HyperV(displayOnly: true, useCurrentDisplayToken: true);
        return await display.RepairGpuLoginDisplay(target, credentials, token);
    }

    private async Task<GpuSharingStatus> RequestGpuSharing(SessionState target, string operation, Secrets? credentials, CancellationToken token) =>
        JsonSerializer.Deserialize<GpuSharingStatus>(await Call(target.Options, operation, Context(target, credentials), token), JsonFile.Format)
        ?? throw new SetupException("未取得共享 GPU 状态。");

    internal Task RegisterSharedDriveService(SessionState s,Guid service,CancellationToken token) =>
        Call(s.Options,"shared-drive-register",new {vmId=s.VmId,serviceId=service.ToString("D")},token);
    internal Task PrepareSharedDriveDirectory(SessionState s, Secrets credentials, CancellationToken token) =>
        Call(s.Options, "shared-drive-prepare-dir", Context(s, credentials), token);
    public async Task CopyTo(SessionState s, Secrets secrets, string local, string destination, CancellationToken token)
    {
        var request = new { vmId = s.VmId, password = secrets.VmPassword, source = local, destination };
        // Only retry an error that occurred before the guest session or file transfer started.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Call(s.Options, "copy-to", request, token);
                return;
            }
            catch (GuestCopySessionPendingException) when (attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), token);
            }
        }
    }
    internal Task CopyVerifiedResource(SessionState s, Secrets secrets, string local, string destination, Resource resource, CancellationToken token) =>
        Call(s.Options, "copy-to", new { vmId = s.VmId, password = secrets.VmPassword, source = local, destination, sha256 = resource.Sha256, size = resource.Size }, token);
    public Task CopyFrom(SessionState s, Secrets secrets, string guest, string destination, CancellationToken token) => Call(s.Options, "copy-from", new { vmId = s.VmId, password = secrets.VmPassword, source = guest, destination }, token);
    internal static ProcessStartInfo BuildVmConnectStartInfo(string vmName, bool hasConsoleAccess)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "vmconnect.exe"))
        {
            UseShellExecute = true
        };
        if (!hasConsoleAccess)
            start.Verb = "runas";
        start.ArgumentList.Add("localhost");
        start.ArgumentList.Add(vmName);
        return start;
    }

    internal async Task EnsureRunning(SessionState s, CancellationToken token)
    {
        if (await IsRunning(s, token)) return;
        Machine.CheckVmStart(s.Options);
        await Call(s.Options, "open", Context(s), token);
    }

    public async Task Open(SessionState s, CancellationToken token)
    {
        await EnsureRunning(s, token);
        var start = BuildVmConnectStartInfo(s.Options.VmName, Machine.HasHyperVConsoleAccess);
        try
        {
            using var window = Process.Start(start) ?? throw new SetupException("未打开 Hyper-V 虚拟机连接窗口。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new SetupException("已取消管理员授权，未能打开 Hyper-V 虚拟机连接窗口。当前普通账号尚未生效 Hyper-V Administrators 权限，请点击「以管理员身份重启」或在同意授权后继续。");
        }
        await PlatformConsole.Confirm(start.FileName,s.Options.VmName,()=>IsRunning(s,token),token);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { disposeCts.Cancel(); } catch { }
        var totalSw = Stopwatch.StartNew();
        try
        {
            if (displayHelper is not null)
            {
                await displayHelper.DisposeAsync();
                displayHelper = null;
                disposeTrace.Add($"display-helper:{totalSw.ElapsedMilliseconds}ms");
            }
            if (displaySpawner is not null)
            {
                await displaySpawner.DisposeAsync();
                displaySpawner = null;
                disposeTrace.Add($"display-spawner:{totalSw.ElapsedMilliseconds}ms");
            }
            if (recoveryChannel is not null)
            {
                await recoveryChannel.DisposeAsync();
                recoveryChannel = null;
                disposeTrace.Add($"recovery-channel:{totalSw.ElapsedMilliseconds}ms");
            }
            if (verifier is not null)
            {
                await verifier.DisposeAsync();
                verifier = null;
                disposeTrace.Add($"verifier:{totalSw.ElapsedMilliseconds}ms");
            }
            var canSendExit = !faultedOrAborted && serial.CurrentCount > 0 &&
                pipe is { CanWrite: true } && (pipe is not NamedPipeServerStream nps || nps.IsConnected) &&
                writer is not null && worker is not { HasExited: true };
            if (canSendExit && writer is { } activeWriter)
            {
                var exitSw = Stopwatch.StartNew();
                try
                {
                    await activeWriter.WriteLineAsync("{\"operation\":\"exit\"}").WaitAsync(TimeSpan.FromMilliseconds(400));
                    await activeWriter.FlushAsync().WaitAsync(TimeSpan.FromMilliseconds(400));
                    disposeTrace.Add($"exit-sent:{exitSw.ElapsedMilliseconds}ms");
                }
                catch
                {
                    faultedOrAborted = true;
                    disposeTrace.Add($"exit-aborted:{exitSw.ElapsedMilliseconds}ms");
                }
            }
            else
            {
                disposeTrace.Add($"exit-skipped(faulted={faultedOrAborted},busy={serial.CurrentCount == 0})");
            }

            var pipeSw = Stopwatch.StartNew();
            AbortPipeUnsafely();
            disposeTrace.Add($"pipe-closed:{pipeSw.ElapsedMilliseconds}ms");

            if (worker is { } activeWorker)
            {
                var waitSw = Stopwatch.StartNew();
                var waitMs = canSendExit && !faultedOrAborted ? 2500 : 400;
                using var timeout = new CancellationTokenSource(waitMs);
                try { await activeWorker.WaitForExitAsync(timeout.Token); } catch { }
                disposeTrace.Add($"wait-worker:{waitSw.ElapsedMilliseconds}ms(exited={activeWorker.HasExited})");
                if (!activeWorker.HasExited)
                {
                    try
                    {
                        activeWorker.Kill(entireProcessTree: true);
                        disposeTrace.Add("worker-killed");
                    }
                    catch (Exception ex)
                    {
                        disposeTrace.Add($"worker-kill-skipped:0x{unchecked((uint)ex.HResult):X8}");
                    }
                }
                activeWorker.Dispose();
                worker = null;
            }
            workerFile?.Dispose();
            workerFile = null;
        }
        finally
        {
            disposeTrace.Add($"total:{totalSw.ElapsedMilliseconds}ms");
        }
    }
}
