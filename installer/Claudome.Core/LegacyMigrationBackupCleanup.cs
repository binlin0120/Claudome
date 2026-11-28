using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeSetup;

/// <summary>
/// Receipt-driven, opt-in manual inspection and safe cleanup for legacy migration program backups.
/// Never scans by directory name prefixes; only trusts completed migration receipts whose backup
/// manifest, transaction ID, legacy version, and EXE SHA-256 strictly match.
/// </summary>
public static class LegacyMigrationBackupCleanup
{
    public const string ReceiptsIndexFileName = "migration-receipts-index.json";

    public static string DefaultReceiptsIndexPath =>
        Path.Combine(ProductProfile.AppDataDirectory, ReceiptsIndexFileName);

    public static void RegisterCompletedReceipt(string receiptPath, string? appDataDir = null)
    {
        if (string.IsNullOrWhiteSpace(receiptPath)) return;
        try
        {
            var fullReceipt = Path.GetFullPath(receiptPath);
            var dir = string.IsNullOrWhiteSpace(appDataDir) ? ProductProfile.AppDataDirectory : appDataDir;
            Directory.CreateDirectory(dir);
            var indexPath = Path.Combine(dir, ReceiptsIndexFileName);
            var list = LoadIndexedReceiptPaths(indexPath);
            if (!list.Contains(fullReceipt, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(fullReceipt);
                JsonFile.Write(indexPath, list);
            }
        }
        catch { }
    }

    public static List<string> LoadIndexedReceiptPaths(string? indexPath = null)
    {
        var path = indexPath ?? DefaultReceiptsIndexPath;
        try
        {
            if (!File.Exists(path) || StorageCleanupService.IsReparsePointPath(path)) return [];
            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), JsonFile.Format) ?? [];
        }
        catch { return []; }
    }

    internal sealed record ParsedMigrationReceipt(
        string ReceiptPath,
        string TransactionId,
        string TargetDirectory,
        string PreviousVersion,
        string PreviousExeSha256,
        string BackupDirectory,
        bool AlreadyCleaned,
        string CleanedSummary,
        List<string> PreservedLegacyVmLabels);

    internal static ParsedMigrationReceipt? TryParseReceipt(string receiptPath, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(receiptPath) || StorageCleanupService.IsReparsePointPath(receiptPath))
            {
                error = "迁移回执不存在或为符号链接";
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(receiptPath));
            var root = doc.RootElement;
            string Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "").Trim() : "";

            var txId = Str("transactionId");
            var targetDir = Str("targetDirectory");
            var prevVer = Str("previousVersion");
            var prevSha = Str("previousExeSha256");
            var backupDir = Str("backupDirectory");
            if (string.IsNullOrWhiteSpace(txId) || string.IsNullOrWhiteSpace(targetDir) ||
                string.IsNullOrWhiteSpace(prevVer) || string.IsNullOrWhiteSpace(prevSha) ||
                string.IsNullOrWhiteSpace(backupDir))
            {
                error = "迁移回执缺少必要归属字段，已保留该记录不予清理";
                return null;
            }

            var cleaned = false;
            var cleanedSummary = "";
            if (root.TryGetProperty("backupCleanup", out var bc) && bc.ValueKind == JsonValueKind.Object)
            {
                cleaned = bc.TryGetProperty("cleaned", out var cProp) && cProp.ValueKind == JsonValueKind.True;
                var status = bc.TryGetProperty("status", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() : "";
                var freed = bc.TryGetProperty("freedBytes", out var fProp) && fProp.TryGetInt64(out var fb) ? fb : 0L;
                cleanedSummary = string.IsNullOrWhiteSpace(status)
                    ? $"已于先前手动清理旧版程序备份（释放 {StorageCleanupService.FormatBytes(freed)}）"
                    : $"{status}（释放 {StorageCleanupService.FormatBytes(freed)}）";
            }

            var legacyVmLabels = new List<string>();
            if (root.TryGetProperty("preservedLegacyVmTasks", out var vms) && vms.ValueKind == JsonValueKind.Array)
            {
                foreach (var vm in vms.EnumerateArray())
                {
                    var plat = vm.TryGetProperty("PlatformId", out var pp) ? pp.GetString() :
                               vm.TryGetProperty("platformId", out var pp2) ? pp2.GetString() : "";
                    var name = vm.TryGetProperty("VmName", out var np) ? np.GetString() :
                               vm.TryGetProperty("vmName", out var np2) ? np2.GetString() : "";
                    if (!string.IsNullOrWhiteSpace(plat) || !string.IsNullOrWhiteSpace(name))
                        legacyVmLabels.Add($"{plat}/{name}".Trim('/'));
                }
            }

            return new ParsedMigrationReceipt(
                Path.GetFullPath(receiptPath),
                txId,
                Path.GetFullPath(targetDir).TrimEnd('\\'),
                prevVer,
                prevSha,
                Path.GetFullPath(backupDir).TrimEnd('\\'),
                cleaned,
                cleanedSummary,
                legacyVmLabels);
        }
        catch (Exception ex)
        {
            error = $"迁移回执解析失败（{ex.Message}），已保留";
            return null;
        }
    }

    internal static List<string> DiscoverReceiptPaths(StorageCleanupContext context)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddFromDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var candidate = Path.Combine(dir, LegacyMigration.MigrationReceiptFileName);
            if (File.Exists(candidate)) paths.Add(Path.GetFullPath(candidate));
        }

        AddFromDir(context.AppDirectory);
        if (context.MigrationReceiptDirectories is not null)
        {
            foreach (var d in context.MigrationReceiptDirectories)
                AddFromDir(d);
        }
        // Only query the default user receipts index when running with default registry/settings
        // so isolated unit tests using custom RegistryPath don't accidentally pick up host receipts.
        if (context.RegistryPath is null && context.MigrationReceiptDirectories is null)
        {
            foreach (var indexed in LoadIndexedReceiptPaths())
            {
                if (File.Exists(indexed)) paths.Add(Path.GetFullPath(indexed));
            }
        }
        return [.. paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)];
    }

    internal static bool IsLegacyBackupInUse(string backupDir, string targetDir, string txId, out string reason)
    {
        reason = "";
        // 1. Check active migration lock or in-progress transaction or active update swap in targetDir.
        if (Directory.Exists(targetDir))
        {
            var migLock = Path.Combine(targetDir, LegacyMigration.MigrationLockFileName);
            if (File.Exists(migLock))
            {
                try
                {
                    using var probe = new FileStream(migLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch
                {
                    reason = "目标程序目录存在正在进行的旧版迁移任务，禁止清理备份";
                    return true;
                }
            }
            var migTx = Path.Combine(targetDir, LegacyMigration.MigrationTransactionFileName);
            if (File.Exists(migTx))
            {
                reason = "检测到未完成的迁移事务文件，该备份可能正被迁移或回退引用，禁止清理";
                return true;
            }
            if (SelfUpdater.TryGetPendingUpdateBlocker(targetDir, out var updateBlocker))
            {
                reason = $"目标目录存在未收尾的更新/回退事务（{updateBlocker}），暂不允许清理备份";
                return true;
            }
            var rollbackPath = Path.Combine(targetDir, LegacyMigration.MigrationRollbackReceiptFileName);
            if (File.Exists(rollbackPath))
            {
                try
                {
                    using var rdoc = JsonDocument.Parse(File.ReadAllText(rollbackPath));
                    if (rdoc.RootElement.TryGetProperty("transactionId", out var rtx) &&
                        string.Equals(rtx.GetString(), txId, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "该迁移事务曾触发回退记录，禁止清理对应回退备份";
                        return true;
                    }
                }
                catch { }
            }
        }

        // 2. Check live running process whose executable resides inside backupDir.
        var fullBackupPrefix = Path.GetFullPath(backupDir).TrimEnd('\\') + "\\";
        try
        {
            foreach (var proc in Process.GetProcessesByName("Claudome"))
            {
                try
                {
                    var exePath = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exePath) &&
                        Path.GetFullPath(exePath).StartsWith(fullBackupPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = $"该备份目录中的旧版 Claudome.exe（PID {proc.Id}）正在运行，请先关闭旧版程序后再清理";
                        return true;
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        // 3. Exclusive lock probe on backup Claudome.exe (catches running EXE even when MainModule is restricted or held open).
        var backupExe = Path.Combine(backupDir, "Claudome.exe");
        if (File.Exists(backupExe))
        {
            try
            {
                using var fs = new FileStream(backupExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason = "备份目录中的旧版 Claudome.exe 正被进程占用（可能正在运行），请先关闭后再清理";
                return true;
            }
        }
        return false;
    }

    internal static bool VerifyBackupOwnershipAndContent(
        ParsedMigrationReceipt receipt,
        string appDir,
        IReadOnlyList<string> workspaceRoots,
        out string anomalyReason)
    {
        anomalyReason = "";
        var backupDir = receipt.BackupDirectory;
        if (!Directory.Exists(backupDir))
        {
            anomalyReason = "回执指向的旧版备份目录已不存在，保留回执记录以供核查";
            return false;
        }
        if (StorageCleanupService.IsReparsePointPath(backupDir))
        {
            anomalyReason = "回执指向的备份路径为符号链接或挂载点，已拒绝清理并保留";
            return false;
        }
        if (string.Equals(backupDir, receipt.TargetDirectory, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(backupDir, Path.GetFullPath(appDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            anomalyReason = "备份路径与当前程序目录重合，存在异常，已保留";
            return false;
        }
        // Must NEVER touch any task workspace directory or folder containing setup-state.json / VHDX / VDI / VMDK.
        if (File.Exists(Path.Combine(backupDir, "setup-state.json")) ||
            workspaceRoots.Any(w => !string.IsNullOrWhiteSpace(w) &&
                (string.Equals(Path.GetFullPath(w).TrimEnd('\\'), backupDir, StringComparison.OrdinalIgnoreCase) ||
                 backupDir.StartsWith(Path.GetFullPath(w).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))))
        {
            anomalyReason = "备份路径异常包含或位于任务工作目录内，已拒绝清理并保留";
            return false;
        }
        try
        {
            var hasDiskFile = Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories)
                .Any(f => Path.GetExtension(f).ToLowerInvariant() is ".vhdx" or ".avhdx" or ".vdi" or ".vmdk" or ".iso");
            if (hasDiskFile)
            {
                anomalyReason = "备份目录中检测到虚拟磁盘或系统镜像文件，疑似混放用户资料，已保留并报告";
                return false;
            }
        }
        catch
        {
            anomalyReason = "无法完整扫描备份目录内容，已保留";
            return false;
        }

        // Verify backup manifest matches receipt transaction ID, legacy directory, version, and EXE SHA-256.
        var manifestPath = Path.Combine(backupDir, LegacyMigration.BackupManifestFileName);
        if (!File.Exists(manifestPath) || StorageCleanupService.IsReparsePointPath(manifestPath))
        {
            anomalyReason = $"备份目录缺少归属清单 {LegacyMigration.BackupManifestFileName}，无法核验归属，已保留";
            return false;
        }
        try
        {
            using var mdoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var m = mdoc.RootElement;
            string MStr(string k) => m.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "").Trim() : "";
            var mTx = MStr("transactionId");
            var mLegacyDir = MStr("legacyDirectory");
            var mLegacyVer = MStr("legacyVersion");
            var mLegacySha = MStr("legacyExeSha256");

            if (!string.Equals(mTx, receipt.TransactionId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(mLegacyDir).TrimEnd('\\'), receipt.TargetDirectory, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(mLegacyVer, receipt.PreviousVersion, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(mLegacySha, receipt.PreviousExeSha256, StringComparison.OrdinalIgnoreCase))
            {
                anomalyReason = "备份清单中的事务编号、来源目录、版本号或 EXE 校验值与迁移回执不一致，已保留";
                return false;
            }
        }
        catch (Exception ex)
        {
            anomalyReason = $"备份清单读取异常（{ex.Message}），已保留";
            return false;
        }

        // Verify backup Claudome.exe exists and matches receipt previousExeSha256.
        var backupExe = Path.Combine(backupDir, "Claudome.exe");
        if (!File.Exists(backupExe) || StorageCleanupService.IsReparsePointPath(backupExe))
        {
            anomalyReason = "备份目录缺少旧版 Claudome.exe 或为符号链接，已保留";
            return false;
        }
        var actualSha = StorageCleanupService.ComputeFileSha256Safe(backupExe);
        if (!string.Equals(actualSha, receipt.PreviousExeSha256, StringComparison.OrdinalIgnoreCase))
        {
            anomalyReason = "备份目录中旧版 Claudome.exe 校验值与迁移回执不一致，疑似已被替换，已保留";
            return false;
        }

        return true;
    }

    internal static void MarkReceiptBackupCleaned(string receiptPath, string cleanedBackupDir, long freedBytes)
    {
        try
        {
            if (!File.Exists(receiptPath) || StorageCleanupService.IsReparsePointPath(receiptPath)) return;
            var node = JsonNode.Parse(File.ReadAllText(receiptPath)) as JsonObject;
            if (node is null) return;
            node["legacyEntryActive"] = false;
            node["legacyLauncherExePath"] = "";
            node["legacyLauncherCmdPath"] = "";
            node["backupCleanup"] = new JsonObject
            {
                ["cleaned"] = true,
                ["cleanedUtc"] = DateTime.UtcNow.ToString("O"),
                ["freedBytes"] = freedBytes,
                ["cleanedBackupDirectory"] = cleanedBackupDir,
                ["status"] = "已由用户手动清理旧版程序备份；旧版启动与回退入口已移除，新程序、任务、快照与虚拟磁盘均已保留"
            };
            var tmp = receiptPath + ".cleanup.tmp";
            File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, receiptPath, overwrite: true);
        }
        catch { }
    }
}
