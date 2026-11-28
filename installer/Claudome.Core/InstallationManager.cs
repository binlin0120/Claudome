using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeSetup;

public enum InstallationCandidateKind
{
    Unknown,
    HyperVStandalone,
    LegacyMultiPlatform,
    UnrelatedExecutable
}

public enum InstallerActionKind
{
    FreshInstall,
    UpgradeExisting,
    SameVersionMaintenance,
    NewerAlreadyInstalled,
    LegacyMigrationRequired,
    HostIneligible
}

public sealed record InstallationRecord
{
    public string ProductId { get; set; } = InstallationManager.HyperVProductId;
    public string Channel { get; set; } = "hyperv";
    public string DisplayName { get; set; } = "Claudome";
    public string InstallDirectory { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string Version { get; set; } = "";
    public string ExeSha256 { get; set; } = "";
    public Dictionary<string, string> OwnedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string StartMenuShortcutPath { get; set; } = "";
    public string DesktopShortcutPath { get; set; } = "";
    public DateTime InstalledUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed record DiscoveredInstallation(
    string DirectoryPath,
    string ExePath,
    InstallationCandidateKind Kind,
    string ProductName,
    string Version,
    string ExeSha256,
    string DiscoverySource,
    bool IsRegistered,
    bool IsMixedWithWorkspaceData);

public sealed record DiscoveryReport(
    List<DiscoveredInstallation> Candidates,
    bool HasStaleRegistration,
    string? StaleRegisteredDirectory,
    InstallationRecord? ExistingRecord);

public sealed record EmbeddedPayloadMetadata(
    string Version,
    string Channel,
    string ProductName,
    string ZipName,
    string ZipSha256,
    string ExeSha256,
    string[] ReleaseFiles);

public sealed record InstallOperationOptions(
    string TargetDirectory,
    bool CreateStartMenuShortcut = true,
    bool CreateDesktopShortcut = false,
    bool IsRepair = false,
    bool AdoptExistingZip = false,
    bool WriteWindowsRegistry = true,
    string? RecordPathOverride = null,
    string? UninstallSubKeyOverride = null,
    string? StartMenuDirectoryOverride = null,
    string? DesktopDirectoryOverride = null,
    IReadOnlyList<string>? KnownWorkspaceRoots = null,
    MigrationHostCheck? HostCheckOverride = null,
    Func<string, (string ProductName, string Version)>? BinaryIdentityReader = null,
    Func<string, Task>? FaultInjectionBeforeFileCommit = null,
    Func<Task>? FaultInjectionBeforeFinalize = null);

public sealed record InstallOperationResult(
    bool Succeeded,
    bool RolledBack,
    string TargetDirectory,
    string ExePath,
    string InstalledVersion,
    string ExeSha256,
    string PreviousVersion,
    bool PathChangedFromPrevious,
    string StartMenuShortcutPath,
    string DesktopShortcutPath,
    InstallationRecord Record,
    string Summary);

public sealed record UninstallOperationResult(
    bool Succeeded,
    string InstallDirectory,
    List<string> RemovedFiles,
    List<string> RemovedShortcuts,
    bool DeferredSelfExeCleanup,
    string? DeferredCleanupScriptPath,
    bool DirectoryRemovedBecauseEmpty,
    bool PreservedNonOwnedData,
    string Summary);

public sealed class AppDirectoryMutationLock : IDisposable
{
    private readonly Mutex? mutex;
    private readonly FileStream? lockFile;
    private readonly string lockFilePath;
    private bool disposed;

    internal AppDirectoryMutationLock(Mutex? mutex, FileStream? lockFile, string lockFilePath)
    {
        this.mutex = mutex;
        this.lockFile = lockFile;
        this.lockFilePath = lockFilePath;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { lockFile?.Dispose(); } catch { }
        try { if (File.Exists(lockFilePath)) File.Delete(lockFilePath); } catch { }
        if (mutex is not null)
        {
            try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Dispose(); } catch { }
        }
    }
}

public static class InstallationManager
{
    public const string HyperVProductId = "ClaudomeHyperVSetup";
    public const string DisplayName = "Claudome";
    public const string HyperVProductName = "Claudome Hyper-V";
    public const string LegacyProductName = "Claudome";
    public const string DefaultUninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudomeHyperVSetup";
    public const string InstallRecordFileName = "install-record.json";
    public const string LocationCluesFileName = "app-location-clues.json";
    public const string DirectoryMutationLockFileName = "claudome-install-update.lock";

    public static string DefaultInstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Claudome");

    public static string DefaultHyperVAppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudomeHyperVSetup");

    public static string DefaultInstallRecordPath =>
        Path.Combine(DefaultHyperVAppDataDir, InstallRecordFileName);

    public static string DefaultLocationCluesPath =>
        Path.Combine(DefaultHyperVAppDataDir, LocationCluesFileName);

    public static string DefaultStartMenuDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Claudome");

    public static string DefaultDesktopDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static string NormalizeDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        return Path.GetFullPath(path.Trim()).TrimEnd('\\');
    }

