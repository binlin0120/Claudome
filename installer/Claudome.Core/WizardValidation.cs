using System.IO;
using System.Text.RegularExpressions;

namespace ClaudeSetup;

public enum Step2CollisionKind
{
    None,
    ExistingTask,
    NonEmptyDirectory,
    DuplicateVmName
}

public sealed record Step2CollisionInfo(
    Step2CollisionKind Kind,
    string Message,
    string? ExistingStatePath = null,
    string? SuggestedVmName = null,
    string? SuggestedRoot = null);

public sealed record WizardStepSnapshot(
    bool HostEligible,
    string HostBlockerReason,
    bool HasCreatedVm,
    string CurrentWorkspaceId,
    string CurrentVmId,
    string Root,
    string VmName,
    int MemoryMb,
    int CpuCount,
    int DiskGb,
    string PlatformId,
    string IsoPath,
    string IsoSha256,
    bool MediaLoadedAndMatchesIso,
    bool SelectedImageBlocked,
    bool WindowsLicenseChecked,
    bool IsOfficialIsoDownloadActive,
    string NetworkSource,
    bool HasSelectedNode,
    bool ChainEnabled,
    bool HasSelectedUpstreamNode,
    string Country,
    string TimeZoneId,
    string UserName,
    bool HasUsablePassword,
    bool UsesMicrosoftGuestAccount,
    bool AcceptChangesChecked,
    bool RememberLoadedSecretsWithoutPasswordInput = false,
    IReadOnlyCollection<string>? ExistingVmNames = null,
    IReadOnlyDictionary<string, string>? ExistingVmIdsByName = null);

public sealed record WizardStepValidationResult(
    bool Allowed,
    string Message = "",
    bool ParallelDownloadNotice = false,
    Step2CollisionInfo? Collision = null);

