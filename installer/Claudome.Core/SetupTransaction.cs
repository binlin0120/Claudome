using System.Diagnostics;
using System.Text.RegularExpressions;
using System.IO;

namespace ClaudeSetup;

public static partial class InstallationManager
{
    private const string SetupTransactionFileName = ".claudome-setup-transaction.json";
    private static readonly HashSet<string> SetupReleaseNames = new(StringComparer.OrdinalIgnoreCase)
        { "Claudome.exe", "快速开始-HyperV.txt", "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt" };
    private static readonly string[] SetupRegistryValues =
        ["DisplayName", "DisplayVersion", "Publisher", "InstallLocation", "DisplayIcon", "UninstallString",
         "QuietUninstallString", "NoModify", "NoRepair", "InstallDate", "EstimatedSize"];

    private sealed record SetupSnapshot(string Path, string? OriginalSha256);
    private sealed record SetupRegistryValue(string Kind, string Data);
    private sealed record SetupRegistrySnapshot(string Key, bool Existed, Dictionary<string, SetupRegistryValue> Values);
    private sealed record SetupMutationJournal(string TxId, string[] ReleaseFiles, bool StartMenu, bool Desktop, SetupSnapshot[] Files, SetupRegistrySnapshot? Registry);

    public static bool HasInterruptedSetup(string directory) =>
        !string.IsNullOrWhiteSpace(directory) && File.Exists(Path.Combine(directory, SetupTransactionFileName));

    private static string[] SetupTransactionPaths(string directory, InstallOperationOptions options, string[] releaseFiles, bool startMenu, bool desktop)
    {
        if (releaseFiles.Length == 0 || releaseFiles.Any(name => !SetupReleaseNames.Contains(name)) ||
            releaseFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != releaseFiles.Length)
            throw new SetupException("安装事务的程序文件范围无效。");
        return [
            .. releaseFiles.Select(name => Path.Combine(directory, name)),
            Path.GetFullPath(options.RecordPathOverride ?? DefaultInstallRecordPath),
            .. (startMenu ? new[] { Path.GetFullPath(Path.Combine(options.StartMenuDirectoryOverride ?? DefaultStartMenuDirectory, "Claudome.lnk")) } : []),
            .. (desktop ? new[] { Path.GetFullPath(Path.Combine(options.DesktopDirectoryOverride ?? DefaultDesktopDirectory, "Claudome.lnk")) } : [])
        ];
    }

    private static string SetupBackupFile(string backup, int index) => Path.Combine(backup, $"{index:D2}.original");

    private static async Task<SetupMutationJournal> CaptureSetupTransaction(string directory, InstallOperationOptions options,
        string txId, string backup, string[] releaseFiles, CancellationToken token)
    {
        var paths = SetupTransactionPaths(directory, options, releaseFiles, options.CreateStartMenuShortcut, options.CreateDesktopShortcut);
        var files = new List<SetupSnapshot>();
        for (var i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var path = paths[i];
            Paths.RejectLinks(path);
            if (!File.Exists(path)) { files.Add(new(path, null)); continue; }
            var originalHash = await SelfUpdater.ComputeSha256Async(path, token);
            var saved = SetupBackupFile(backup, i);
            File.Copy(path, saved);
            if (!string.Equals(await SelfUpdater.ComputeSha256Async(saved, token), originalHash, StringComparison.OrdinalIgnoreCase))
                throw new SetupException($"无法确认安装回退备份：{Path.GetFileName(path)}");
            files.Add(new(path, originalHash));
        }

        SetupRegistrySnapshot? registration = null;
        if (OperatingSystem.IsWindows() && options.WriteWindowsRegistry)
        {
            var keyName = options.UninstallSubKeyOverride ?? DefaultUninstallSubKey;
            registration = CaptureSetupRegistry(keyName);
        }
        return new(txId, releaseFiles, options.CreateStartMenuShortcut, options.CreateDesktopShortcut, files.ToArray(), registration);
    }