    public static string ComputeDirectoryMutexName(string directory)
    {
        var norm = NormalizeDir(directory).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..16];
        return $"Local\\ClaudomeAppDir-{hash}";
    }

    public static AppDirectoryMutationLock AcquireDirectoryMutationLock(string targetDirectory, TimeSpan? timeout = null)
    {
        var norm = NormalizeDir(targetDirectory);
        var mutexName = ComputeDirectoryMutexName(norm);
        Mutex? mtx = null;
        var acquired = false;
        try
        {
            mtx = new Mutex(false, mutexName);
            try { acquired = mtx.WaitOne(timeout ?? TimeSpan.Zero); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new SetupException($"程序目录 {norm} 正在执行安装、在线更新或旧版迁移，请等待当前操作完成后再试。");

            FileStream? fs = null;
            var lockFilePath = Path.Combine(norm, DirectoryMutationLockFileName);
            if (Directory.Exists(norm))
            {
                try
                {
                    fs = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var stamp = Encoding.UTF8.GetBytes($"{Environment.ProcessId}|{DateTime.UtcNow:O}");
                    fs.SetLength(0);
                    fs.Write(stamp);
                    fs.Flush();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new SetupException($"程序目录 {norm} 正被另一项安装、更新或迁移锁定（{ex.Message}），请稍后重试。");
                }
            }
            return new AppDirectoryMutationLock(mtx, fs, lockFilePath);
        }
        catch
        {
            if (acquired && mtx is not null) { try { mtx.ReleaseMutex(); } catch { } }
            mtx?.Dispose();
            throw;
        }
    }

    public static bool IsDirectoryBusyBySetupOrMigration(string appDir, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(appDir) || !Directory.Exists(appDir)) return false;
        var norm = NormalizeDir(appDir);

        // 1. Check named cross-process mutex without holding it.
        try
        {
            using var probe = new Mutex(false, ComputeDirectoryMutexName(norm));
            var got = false;
            try { got = probe.WaitOne(0); }
            catch (AbandonedMutexException) { got = true; }
            if (!got)
            {
                reason = "当前目录正在运行安装器或维护任务，请等待其结束后再执行在线更新。";
                return true;
            }
            try { probe.ReleaseMutex(); } catch { }
        }
        catch { }

        // 2. Check active install/update lock file or migration lock/tx.
        var setupLock = Path.Combine(norm, DirectoryMutationLockFileName);
        if (File.Exists(setupLock))
        {
            try { using var fs = new FileStream(setupLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch
            {
                reason = "安装器正在维护当前程序目录，请等待安装器完成后再试。";
                return true;
            }
        }
        var migLock = Path.Combine(norm, LegacyMigration.MigrationLockFileName);
        if (File.Exists(migLock))
        {
            try { using var fs = new FileStream(migLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch
            {
                reason = "当前目录正在执行旧版迁移，请等待迁移完成后再试。";
                return true;
            }
        }
        if (File.Exists(Path.Combine(norm, LegacyMigration.MigrationTransactionFileName)))
        {
            reason = "当前目录存在未完成的旧版迁移事务，请先完成或回退迁移后再试。";
            return true;
        }
        return false;
    }

    public static void RecordStartupClue(string appDirectory, string? cluesPath = null)
    {
        if (string.IsNullOrWhiteSpace(appDirectory)) return;
        try
        {
            var norm = NormalizeDir(appDirectory);
            if (!File.Exists(Path.Combine(norm, "Claudome.exe"))) return;
            var path = cluesPath ?? DefaultLocationCluesPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var list = LoadLocationClues(path);
            list.RemoveAll(p => string.Equals(NormalizeDir(p), norm, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, norm);
            if (list.Count > 12) list = list.Take(12).ToList();
            JsonFile.Write(path, list);
        }
        catch { }
    }

    public static List<string> LoadLocationClues(string? cluesPath = null)
    {
        var path = cluesPath ?? DefaultLocationCluesPath;
        try
        {
            if (!File.Exists(path) || StorageCleanupService.IsReparsePointPath(path)) return [];
            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), JsonFile.Format) ?? [];
        }
        catch { return []; }
    }

    public static InstallationRecord? LoadInstallRecord(string? recordPath = null)
    {
        var path = recordPath ?? DefaultInstallRecordPath;
        try
        {
            if (!File.Exists(path) || StorageCleanupService.IsReparsePointPath(path)) return null;
            return JsonSerializer.Deserialize<InstallationRecord>(File.ReadAllText(path), JsonFile.Format);
        }
        catch { return null; }
    }

    public static void SaveInstallRecord(InstallationRecord record, string? recordPath = null)
    {
        var path = recordPath ?? DefaultInstallRecordPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFile.Write(path, record);
    }

    public static (string ProductName, string Version) ReadPeIdentity(string exePath, Func<string, (string ProductName, string Version)>? overrideReader = null)
    {
        if (overrideReader is not null) return overrideReader(exePath);
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            var product = (info.ProductName ?? "").Trim();
            var rawVer = !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion ?? "";
            var plusIdx = rawVer.IndexOf('+');
            if (plusIdx > 0) rawVer = rawVer[..plusIdx];
            var dashIdx = rawVer.IndexOf('-');
            if (dashIdx > 0) rawVer = rawVer[..dashIdx];
            if (SelfUpdater.TryParseVersion(rawVer, out var parsed))
                rawVer = parsed.Build >= 0 ? $"{parsed.Major}.{parsed.Minor}.{parsed.Build}" : $"{parsed.Major}.{parsed.Minor}.0";
            return (product, rawVer.Trim());
        }
        catch
        {
            return ("", "");
        }
    }

    public static DiscoveredInstallation? InspectCandidateDirectory(
        string dirOrExePath,
        string discoverySource,
        bool isRegistered = false,
        Func<string, (string ProductName, string Version)>? binaryIdentityReader = null)
    {
        if (string.IsNullOrWhiteSpace(dirOrExePath)) return null;
        string dir;
        string exePath;
        try
        {
            var full = Path.GetFullPath(dirOrExePath.Trim());
            if (File.Exists(full) && Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                exePath = full;
                dir = NormalizeDir(Path.GetDirectoryName(full)!);
            }
            else if (Directory.Exists(full))
            {
                dir = NormalizeDir(full);
                exePath = Path.Combine(dir, "Claudome.exe");
            }
            else
            {
                return null;
            }
        }
        catch { return null; }

        if (!File.Exists(exePath) || StorageCleanupService.IsReparsePointPath(exePath))
            return null;

        var (product, version) = ReadPeIdentity(exePath, binaryIdentityReader);
        var sha = StorageCleanupService.ComputeFileSha256Safe(exePath);
        var kind = product switch
        {
            HyperVProductName => InstallationCandidateKind.HyperVStandalone,
            LegacyProductName => InstallationCandidateKind.LegacyMultiPlatform,
            _ => InstallationCandidateKind.UnrelatedExecutable
        };
        var mixed = File.Exists(Path.Combine(dir, "setup-state.json")) || Directory.Exists(Path.Combine(dir, "machines"));
        return new DiscoveredInstallation(dir, exePath, kind, product, version, sha, discoverySource, isRegistered, mixed);
    }

    public static DiscoveryReport DiscoverInstallations(
        string? recordPath = null,
        string? cluesPath = null,
        IEnumerable<string>? extraCandidateDirs = null,
        bool scanRunningProcesses = true,
        bool scanShortcuts = true,
        Func<string, (string ProductName, string Version)>? binaryIdentityReader = null)
    {
        var results = new List<DiscoveredInstallation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string path, string source, bool registered)
        {
            var cand = InspectCandidateDirectory(path, source, registered, binaryIdentityReader);
            if (cand is null || cand.Kind == InstallationCandidateKind.UnrelatedExecutable) return;
            if (seen.Add(NormalizeDir(cand.DirectoryPath)))
                results.Add(cand);
        }

        // Priority 1: Trusted installation record.
        var record = LoadInstallRecord(recordPath);
        var hasStale = false;
        string? staleDir = null;
        if (record is not null && !string.IsNullOrWhiteSpace(record.InstallDirectory))
        {
            var inspected = InspectCandidateDirectory(record.InstallDirectory, "已登记安装记录", isRegistered: true, binaryIdentityReader);
            if (inspected is not null && inspected.Kind == InstallationCandidateKind.HyperVStandalone)
            {
                if (seen.Add(NormalizeDir(inspected.DirectoryPath)))
                    results.Add(inspected);
            }
            else
            {
                hasStale = true;
                staleDir = record.InstallDirectory;
            }
        }

        // Priority 2: Running verified Claudome processes (exact path only).
        if (scanRunningProcesses)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName("Claudome"))
                {
                    try
                    {
                        var p = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(p))
                            TryAdd(p, "正在运行的程序路径", false);
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch { }
        }

        // Priority 3: Start Menu / Desktop Claudome shortcuts.
        if (scanShortcuts)
        {
            foreach (var lnk in new[]
            {
                Path.Combine(DefaultStartMenuDirectory, "Claudome.lnk"),
                Path.Combine(DefaultDesktopDirectory, "Claudome.lnk")
            })
            {
                if (!File.Exists(lnk)) continue;
                var target = TryResolveShortcutTarget(lnk);
                if (!string.IsNullOrWhiteSpace(target))
                    TryAdd(target, "现有快捷方式目标", false);
            }
        }

        // Priority 4: Saved startup location clues & migration receipts.
        foreach (var clue in LoadLocationClues(cluesPath))
            TryAdd(clue, "历史运行记录线索", false);

        if (recordPath is null && cluesPath is null)
        {
            foreach (var receipt in LegacyMigrationBackupCleanup.LoadIndexedReceiptPaths())
            {
                var rdir = Path.GetDirectoryName(receipt);
                if (!string.IsNullOrWhiteSpace(rdir))
                    TryAdd(rdir, "旧版迁移完成记录", false);
            }
        }

        if (extraCandidateDirs is not null)
        {
            foreach (var dir in extraCandidateDirs)
                TryAdd(dir, "指定候选目录", false);
        }

        return new DiscoveryReport(results, hasStale, staleDir, record);
    }

    public static InstallerActionKind DetermineAction(
        DiscoveredInstallation? selected,
        string payloadVersion,
        MigrationHostCheck hostCheck)
    {
        if (!hostCheck.IsEligible)
            return InstallerActionKind.HostIneligible;
        if (selected is null)
            return InstallerActionKind.FreshInstall;
        if (selected.Kind == InstallationCandidateKind.LegacyMultiPlatform)
            return InstallerActionKind.LegacyMigrationRequired;
        if (selected.Kind != InstallationCandidateKind.HyperVStandalone)
            return InstallerActionKind.FreshInstall;

        if (SelfUpdater.TryParseVersion(selected.Version, out var existingVer) &&
            SelfUpdater.TryParseVersion(payloadVersion, out var targetVer))
        {
            var cmp = existingVer.CompareTo(targetVer);
            if (cmp < 0) return InstallerActionKind.UpgradeExisting;
            if (cmp == 0) return InstallerActionKind.SameVersionMaintenance;
            return InstallerActionKind.NewerAlreadyInstalled;
        }
        return InstallerActionKind.UpgradeExisting;
    }

    public static void VerifyDirectoryWritable(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new SetupException("请选择有效的安装目录。");
        var full = NormalizeDir(targetDirectory);
        if (!Path.IsPathFullyQualified(full))
            throw new SetupException("安装目录必须是完整的本地绝对路径。");
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new SetupException($"目标磁盘 {root} 不存在或未就绪，请重新选择本地目录。");

        // Reject reparse points on existing target directory.
        if (Directory.Exists(full) && StorageCleanupService.IsReparsePointPath(full))
            throw new SetupException("目标目录是符号链接或挂载点，为安全起见已拒绝写入，请另选普通本地目录。");

        // Probe writability without leaving artifacts.
        var dirExisted = Directory.Exists(full);
        var probeFile = Path.Combine(full, $".claudome-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            if (!dirExisted) Directory.CreateDirectory(full);
            File.WriteAllText(probeFile, "ok", new UTF8Encoding(false));
            File.Delete(probeFile);
            if (!dirExisted && !Directory.EnumerateFileSystemEntries(full).Any())
                Directory.Delete(full);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { }
            if (!dirExisted)
            {
                try { if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any()) Directory.Delete(full); } catch { }
            }
            throw new SetupException($"目录「{full}」受系统保护或当前账号无写入权限（{ex.Message}）。建议改选默认目录 {DefaultInstallDirectory} 或 D 盘可写目录。");
        }
    }

    public static List<int> FindRunningClaudomePidsInDirectory(string targetDirectory, int excludePid = -1)
    {
        var pids = new List<int>();
        var prefix = NormalizeDir(targetDirectory) + "\\";
        try
        {
            foreach (var proc in Process.GetProcessesByName("Claudome"))
            {
                try
                {
                    if (proc.Id == excludePid) continue;
                    var exe = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exe) &&
                        Path.GetFullPath(exe).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        pids.Add(proc.Id);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return pids;
    }

    public static bool HasActiveWorkspaceBuildLock(IReadOnlyList<string>? workspaceRoots, out string lockedRoot)
    {
        lockedRoot = "";
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (workspaceRoots is not null)
        {
            foreach (var w in workspaceRoots)
                if (!string.IsNullOrWhiteSpace(w)) roots.Add(NormalizeDir(w));
        }
        // Also check saved preference task root if using default Hyper-V AppData.
        if (workspaceRoots is null)
        {
            try
            {
                var prefPath = Path.Combine(DefaultHyperVAppDataDir, "preferences.json");
                if (File.Exists(prefPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(prefPath));
                    if (doc.RootElement.TryGetProperty("StatePath", out var sp) && sp.ValueKind == JsonValueKind.String)
                    {
                        var dir = Path.GetDirectoryName(sp.GetString());
                        if (!string.IsNullOrWhiteSpace(dir)) roots.Add(NormalizeDir(dir));
                    }
                }
            }
            catch { }
        }

        foreach (var r in roots)
        {
            var lockPath = Path.Combine(r, ".setup.lock");
            if (!File.Exists(lockPath)) continue;
            try
            {
                using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lockedRoot = r;
                return true;
            }
        }
        return false;
    }

    public static MigrationHostCheck EvaluateCurrentWindowsHost()
    {
        if (!OperatingSystem.IsWindows())
            return LegacyMigration.EvaluateHostEligibility(false, 0, "Unknown", "非 Windows", false, false);
        var is64 = Environment.Is64BitOperatingSystem;
        var build = Environment.OSVersion.Version.Build;
        var edition = ReadHklmCurrentVersionValue("EditionID") ?? "";
        var productName = ReadHklmCurrentVersionValue("ProductName") ?? edition;
        if (int.TryParse(ReadHklmCurrentVersionValue("CurrentBuildNumber"), out var regBuild) && regBuild > build)
            build = regBuild;
        return LegacyMigration.EvaluateHostEligibility(is64, build, edition, string.IsNullOrWhiteSpace(productName) ? edition : productName, virtualizationKnown: false, virtualizationReady: true);
    }

    private static string? ReadHklmCurrentVersionValue(string valueName)
    {
        try
        {
            var psi = new ProcessStartInfo("reg.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("query");
            psi.ArgumentList.Add(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            psi.ArgumentList.Add("/v");
            psi.ArgumentList.Add(valueName);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(8000) || proc.ExitCode != 0) return null;
            foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith(valueName + " ", StringComparison.OrdinalIgnoreCase)) continue;
                var idx = trimmed.IndexOf("REG_", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                var afterType = trimmed[idx..];
                var firstSpace = afterType.IndexOf(' ');
                if (firstSpace > 0) return afterType[firstSpace..].Trim();
            }
        }
        catch { }
        return null;
    }

    public static async Task<InstallOperationResult> ExecuteInstallOrUpgradeAsync(
        Stream payloadZipStream,
        EmbeddedPayloadMetadata metadata,
        InstallOperationOptions options,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        // Gate 1: Host eligibility BEFORE any file mutation.
        var hostCheck = options.HostCheckOverride ?? EvaluateCurrentWindowsHost();
        if (!hostCheck.IsEligible)
            throw new SetupException(hostCheck.BlockReason ?? "当前系统不符合 Claudome 专线版运行要求，未修改任何现有文件。");

        var targetDir = NormalizeDir(options.TargetDirectory);
        VerifyDirectoryWritable(targetDir);

        // Gate 2: Inspect existing target binary to enforce downgrade guard and legacy separation.
        var existingTarget = InspectCandidateDirectory(targetDir, "目标目录", false, options.BinaryIdentityReader);
        if (existingTarget is not null)
        {
            if (existingTarget.Kind == InstallationCandidateKind.LegacyMultiPlatform)
                throw new SetupException($"目标目录 {targetDir} 中是旧多线路版 Claudome v{existingTarget.Version}。请通过「旧版迁移」完成预检、备份与原地升级，不能直接覆盖。");
            if (existingTarget.Kind == InstallationCandidateKind.UnrelatedExecutable)
                throw new SetupException($"目标目录 {targetDir} 中存在无关同名 Claudome.exe，已拒绝覆盖。请另选空目录。");
            if (existingTarget.Kind == InstallationCandidateKind.HyperVStandalone &&
                SelfUpdater.TryParseVersion(existingTarget.Version, out var existVer) &&
                SelfUpdater.TryParseVersion(metadata.Version, out var newVer) &&
                existVer > newVer)
            {
                throw new SetupException($"目标目录已安装更新版本（v{existingTarget.Version}），当前安装器为 v{metadata.Version}，已拒绝降级或以旧包修复。");
            }
        }

        // Gate 3: Refuse when an active workspace build/write-disk operation is running.
        if (HasActiveWorkspaceBuildLock(options.KnownWorkspaceRoots, out var busyWorkspace))
            throw new SetupException($"检测到任务目录 {busyWorkspace} 正在执行建机、写盘或配置操作。请等待当前任务完成或安全暂停后再运行安装器（安装器不会强杀建机操作）。");

        // Gate 4: Refuse if target directory has pending in-app update/rollback or active migration.
        if (SelfUpdater.TryGetPendingUpdateBlocker(targetDir, out var updateBlocker))
            throw new SetupException($"目标目录存在未收尾的在线更新或回滚状态，请先打开原程序完成核验/恢复后再运行安装器：{updateBlocker}");

        // Gate 5: Acquire shared cross-process directory mutation mutex & lock.
        Directory.CreateDirectory(targetDir);
        using var dirLock = AcquireDirectoryMutationLock(targetDir);

        // Check target-path-specific running Claudome.exe (never killing unrelated processes!).
        var runningPids = FindRunningClaudomePidsInDirectory(targetDir, Environment.ProcessId);
        if (runningPids.Count > 0)
            throw new SetupException($"目标目录中的 Claudome.exe 正在运行（PID：{string.Join("、", runningPids)}）。请先保存工作并正常退出主程序后再继续（不会关闭正在运行的虚拟机）。");

        var targetExe = Path.Combine(targetDir, "Claudome.exe");
        if (File.Exists(targetExe))
        {
            try { using var probe = new FileStream(targetExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SetupException($"目标程序 {targetExe} 正被占用，请先关闭该程序后再继续（{ex.Message}）。");
            }
        }

        var txId = Guid.NewGuid().ToString("N")[..12];
        var stageDir = Path.Combine(targetDir, $".claudome-setup-stage-{txId}");
        var backupDir = Path.Combine(targetDir, $".claudome-setup-bak-{txId}");
        var previousRecord = LoadInstallRecord(options.RecordPathOverride);
        var previousVersion = existingTarget?.Version ?? previousRecord?.Version ?? "";
        var pathChanged = previousRecord is not null &&
                          !string.IsNullOrWhiteSpace(previousRecord.InstallDirectory) &&
                          !string.Equals(NormalizeDir(previousRecord.InstallDirectory), targetDir, StringComparison.OrdinalIgnoreCase);

        var originalFiles = new Dictionary<string, (bool Existed, string Sha256)>(StringComparer.OrdinalIgnoreCase);
        var stagedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mutationStarted = false;

        try
        {
            progress?.Report("正在解包并校验安装包完整性…");
            Directory.CreateDirectory(stageDir);

            // Copy stream to temp file in stageDir and verify ZIP SHA-256 strictly.
            var stagedZipPath = Path.Combine(stageDir, "payload.zip");
            using (var zipOut = File.Create(stagedZipPath))
            {
                await payloadZipStream.CopyToAsync(zipOut, token);
            }
            var actualZipSha = await SelfUpdater.ComputeSha256Async(stagedZipPath, token);
            if (!string.Equals(actualZipSha, metadata.ZipSha256, StringComparison.OrdinalIgnoreCase))
                throw new SetupException("安装包载荷 SHA-256 校验失败，已中止安装，未修改目标目录。");

            var extractDir = Path.Combine(stageDir, "files");
            Directory.CreateDirectory(extractDir);
            using (var archive = ZipFile.OpenRead(stagedZipPath))
            {
                var actualEntries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName.Replace('/', '\\')).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                var expectedEntries = metadata.ReleaseFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                if (!actualEntries.SequenceEqual(expectedEntries, StringComparer.OrdinalIgnoreCase))
                    throw new SetupException("安装包内随包文件清单与预期不一致，已中止安装。");
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var dest = Path.GetFullPath(Path.Combine(extractDir, entry.FullName));
                    if (!dest.StartsWith(Path.GetFullPath(extractDir) + "\\", StringComparison.OrdinalIgnoreCase))
                        throw new SetupException("检测到异常压缩包路径，已中止安装。");
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }

            foreach (var rel in metadata.ReleaseFiles)
            {
                token.ThrowIfCancellationRequested();
                var p = Path.Combine(extractDir, rel);
                if (!File.Exists(p)) throw new SetupException($"安装载荷缺少必需文件：{rel}");
                stagedHashes[rel] = await SelfUpdater.ComputeSha256Async(p, token);
            }
            if (!stagedHashes.TryGetValue("Claudome.exe", out var stagedExeSha) ||
                !string.Equals(stagedExeSha, metadata.ExeSha256, StringComparison.OrdinalIgnoreCase))
                throw new SetupException("安装包内 Claudome.exe 校验值与声明不一致，已中止安装。");

            // Backup only the exact release files that already existed (NEVER touching workspace data or user files!).
            progress?.Report("正在准备回退备份…");
            Directory.CreateDirectory(backupDir);
            foreach (var rel in metadata.ReleaseFiles)
            {
                var dst = Path.Combine(targetDir, rel);
                if (File.Exists(dst))
                {
                    if (StorageCleanupService.IsReparsePointPath(dst))
                        throw new SetupException($"目标文件 {dst} 为符号链接，已拒绝替换。");
                    var origSha = await SelfUpdater.ComputeSha256Async(dst, token);
                    File.Copy(dst, Path.Combine(backupDir, rel), overwrite: true);
                    originalFiles[rel] = (true, origSha);
                }
                else
                {
                    originalFiles[rel] = (false, "");
                }
            }

            // Atomic staged replacement.
            progress?.Report($"正在写入 Claudome v{metadata.Version} 到 {targetDir}…");
            mutationStarted = true;
            foreach (var rel in metadata.ReleaseFiles)
            {
                token.ThrowIfCancellationRequested();
                if (options.FaultInjectionBeforeFileCommit is not null)
                    await options.FaultInjectionBeforeFileCommit(rel);

                var src = Path.Combine(extractDir, rel);
                var dst = Path.Combine(targetDir, rel);
                var tmp = Path.Combine(targetDir, $"{rel}.{txId}.setup.tmp");
                try
                {
                    File.Copy(src, tmp, overwrite: true);
                    var tmpSha = await SelfUpdater.ComputeSha256Async(tmp, token);
                    if (!string.Equals(tmpSha, stagedHashes[rel], StringComparison.OrdinalIgnoreCase))
                        throw new SetupException($"写入校验失败：{rel} SHA-256 不一致。");
                    File.Move(tmp, dst, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }

            if (options.FaultInjectionBeforeFinalize is not null)
                await options.FaultInjectionBeforeFinalize();

            // Post-write strict verification.
            progress?.Report("正在核验已安装程序完整性…");
            foreach (var rel in metadata.ReleaseFiles)
            {
                var dst = Path.Combine(targetDir, rel);
                var liveSha = await SelfUpdater.ComputeSha256Async(dst, token);
                if (!string.Equals(liveSha, stagedHashes[rel], StringComparison.OrdinalIgnoreCase))
                    throw new SetupException($"安装后核验失败：{rel} 与安装包不一致。");
            }
            var (installedProduct, _) = ReadPeIdentity(targetExe, options.BinaryIdentityReader);
            if (!string.Equals(installedProduct, HyperVProductName, StringComparison.Ordinal))
                throw new SetupException($"安装后主程序产品身份校验失败（读取到：{installedProduct}）。");

            // Create / update shortcuts with unified display name "Claudome".
            progress?.Report("正在更新开始菜单入口与安装登记…");
            var startMenuDir = options.StartMenuDirectoryOverride ?? DefaultStartMenuDirectory;
            var desktopDir = options.DesktopDirectoryOverride ?? DefaultDesktopDirectory;
            var startMenuShortcut = "";
            var desktopShortcut = "";
            if (options.CreateStartMenuShortcut)
            {
                Directory.CreateDirectory(startMenuDir);
                startMenuShortcut = Path.Combine(startMenuDir, "Claudome.lnk");
                CreateWindowsShortcut(startMenuShortcut, targetExe, targetDir, "Claudome - Claude 独立安全工作区");
            }
            if (options.CreateDesktopShortcut)
            {
                Directory.CreateDirectory(desktopDir);
                desktopShortcut = Path.Combine(desktopDir, "Claudome.lnk");
                CreateWindowsShortcut(desktopShortcut, targetExe, targetDir, "Claudome - Claude 独立安全工作区");
            }

            // Build authoritative InstallRecord preserving OwnedFiles (union with any previously owned files still present).
            var ownedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in stagedHashes) ownedFiles[kv.Key] = kv.Value;

            var record = new InstallationRecord
            {
                ProductId = HyperVProductId,
                Channel = metadata.Channel,
                DisplayName = DisplayName,
                InstallDirectory = targetDir,
                ExePath = targetExe,
                Version = metadata.Version,
                ExeSha256 = stagedExeSha,
                OwnedFiles = ownedFiles,
                StartMenuShortcutPath = !string.IsNullOrEmpty(startMenuShortcut) ? startMenuShortcut : (previousRecord?.StartMenuShortcutPath ?? ""),
                DesktopShortcutPath = !string.IsNullOrEmpty(desktopShortcut) ? desktopShortcut : (previousRecord?.DesktopShortcutPath ?? ""),
                InstalledUtc = previousRecord?.InstalledUtc ?? DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow
            };
            SaveInstallRecord(record, options.RecordPathOverride);
            if (options.WriteWindowsRegistry)
                WriteWindowsUninstallEntry(record, options.UninstallSubKeyOverride);

            var actionLabel = options.IsRepair ? "修复" : (string.IsNullOrEmpty(previousVersion) ? "安装" : "升级");
            var pinHint = pathChanged ? "（安装目录已变更，请从新版开始菜单启动并重新固定任务栏图标）" : "";
            var summary = $"已完成 Claudome v{metadata.Version} {actionLabel}：{targetDir}{pinHint}";

            return new InstallOperationResult(
                Succeeded: true,
                RolledBack: false,
                TargetDirectory: targetDir,
                ExePath: targetExe,
                InstalledVersion: metadata.Version,
                ExeSha256: stagedExeSha,
                PreviousVersion: previousVersion,
                PathChangedFromPrevious: pathChanged,
                StartMenuShortcutPath: record.StartMenuShortcutPath,
                DesktopShortcutPath: record.DesktopShortcutPath,
                Record: record,
                Summary: summary);
        }
        catch (Exception ex)
        {
            if (mutationStarted)
            {
                var (restoredOk, rollbackDetail) = RollbackInstallMutation(targetDir, backupDir, originalFiles);
                if (restoredOk)
                {
                    if (ex is OperationCanceledException)
                        throw new OperationCanceledException("安装已取消，已完整恢复先前状态且未残留半成品文件。", ex);
                    throw new SetupException($"安装未完成，已自动完整恢复原程序（{rollbackDetail}）：{ex.Message}");
                }
                throw new SetupException($"安装失败且自动回退不完整（{rollbackDetail}），请关闭占用进程后重新运行安装器修复。原始错误：{ex.Message}");
            }
            if (ex is OperationCanceledException)
                throw new OperationCanceledException("安装已取消，未修改目标目录。", ex);
            throw;
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            try { if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true); } catch { }
        }
    }

    private static (bool Succeeded, string Detail) RollbackInstallMutation(
        string targetDir,
        string backupDir,
        Dictionary<string, (bool Existed, string Sha256)> originalFiles)
    {
        var failures = new List<string>();
        foreach (var (rel, info) in originalFiles)
        {
            var dst = Path.Combine(targetDir, rel);
            if (!info.Existed)
            {
                if (File.Exists(dst))
                {
                    try { File.Delete(dst); }
                    catch (Exception ex) { failures.Add($"移除新增文件 {rel} 失败：{ex.Message}"); }
                }
                continue;
            }
            var bak = Path.Combine(backupDir, rel);
            if (!File.Exists(bak))
            {
                failures.Add($"缺少回退备份 {rel}");
                continue;
            }
            try
            {
                File.Copy(bak, dst, overwrite: true);
                var restoredSha = StorageCleanupService.ComputeFileSha256Safe(dst);
                if (!string.Equals(restoredSha, info.Sha256, StringComparison.OrdinalIgnoreCase))
                    failures.Add($"恢复后 {rel} 校验不一致");
            }
            catch (Exception ex)
            {
                failures.Add($"恢复 {rel} 失败：{ex.Message}");
            }
        }
        return failures.Count == 0
            ? (true, "全部原文件校验一致")
            : (false, string.Join("；", failures));
    }

    /// <summary>
    /// Synchronizes installation record, owned file manifest, and Windows Uninstall DisplayVersion
    /// strictly AFTER in-app online update first-boot verification has succeeded.
    /// </summary>
    public static void SyncAfterVerifiedOnlineUpdate(
        string appDirectory,
        string verifiedVersion,
        string verifiedExeSha256,
        IEnumerable<string> verifiedOwnedFiles,
        bool writeWindowsRegistry = true,
        string? recordPathOverride = null,
        string? uninstallSubKeyOverride = null)
    {
        try
        {
            var norm = NormalizeDir(appDirectory);
            var record = LoadInstallRecord(recordPathOverride);
            if (record is null || !string.Equals(NormalizeDir(record.InstallDirectory), norm, StringComparison.OrdinalIgnoreCase))
                return;

            record.Version = verifiedVersion;
            record.ExeSha256 = verifiedExeSha256;
            record.UpdatedUtc = DateTime.UtcNow;
            foreach (var rel in verifiedOwnedFiles)
            {
                if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..")) continue;
                var full = Path.Combine(norm, rel);
                if (File.Exists(full) && !StorageCleanupService.IsReparsePointPath(full))
                    record.OwnedFiles[rel] = StorageCleanupService.ComputeFileSha256Safe(full);
            }
            SaveInstallRecord(record, recordPathOverride);
            if (writeWindowsRegistry)
                WriteWindowsUninstallEntry(record, uninstallSubKeyOverride);
        }
        catch { }
    }

    /// <summary>
    /// Safe uninstaller: removes ONLY installer/updater-owned program files, managed shortcuts,
    /// and Windows Uninstall registration. NEVER recursively deletes the install directory and
    /// strictly preserves all user configs, tasks, VMs, snapshots, VHDX/AVHDX, ISOs, and migration backups.
    /// </summary>
    public static UninstallOperationResult ExecuteUninstall(
        string? targetDirOverride = null,
        int allowSelfPid = -1,
        bool writeWindowsRegistry = true,
        string? recordPathOverride = null,
        string? uninstallSubKeyOverride = null,
        IReadOnlyList<string>? knownWorkspaceRoots = null,
        bool launchDeferredSelfCleanup = false)
    {
        var record = LoadInstallRecord(recordPathOverride);
        var installDir = !string.IsNullOrWhiteSpace(targetDirOverride)
            ? NormalizeDir(targetDirOverride)
            : (record is not null && !string.IsNullOrWhiteSpace(record.InstallDirectory) ? NormalizeDir(record.InstallDirectory) : "");
        if (string.IsNullOrWhiteSpace(installDir))
            throw new SetupException("未找到已登记的 Claudome 安装目录，无法执行卸载。");

        if (HasActiveWorkspaceBuildLock(knownWorkspaceRoots, out var busyWs))
            throw new SetupException($"检测到任务目录 {busyWs} 正在执行建机或配置操作，请等待完成或暂停后再卸载。");

        if (SelfUpdater.TryGetPendingUpdateBlocker(installDir, out var blocker))
            throw new SetupException($"当前程序目录存在未收尾的更新事务，请先处理后再卸载：{blocker}");

        using var dirLock = AcquireDirectoryMutationLock(installDir);

        var runningPids = FindRunningClaudomePidsInDirectory(installDir, excludePid: allowSelfPid);
        if (runningPids.Count > 0)
            throw new SetupException($"Claudome.exe 正在运行（PID：{string.Join("、", runningPids)}），请先正常退出程序后再卸载（卸载不会关闭或删除现有虚拟机）。");

        var ownedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (record is not null && string.Equals(NormalizeDir(record.InstallDirectory), installDir, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var k in record.OwnedFiles.Keys) ownedNames.Add(k);
        }
        // Fallback standard owned files only if present and NOT user data.
        foreach (var std in new[] { "Claudome.exe", "快速开始-HyperV.txt", "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt", SelfUpdater.UpdateVerifiedMarkerName })
            ownedNames.Add(std);

        var removedFiles = new List<string>();
        var deferredSelfExe = false;
        string? deferredScriptPath = null;
        var exePath = Path.Combine(installDir, "Claudome.exe");

        foreach (var rel in ownedNames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..") || Path.IsPathRooted(rel)) continue;
            // Hard safety guard: NEVER remove any user/task/VM/migration data even if mislisted.
            var lower = rel.ToLowerInvariant();
            if (lower is "setup-state.json" or "preferences.json" or "acceptance.json" or "protection-report.json" or LegacyMigration.MigrationReceiptFileName ||
                lower.EndsWith(".vhdx") || lower.EndsWith(".avhdx") || lower.EndsWith(".iso") || lower.EndsWith(".vdi") || lower.EndsWith(".vmdk"))
                continue;

            var full = Path.GetFullPath(Path.Combine(installDir, rel));
            if (!full.StartsWith(installDir + "\\", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(full) || StorageCleanupService.IsReparsePointPath(full)) continue;

            if (rel.Equals("Claudome.exe", StringComparison.OrdinalIgnoreCase) && allowSelfPid > 0)
            {
                deferredSelfExe = true;
                continue;
            }
            try
            {
                File.Delete(full);
                removedFiles.Add(rel);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SetupException($"无法移除程序文件 {rel}（可能正被占用）：{ex.Message}");
            }
        }

        // Remove ONLY installer-managed shortcuts.
        var removedShortcuts = new List<string>();
        if (record is not null)
        {
            foreach (var lnk in new[] { record.StartMenuShortcutPath, record.DesktopShortcutPath })
            {
                if (string.IsNullOrWhiteSpace(lnk) || !File.Exists(lnk)) continue;
                try
                {
                    File.Delete(lnk);
                    removedShortcuts.Add(lnk);
                    var parent = Path.GetDirectoryName(lnk);
                    if (!string.IsNullOrWhiteSpace(parent) &&
                        string.Equals(Path.GetFileName(parent), "Claudome", StringComparison.OrdinalIgnoreCase) &&
                        Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                    {
                        Directory.Delete(parent);
                    }
                }
                catch { }
            }
        }

        // Remove Windows Uninstall entry & install record (preserving AppData user config & tasks!).
        if (writeWindowsRegistry)
            DeleteWindowsUninstallEntry(uninstallSubKeyOverride);
        var recPath = recordPathOverride ?? DefaultInstallRecordPath;
        try { if (File.Exists(recPath)) File.Delete(recPath); } catch { }

        // Remove install directory ONLY if completely empty (NEVER recursive!).
        var dirRemoved = false;
        var preservedNonOwned = false;
        if (!deferredSelfExe && Directory.Exists(installDir))
        {
            var remaining = Directory.EnumerateFileSystemEntries(installDir)
                .Where(e => !Path.GetFileName(e).Equals(DirectoryMutationLockFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (remaining.Count == 0)
            {
                dirLock.Dispose();
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(installDir).Any())
                    {
                        Directory.Delete(installDir, recursive: false);
                        dirRemoved = true;
                    }
                }
                catch { }
            }
            else
            {
                preservedNonOwned = true;
            }
        }
        else if (deferredSelfExe)
        {
            var remainingOther = Directory.EnumerateFileSystemEntries(installDir)
                .Where(e =>
                {
                    var n = Path.GetFileName(e);
                    return !n.Equals("Claudome.exe", StringComparison.OrdinalIgnoreCase) &&
                           !n.Equals(DirectoryMutationLockFileName, StringComparison.OrdinalIgnoreCase);
                })
                .Any();
            preservedNonOwned = remainingOther;

            if (launchDeferredSelfCleanup)
            {
                deferredScriptPath = Path.Combine(Path.GetTempPath(), $"claudome-uninstall-{Guid.NewGuid():N}.cmd");
                var script = new StringBuilder();
                script.AppendLine("@echo off");
                script.AppendLine("chcp 65001 >nul");
                script.AppendLine(":waitloop");
                script.AppendLine($"tasklist /FI \"PID eq {allowSelfPid}\" 2>nul | find \"{allowSelfPid}\" >nul");
                script.AppendLine("if %errorlevel%==0 (timeout /t 1 /nobreak >nul & goto waitloop)");
                script.AppendLine($"del /f /q \"{exePath}\" >nul 2>&1");
                script.AppendLine($"rd \"{installDir}\" >nul 2>&1");
                script.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
                File.WriteAllText(deferredScriptPath, script.ToString(), new UTF8Encoding(false));
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{deferredScriptPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
        }

        var summary = $"已卸载 Claudome 程序文件与快捷方式（保留全部用户配置、任务、虚拟机、虚拟磁盘与旧版迁移备份）。";
        return new UninstallOperationResult(
            Succeeded: true,
            InstallDirectory: installDir,
            RemovedFiles: removedFiles,
            RemovedShortcuts: removedShortcuts,
            DeferredSelfExeCleanup: deferredSelfExe,
            DeferredCleanupScriptPath: deferredScriptPath,
            DirectoryRemovedBecauseEmpty: dirRemoved,
            PreservedNonOwnedData: preservedNonOwned,
            Summary: summary);
    }

    public static void WriteWindowsUninstallEntry(InstallationRecord record, string? subKeyOverride = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fullKey = "HKCU\\" + (subKeyOverride ?? DefaultUninstallSubKey);
        long totalBytes = 0;
        try
        {
            foreach (var rel in record.OwnedFiles.Keys)
            {
                var p = Path.Combine(record.InstallDirectory, rel);
                if (File.Exists(p)) totalBytes += new FileInfo(p).Length;
            }
        }
        catch { }
        var estimatedKb = (int)Math.Max(1, totalBytes / 1024);

        var values = new (string Name, string Type, string Data)[]
        {
            ("DisplayName", "REG_SZ", record.DisplayName),
            ("DisplayVersion", "REG_SZ", record.Version),
            ("Publisher", "REG_SZ", "Claudome"),
            ("InstallLocation", "REG_SZ", record.InstallDirectory),
            ("DisplayIcon", "REG_SZ", record.ExePath),
            ("UninstallString", "REG_SZ", $"\"{record.ExePath}\" --uninstall-app"),
            ("QuietUninstallString", "REG_SZ", $"\"{record.ExePath}\" --uninstall-app --silent"),
            ("NoModify", "REG_DWORD", "1"),
            ("NoRepair", "REG_DWORD", "1"),
            ("InstallDate", "REG_SZ", DateTime.Now.ToString("yyyyMMdd")),
            ("EstimatedSize", "REG_DWORD", estimatedKb.ToString())
        };
        foreach (var (name, type, data) in values)
        {
            RunReg(["add", fullKey, "/v", name, "/t", type, "/d", data, "/f"]);
        }
    }

    public static void DeleteWindowsUninstallEntry(string? subKeyOverride = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fullKey = "HKCU\\" + (subKeyOverride ?? DefaultUninstallSubKey);
        RunReg(["delete", fullKey, "/f"], ignoreFailure: true);
    }

    public static string? ReadWindowsUninstallValue(string valueName, string? subKeyOverride = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var fullKey = "HKCU\\" + (subKeyOverride ?? DefaultUninstallSubKey);
        try
        {
            var psi = new ProcessStartInfo("reg.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("query");
            psi.ArgumentList.Add(fullKey);
            psi.ArgumentList.Add("/v");
            psi.ArgumentList.Add(valueName);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(8000) || proc.ExitCode != 0) return null;
            foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith(valueName + " ", StringComparison.OrdinalIgnoreCase)) continue;
                var idx = trimmed.IndexOf("REG_", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                var afterType = trimmed[idx..];
                var firstSpace = afterType.IndexOf(' ');
                if (firstSpace > 0) return afterType[firstSpace..].Trim();
            }
        }
        catch { }
        return null;
    }

    private static void RunReg(string[] args, bool ignoreFailure = false)
    {
        var psi = new ProcessStartInfo("reg.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            if (!ignoreFailure) throw new SetupException("无法启动系统注册表工具。");
            return;
        }
        if (!proc.WaitForExit(10000) || (!ignoreFailure && proc.ExitCode != 0))
            throw new SetupException($"写入 Windows 应用列表卸载项失败（退出码 {proc.ExitCode}）。");
    }

    public static void CreateWindowsShortcut(string shortcutPath, string targetExePath, string workingDirectory, string description)
    {
        if (!OperatingSystem.IsWindows()) return;
        var ps = "$w = New-Object -ComObject WScript.Shell; " +
                 "$s = $w.CreateShortcut($env:CLD_LNK); " +
                 "$s.TargetPath = $env:CLD_TGT; " +
                 "$s.WorkingDirectory = $env:CLD_WD; " +
                 "$s.IconLocation = $env:CLD_TGT + ',0'; " +
                 "$s.Description = $env:CLD_DESC; " +
                 "$s.Save()";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(ps);
        psi.Environment["CLD_LNK"] = shortcutPath;
        psi.Environment["CLD_TGT"] = targetExePath;
        psi.Environment["CLD_WD"] = workingDirectory;
        psi.Environment["CLD_DESC"] = description;
        using var proc = Process.Start(psi) ?? throw new SetupException("无法创建快捷方式。");
        if (!proc.WaitForExit(15000) || proc.ExitCode != 0)
            throw new SetupException($"创建快捷方式失败（退出码 {proc.ExitCode}）。");
    }

    public static string? TryResolveShortcutTarget(string shortcutPath)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(shortcutPath)) return null;
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("[Console]::OutputEncoding=[Text.Encoding]::UTF8; (New-Object -ComObject WScript.Shell).CreateShortcut($env:CLD_LNK).TargetPath");
            psi.Environment["CLD_LNK"] = shortcutPath;
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            if (proc.WaitForExit(8000) && proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                return output;
        }
        catch { }
        return null;
    }
}