public static class WizardStepValidator
{
    public static Step2CollisionInfo? InspectStep2Collision(
        string root,
        string vmName,
        bool hasCreatedVm,
        string currentWorkspaceId,
        string currentVmId,
        IReadOnlyCollection<string>? existingVmNames = null,
        IReadOnlyDictionary<string, string>? existingVmIdsByName = null)
    {
        if (hasCreatedVm) return null;
        string fullRoot;
        try
        {
            Paths.ValidateRoot(root);
            fullRoot = Path.GetFullPath(root.Trim()).TrimEnd('\\');
        }
        catch
        {
            return null;
        }

        var statePath = Path.Combine(fullRoot, "setup-state.json");
        var suggestedName = SuggestAvailableVmName(vmName, existingVmNames);
        var suggestedRoot = SuggestAvailableRoot(fullRoot);

        var isSameWorkspaceOnDisk = false;
        if (File.Exists(statePath))
        {
            string? foundWorkspaceId = null;
            string? foundVmId = null;
            try
            {
                var existing = JsonFile.Read<SessionState>(statePath);
                foundWorkspaceId = existing.Options.WorkspaceId;
                foundVmId = existing.VmId;
            }
            catch { }

            var sameWorkspace = !string.IsNullOrWhiteSpace(foundWorkspaceId) &&
                string.Equals(foundWorkspaceId, currentWorkspaceId, StringComparison.OrdinalIgnoreCase);
            if (!sameWorkspace)
            {
                var vmDesc = string.IsNullOrWhiteSpace(foundVmId) ? "已有未完成的任务状态" : $"已有原任务环境（VM ID: {foundVmId[..Math.Min(8, foundVmId.Length)]}…）";
                return new Step2CollisionInfo(
                    Step2CollisionKind.ExistingTask,
                    $"目标目录 {fullRoot} 中检测到 {vmDesc}。请直接点击「载入原环境」续用，或切换新的名称/目录避免覆盖。",
                    ExistingStatePath: statePath,
                    SuggestedVmName: suggestedName,
                    SuggestedRoot: suggestedRoot);
            }
            isSameWorkspaceOnDisk = true;
        }

        if (existingVmNames is not null && existingVmNames.Any(n => string.Equals(n, vmName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            var matchedId = existingVmIdsByName is not null && existingVmIdsByName.TryGetValue(vmName.Trim(), out var id) ? id : null;
            if (string.IsNullOrEmpty(currentVmId) || !string.Equals(matchedId, currentVmId, StringComparison.OrdinalIgnoreCase))
            {
                return new Step2CollisionInfo(
                    Step2CollisionKind.DuplicateVmName,
                    $"宿主机已注册同名虚拟机「{vmName.Trim()}」。同名虚拟机不会自动接管（须核验 WorkspaceId/VM ID/路径归属）；请点击「载入原环境」或使用新名称（如 {suggestedName}）与新目录。",
                    ExistingStatePath: File.Exists(statePath) ? statePath : null,
                    SuggestedVmName: suggestedName,
                    SuggestedRoot: suggestedRoot);
            }
        }

        if (isSameWorkspaceOnDisk)
            return null;

        if (Directory.Exists(fullRoot) && Directory.EnumerateFileSystemEntries(fullRoot).Any())
        {
            if (IsCleanInitializedDraftWorkspace(fullRoot))
                return null;

            var onlyDownloads = Directory.EnumerateFileSystemEntries(fullRoot).All(e =>
                string.Equals(Path.GetFileName(e), "downloads", StringComparison.OrdinalIgnoreCase));
            var hint = onlyDownloads
                ? $"目标目录 {fullRoot} 中残留有历史 downloads 缓存。建议将大型 Windows ISO 放在独立共享目录（如 D:\\Claudome-ISO）复用，并为新任务选择空目录（如 {suggestedRoot}）。"
                : $"目标目录 {fullRoot} 已有其他资料。新建任务需要空的独立子目录，建议换用 {suggestedRoot}，大型 ISO 可统一存放于 D:\\Claudome-ISO 复用。";
            return new Step2CollisionInfo(
                Step2CollisionKind.NonEmptyDirectory,
                hint,
                ExistingStatePath: null,
                SuggestedVmName: suggestedName,
                SuggestedRoot: suggestedRoot);
        }

        return null;
    }

    private static bool IsCleanInitializedDraftWorkspace(string fullRoot)
    {
        var markerPath = Path.Combine(fullRoot, ".claude-setup-workspace.json");
        if (!File.Exists(markerPath) || StorageCleanupService.IsReparsePointPath(markerPath))
            return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(markerPath));
            if (!doc.RootElement.TryGetProperty("application", out var app) ||
                app.GetString() != "claude-environment-setup")
                return false;
        }
        catch { return false; }

        // Only allow draft entries created by Step 3/4 (marker, downloads, private, .setup.lock) with no setup-state.json or machines.
        var allowedDraftEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".claude-setup-workspace.json",
            "downloads",
            "private",
            ".setup.lock"
        };
        foreach (var entry in Directory.EnumerateFileSystemEntries(fullRoot))
        {
            var name = Path.GetFileName(entry);
            if (!allowedDraftEntries.Contains(name))
                return false;
        }
        return true;
    }

    public static string SuggestAvailableVmName(string baseName, IReadOnlyCollection<string>? existingVmNames)
    {
        var clean = Regex.Replace((baseName ?? "Claude-Workspace").Trim(), @"-\d+$", "");
        if (string.IsNullOrWhiteSpace(clean)) clean = "Claude-Workspace";
        var existing = new HashSet<string>(existingVmNames ?? [], StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i <= 99; i++)
        {
            var cand = $"{clean}-{i}";
            if (!existing.Contains(cand)) return cand;
        }
        return $"{clean}-{Guid.NewGuid().ToString("N")[..4]}";
    }

    public static string SuggestAvailableRoot(string currentRoot)
    {
        var trimmed = (currentRoot ?? ProductProfile.DefaultWorkspaceRoot).Trim().TrimEnd('\\');
        var parent = Path.GetDirectoryName(trimmed);
        var leaf = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(leaf))
            return trimmed + "-2";
        var baseLeaf = Regex.Replace(leaf, @"-\d+$", "");
        for (var i = 2; i <= 99; i++)
        {
            var cand = Path.Combine(parent, $"{baseLeaf}-{i}");
            if (!Directory.Exists(cand) || !Directory.EnumerateFileSystemEntries(cand).Any())
                return cand;
        }
        return Path.Combine(parent, $"{baseLeaf}-{Guid.NewGuid().ToString("N")[..4]}");
    }

    public static WizardStepValidationResult ValidateStep(int stepIndex, WizardStepSnapshot s)
    {
        switch (stepIndex)
        {
            case 0:
                if (!s.HostEligible)
                    return new(false, string.IsNullOrWhiteSpace(s.HostBlockerReason)
                        ? "当前宿主机环境尚未满足要求，请先处理当前页提示的待办项后再继续。"
                        : s.HostBlockerReason);
                return new(true);

            case 1:
                try { Paths.ValidateRoot(s.Root); }
                catch (Exception ex) { return new(false, ex.Message); }
                if (!Regex.IsMatch(s.VmName ?? "", "^[a-zA-Z0-9_-]{1,50}$"))
                    return new(false, "虚拟机名称请使用 1–50 位英文字母、数字、短横线或下划线。");
                var minCpu = s.PlatformId == "virtualbox" ? 1 : 2;
                if (s.MemoryMb < 4096 || s.MemoryMb > 32768 || s.CpuCount < minCpu || s.DiskGb < 80 || s.DiskGb > 1024)
                    return new(false, $"请核对内存、CPU 和磁盘分配（至少 4096 MB 内存、{minCpu} 核 CPU、80 GB 磁盘）。");
                var collision = InspectStep2Collision(s.Root, s.VmName!, s.HasCreatedVm, s.CurrentWorkspaceId, s.CurrentVmId, s.ExistingVmNames, s.ExistingVmIdsByName);
                if (collision is not null)
                    return new(false, collision.Message, Collision: collision);
                return new(true);

            case 2:
                if (s.HasCreatedVm) return new(true);
                if (s.IsOfficialIsoDownloadActive)
                    return new(true, "Windows 11 镜像正在后台下载或读取版本，可先前往配置网络节点与账号；开始安装前须等待完成并勾选许可。", ParallelDownloadNotice: true);
                if (string.IsNullOrWhiteSpace(s.IsoPath) || !File.Exists(s.IsoPath))
                    return new(false, "请先选择本机 Windows 11 x64 ISO，或启动微软官网直链下载后再进入下一步。");
                if (!s.MediaLoadedAndMatchesIso)
                    return new(false, "请先点击「读取镜像版本」，核对并选择要安装的 Windows 11 版本后再继续。");
                if (s.SelectedImageBlocked)
                    return new(false, "当前选中的 Windows 镜像版本不受支持（例如家庭中文版不支持所需功能），请改选专业版等合法版本。");
                if (!s.WindowsLicenseChecked)
                    return new(false, "请先勾选确认所选 Windows 镜像的许可与授权后再继续。");
                return new(true);

            case 3:
                if (string.Equals(s.NetworkSource, "稍后配置", StringComparison.Ordinal))
                    return new(true);
                if (!s.HasSelectedNode)
                    return new(false, "请先导入并选中一个最终出口节点（或切换为「稍后配置」）后再进入下一步。");
                if (s.ChainEnabled && !s.HasSelectedUpstreamNode)
                    return new(false, "已开启链式代理，请先选择前置节点后再继续。");
                if (!Regex.IsMatch(s.Country ?? "", "^[A-Z]{2}$"))
                    return new(false, "请确认最终出口国家或地区。");
                try { _ = TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId); }
                catch { return new(false, "请选择有效的节点所在城市时区。"); }
                return new(true);

            case 4:
                var userPattern = s.HasCreatedVm
                    ? @"^[\p{L}\p{N}](?:[\p{L}\p{N}_.-]| [\p{L}\p{N}_.-]){0,19}$"
                    : "^[a-zA-Z][a-zA-Z0-9_-]{0,19}$";
                if (!Regex.IsMatch(s.UserName ?? "", userPattern) || (s.UserName ?? "").Contains("..", StringComparison.Ordinal))
                    return new(false, "请填写有效的虚拟机 Windows 用户名（新建机请使用英文字母开头的 1–20 位字符）。");
                if (!s.UsesMicrosoftGuestAccount && !s.HasUsablePassword && !s.RememberLoadedSecretsWithoutPasswordInput)
                    return new(false, "请填写至少 10 位的独立虚拟机密码（可点击「生成独立密码」）后再进入下一步。");
                return new(true);

            case 5:
                // Full pre-install gate: background ISO download exception NEVER applies to writing disk.
                for (var i = 0; i <= 4; i++)
                {
                    if (i == 2 && !s.HasCreatedVm)
                    {
                        if (s.IsOfficialIsoDownloadActive)
                            return new(false, "微软官方 Windows ISO 仍在后台下载中，请等待下载完成并读取镜像版本后再开始安装。");
                    }
                    var stepRes = ValidateStep(i, s);
                    if (!stepRes.Allowed) return stepRes;
                }
                if (!s.AcceptChangesChecked)
                    return new(false, "开始前请勾选确认本轮安装范围（含新建机防火墙阻断审核日志说明）。");
                return new(true);

            default:
                return new(true);
        }
    }
}