    private static SetupRegistrySnapshot CaptureSetupRegistry(string key)
    {
        static (int Exit, string Output) Query(string path)
        {
            var format = new ProcessStartInfo("reg.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            format.ArgumentList.Add("query");
            format.ArgumentList.Add(path);
            using var process = Process.Start(format) ?? throw new SetupException("无法读取安装登记。");
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }

        var path = @"HKCU\" + key;
        var (exit, output) = Query(path);
        var values = new Dictionary<string, SetupRegistryValue>(StringComparer.OrdinalIgnoreCase);
        if (exit != 0)
        {
            // Distinguish an absent key from an existing child whose values cannot be read.
            var child = path;
            while (child.LastIndexOf('\\') is var index && index > 0)
            {
                var parent = child[..index];
                var ancestor = Query(parent);
                if (ancestor.Exit == 0)
                {
                    var expected = "HKEY_CURRENT_USER" + child[4..];
                    if (ancestor.Output.Split('\n').Any(line => line.Trim().Equals(expected, StringComparison.OrdinalIgnoreCase))) break;
                    return new(key, false, values);
                }
                child = parent;
            }
            throw new SetupException("无法读取已有安装登记，已停止替换。");
        }
        foreach (var line in output.Split('\n'))
        {
            var row = Regex.Match(line.TrimEnd('\r'), @"^\s+(?<name>\S+)\s+(?<kind>REG_\S+)(?: {4}(?<data>.*))?$");
            if (!row.Success || !SetupRegistryValues.Contains(row.Groups["name"].Value, StringComparer.OrdinalIgnoreCase)) continue;
            var kind = row.Groups["kind"].Value;
            if (kind is not ("REG_SZ" or "REG_DWORD")) throw new SetupException("无法保存现有的安装登记项类型。");
            values.Add(row.Groups["name"].Value, new(kind, row.Groups["data"].Value));
        }
        return new(key, true, values);
    }

    private static void RecoverSetupTransaction(string directory, InstallOperationOptions options)
    {
        var marker = Path.Combine(directory, SetupTransactionFileName);
        if (!File.Exists(marker)) return;
        Paths.RejectLinks(marker);
        var pending = JsonFile.Read<SetupMutationJournal>(marker);
        if (!System.Text.RegularExpressions.Regex.IsMatch(pending.TxId, "^[0-9a-f]{12}$"))
            throw new SetupException("上次安装的事务编号无效。请保留现有备份并联系支持。");
        var backup = Path.Combine(directory, $".claudome-setup-bak-{pending.TxId}");
        var (restored, detail) = RollbackSetupTransaction(directory, options, pending, backup);
        if (!restored)
            throw new SetupException($"上次安装尚未恢复：{detail}。恢复材料保留在 {backup}。");
        foreach (var path in new[] { backup, Path.Combine(directory, $".claudome-setup-stage-{pending.TxId}") })
        {
            try { Paths.RejectLinks(path); if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch { }
        }
    }

    private static (bool Succeeded, string Detail) RollbackSetupTransaction(string directory, InstallOperationOptions options,
        SetupMutationJournal pending, string backup)
    {
        try
        {
            Paths.RejectLinks(backup);
            var expected = SetupTransactionPaths(directory, options, pending.ReleaseFiles, pending.StartMenu, pending.Desktop);
            if (pending.Files.Length != expected.Length ||
                !pending.Files.Select(file => file.Path).SequenceEqual(expected, StringComparer.OrdinalIgnoreCase))
                return (false, "恢复目标与当前安装路径不一致");
            var expectedKey = options.UninstallSubKeyOverride ?? DefaultUninstallSubKey;
            if (pending.Registry is { } registration &&
                (!options.WriteWindowsRegistry || !string.Equals(registration.Key, expectedKey, StringComparison.OrdinalIgnoreCase) ||
                 registration.Values.Keys.Any(name => !SetupRegistryValues.Contains(name, StringComparer.OrdinalIgnoreCase))))
                return (false, "安装登记的恢复范围不一致");

            var failures = new List<string>();
            for (var i = 0; i < pending.Files.Length; i++)
            {
                var file = pending.Files[i];
                try
                {
                    Paths.RejectLinks(file.Path);
                    if (file.OriginalSha256 is null)
                    {
                        if (File.Exists(file.Path)) File.Delete(file.Path);
                    }
                    else if (!string.Equals(StorageCleanupService.ComputeFileSha256Safe(file.Path), file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        var saved = SetupBackupFile(backup, i);
                        Paths.RejectLinks(saved);
                        if (!string.Equals(StorageCleanupService.ComputeFileSha256Safe(saved), file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("原始备份缺失或校验失败");
                        Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
                        File.Copy(saved, file.Path, overwrite: true);
                        if (!string.Equals(StorageCleanupService.ComputeFileSha256Safe(file.Path), file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("恢复后校验失败");
                    }
                }
                catch (Exception ex) { failures.Add($"{Path.GetFileName(file.Path)}：{ex.Message}"); }
            }
            if (OperatingSystem.IsWindows() && pending.Registry is { } snapshot)
            {
                try
                {
                    var current = CaptureSetupRegistry(snapshot.Key);
                    var fullKey = @"HKCU\" + snapshot.Key;
                    if (!snapshot.Existed && current.Existed) RunReg(["delete", fullKey, "/f"]);
                    else if (snapshot.Existed)
                    {
                        if (!current.Existed) RunReg(["add", fullKey, "/f"]);
                        foreach (var name in SetupRegistryValues)
                        {
                            if (snapshot.Values.TryGetValue(name, out var oldValue))
                            {
                                if (oldValue.Kind is not ("REG_SZ" or "REG_DWORD")) throw new SetupException("恢复登记项类型无效。");
                                if (!current.Values.TryGetValue(name, out var live) || live != oldValue)
                                    RunReg(["add", fullKey, "/v", name, "/t", oldValue.Kind, "/d", oldValue.Data, "/f"]);
                            }
                            else if (current.Values.ContainsKey(name)) RunReg(["delete", fullKey, "/v", name, "/f"]);
                        }
                    }
                }
                catch (Exception ex) { failures.Add($"安装登记：{ex.Message}"); }
            }
            if (failures.Count != 0) return (false, string.Join("；", failures));
            File.Delete(Path.Combine(directory, SetupTransactionFileName));
            return (true, "原程序、快捷方式和安装登记已恢复");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
