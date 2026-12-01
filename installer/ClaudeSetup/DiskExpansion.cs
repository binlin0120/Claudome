using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ClaudeSetup;

internal record DiskExpansionCompletedRecord(
    string VmId,
    string DiskPath,
    string DiskId,
    long From,
    long To,
    long VolumeBytes,
    string CompletedUtc = "",
    long PrePartitionBytes = 0,
    long PartitionBytes = 0,
    string BackupPath = "",
    bool BackupCleanupEligible = false,
    long BackupSizeBytes = 0);

internal record DiskExpansionPreview(
    string State,
    string DiskPath,
    string DiskId,
    long VhdBytes,
    long FreeBytes,
    long FromBytes,
    long TargetBytes,
    bool Pending,
    bool VolumePending,
    bool LeaveOff,
    bool GuestVolumeKnown = false,
    long GuestVolumeBytes = 0,
    long GuestPartitionBytes = 0,
    string GuestBlocker = "",
    string VmId = "",
    long PendingPartitionBytes = 0,
    bool GuestVolumeReached = false,
    long ConfirmedDiskBytes = 0,
    DiskExpansionCompletedRecord? LastExpansion = null,
    long VhdFileBytes = 0,
    bool GuestDefaultEncryption = false);

internal record DiskExpansionResult(long VhdBytes, long VolumeBytes, string DiskPath, string State, string BackupPath = "");

internal record DiskExpansionDeleteBackupResult(string DeletedPath, long FreedBytes);

internal record DiskExpansionFailureOutcome(bool Completed, string StatusLine, string DetailMessage);

internal static class DiskExpansionLimits
{
    internal const long GiB = 1L << 30;
    internal const long MiB = 1L << 20;
    internal const long Maximum = 64L << 40;

    internal static bool TryTarget(long current, string added, out long target)
    {
        target = 0;
        if (!long.TryParse(added, out var increase) || increase <= 0 || current <= 0 || current % GiB != 0 ||
            current > Maximum || increase > (Maximum - current) / GiB) return false;
        target = current + increase * GiB;
        return true;
    }

    internal static bool TryEstimateVolume(long baseVolumeOrPartitionBytes, long fromVhdBytes, long targetVhdBytes, out long estimatedVolumeBytes)
    {
        estimatedVolumeBytes = 0;
        if (baseVolumeOrPartitionBytes <= 0 || fromVhdBytes <= 0 || targetVhdBytes <= fromVhdBytes || targetVhdBytes > Maximum)
            return false;
        var delta = targetVhdBytes - fromVhdBytes;
        if (baseVolumeOrPartitionBytes > Maximum - delta) return false;
        estimatedVolumeBytes = baseVolumeOrPartitionBytes + delta;
        return true;
    }

    // Matches HyperVWorker.ps1 Test-DiskExpansionGuestReached byte-for-byte.
    internal static bool IsGuestVolumeReached(long prePartitionBytes, long fromVhdBytes, long targetVhdBytes,
        long actualPartitionBytes, long actualVolumeBytes)
    {
        if (prePartitionBytes <= 0 || fromVhdBytes <= 0 || targetVhdBytes <= fromVhdBytes || targetVhdBytes > Maximum)
            return false;
        var minPartition = prePartitionBytes + (targetVhdBytes - fromVhdBytes) - (16 * MiB);
        return actualPartitionBytes >= minPartition && actualVolumeBytes >= minPartition - (16 * MiB);
    }

    internal static bool IsDefinitiveGuestProbeBlocker(string? blocker) =>
        !string.IsNullOrWhiteSpace(blocker) &&
        !string.Equals(blocker, "EXPAND_GUEST_CHANNEL", StringComparison.OrdinalIgnoreCase);

    internal static bool IsResumeCommitReady(DiskExpansionPreview data) =>
        data.Pending && data.VolumePending && data.GuestVolumeKnown &&
        !IsDefinitiveGuestProbeBlocker(data.GuestBlocker) &&
        (data.GuestVolumeReached ||
         IsGuestVolumeReached(data.PendingPartitionBytes, data.FromBytes, data.TargetBytes, data.GuestPartitionBytes, data.GuestVolumeBytes));

    private static long ResolvePreExpansionPartitionBaseline(DiskExpansionPreview before, DiskExpansionCompletedRecord last)
    {
        var beforeBaseline = before.Pending
            ? before.PendingPartitionBytes
            : (before.GuestVolumeKnown ? before.GuestPartitionBytes : 0);
        var recordedBaseline = last.PrePartitionBytes;
        if (beforeBaseline > 0)
        {
            if (beforeBaseline > before.FromBytes) return 0;
            if (recordedBaseline > 0 && (recordedBaseline > before.FromBytes || recordedBaseline != beforeBaseline))
                return 0;
            return beforeBaseline;
        }
        if (recordedBaseline > 0 && recordedBaseline <= before.FromBytes)
            return recordedBaseline;
        return 0;
    }

    private static bool TryMatchCommittedRecordBase(
        string expectedVmId,
        DiskExpansionPreview before,
        long expectedTargetBytes,
        DiskExpansionPreview actual,
        out DiskExpansionCompletedRecord? matched,
        out long prePartitionBytes)
    {
        matched = null;
        prePartitionBytes = 0;
        if (actual.Pending || actual.VolumePending || actual.LastExpansion is not { } last)
            return false;
        if (!Guid.TryParse(expectedVmId, out var expVm) || expVm == Guid.Empty ||
            !Guid.TryParse(actual.VmId, out var actVm) || actVm != expVm ||
            !Guid.TryParse(last.VmId, out var recVm) || recVm != expVm)
            return false;
        if (string.IsNullOrWhiteSpace(before.DiskPath) || string.IsNullOrWhiteSpace(actual.DiskPath) || string.IsNullOrWhiteSpace(last.DiskPath))
            return false;
        string Norm(string path) => Path.GetFullPath(path);
        if (!string.Equals(Norm(before.DiskPath), Norm(actual.DiskPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Norm(before.DiskPath), Norm(last.DiskPath), StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(before.DiskId) ||
            !string.Equals(before.DiskId, actual.DiskId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(before.DiskId, last.DiskId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (before.FromBytes <= 0 || expectedTargetBytes <= before.FromBytes || expectedTargetBytes > Maximum)
            return false;
        if (last.From != before.FromBytes || last.To != expectedTargetBytes)
            return false;
        if (actual.VhdBytes != expectedTargetBytes || actual.ConfirmedDiskBytes != expectedTargetBytes)
            return false;
        var baseline = ResolvePreExpansionPartitionBaseline(before, last);
        if (baseline <= 0)
            return false;
        if (last.VolumeBytes <= 0 || last.VolumeBytes > expectedTargetBytes)
            return false;
        if (last.PartitionBytes <= 0 || last.PartitionBytes > expectedTargetBytes)
            return false;
        if (!IsGuestVolumeReached(baseline, before.FromBytes, expectedTargetBytes, last.PartitionBytes, last.VolumeBytes))
            return false;
        matched = last;
        prePartitionBytes = baseline;
        return true;
    }

    internal static bool TryMatchCommittedExpansion(
        string expectedVmId,
        DiskExpansionPreview before,
        long expectedTargetBytes,
        DiskExpansionPreview actual,
        out DiskExpansionCompletedRecord? matched)
    {
        matched = null;
        if (!TryMatchCommittedRecordBase(expectedVmId, before, expectedTargetBytes, actual, out var last, out var baseline) || last is null)
            return false;
        if (IsDefinitiveGuestProbeBlocker(actual.GuestBlocker))
            return false;
        if (actual.GuestVolumeKnown)
        {
            if (actual.GuestPartitionBytes <= 0 || actual.GuestPartitionBytes > expectedTargetBytes ||
                actual.GuestVolumeBytes <= 0 || actual.GuestVolumeBytes > expectedTargetBytes ||
                !IsGuestVolumeReached(baseline, before.FromBytes, expectedTargetBytes, actual.GuestPartitionBytes, actual.GuestVolumeBytes))
                return false;
        }
        matched = last;
        return true;
    }

    internal static DiskExpansionFailureOutcome ResolveFailureReadback(
        string expectedVmId,
        DiskExpansionPreview before,
        long expectedTargetBytes,
        DiskExpansionPreview actual)
    {
        if (TryMatchCommittedRecordBase(expectedVmId, before, expectedTargetBytes, actual, out var committed, out var baseline) && committed is not null)
        {
            if (IsDefinitiveGuestProbeBlocker(actual.GuestBlocker))
            {
                var failureTitle = string.Equals(actual.GuestBlocker, "EXPAND_LAYOUT", StringComparison.OrdinalIgnoreCase)
                    ? "当前来宾布局核验失败（EXPAND_LAYOUT）"
                    : string.Equals(actual.GuestBlocker, "EXPAND_ENCRYPTED", StringComparison.OrdinalIgnoreCase)
                        ? "当前来宾加密状态核验失败（EXPAND_ENCRYPTED）"
                        : $"当前来宾核验失败（{actual.GuestBlocker}）";
                var reason = DescribeGuestBlocker(actual.GuestBlocker) ?? actual.GuestBlocker;
                var detail =
                    $"已读到本次扩容的已提交历史记录，但当前只读探测报告{failureTitle}，未确认为最终完成。\n" +
                    $"原 VHDX 容量：{Capacity(actual.VhdBytes)}\n" +
                    $"提交时验证的来宾 C 盘：{Capacity(committed.VolumeBytes)}\n" +
                    $"原盘路径：{actual.DiskPath}\n" +
                    $"原因：{reason}\n" +
                    "请重开「扩容系统盘」或核对来宾分区状态，不要手动再次叠加容量。";
                return new(false, $"已读到本次提交记录，但{failureTitle}，未确认最终完成。", detail);
            }
            if (actual.GuestVolumeKnown &&
                (actual.GuestPartitionBytes <= 0 || actual.GuestPartitionBytes > expectedTargetBytes ||
                 actual.GuestVolumeBytes <= 0 || actual.GuestVolumeBytes > expectedTargetBytes ||
                 !IsGuestVolumeReached(baseline, before.FromBytes, expectedTargetBytes, actual.GuestPartitionBytes, actual.GuestVolumeBytes)))
            {
                var detail =
                    "已读到本次扩容的已提交历史记录，但当前来宾回读未达标（与执行端分区/卷达标阈值不一致），未确认为最终完成。\n" +
                    $"原 VHDX 容量：{Capacity(actual.VhdBytes)}\n" +
                    $"提交时验证的来宾 C 盘：{Capacity(committed.VolumeBytes)}\n" +
                    $"当前实测来宾 C 盘：分区 {Capacity(actual.GuestPartitionBytes)} / 卷 {Capacity(actual.GuestVolumeBytes)}\n" +
                    $"原盘路径：{actual.DiskPath}\n" +
                    "请重开「扩容系统盘」核对实际状态，不要手动再次叠加容量。";
                return new(false, "已读到本次提交记录，但当前来宾回读未达标，未确认最终完成。", detail);
            }
            var liveLine = actual.GuestVolumeKnown
                ? $"\n当前实测来宾 C 盘：{Capacity(actual.GuestVolumeBytes)}"
                : (string.Equals(actual.GuestBlocker, "EXPAND_GUEST_CHANNEL", StringComparison.OrdinalIgnoreCase)
                    ? "\n说明：当前来宾管理通道暂不可用，以上为提交时验证通过的来宾 C 盘容量。"
                    : "");
            var okDetail =
                $"已通过只读回读确认本次系统盘扩容已完成并提交（原操作响应在回传时丢失）。\n" +
                $"原 VHDX 容量：{Capacity(actual.VhdBytes)}\n" +
                $"提交时验证的来宾 C 盘：{Capacity(committed.VolumeBytes)}{liveLine}\n" +
                $"原盘路径：{actual.DiskPath}";
            return new(true, "已通过只读回读确认本次系统盘扩容已完成。", okDetail);
        }
        if (IsResumeCommitReady(actual))
        {
            const string msg = "原 VHDX 与来宾 C 盘均已达到本次目标，尚待完成提交。请重开「扩容系统盘」确认回读并完成提交，不会再次扩大 VHDX 或调整分区。";
            return new(false, msg, msg);
        }
        if (actual.VolumePending)
        {
            const string msg = "虚拟硬盘已扩容，C 盘尚未完成。请重开「扩容系统盘」继续补完 C 盘，不要重新填写增加量。";
            return new(false, msg, msg);
        }
        if (actual.Pending)
        {
            const string msg = "扩容绝对目标已记录，尚未确认原 VHDX 扩大。重开入口可按原目标继续。";
            return new(false, msg, msg);
        }
        if (actual.VhdBytes == before.FromBytes)
        {
            const string msg = "回读显示原虚拟硬盘容量未改变。";
            return new(false, msg, msg);
        }
        const string fallback = "未确认实际阶段；请重开「扩容系统盘」核对，不要手动再次叠加容量。";
        return new(false, fallback, fallback);
    }

    internal static string Capacity(long size) => $"{(double)size / GiB:0.##} GiB";

    internal static bool CanDeleteCompletedBackup(DiskExpansionPreview data, string? taskRoot, string vmName, out string fullBackupPath)
    {
        fullBackupPath = "";
        if (data.Pending || data.VolumePending || data.LastExpansion is not { } last)
            return false;
        if (!last.BackupCleanupEligible)
            return false;
        if (last.From <= 0 || last.To <= last.From || last.VolumeBytes <= 0 ||
            !string.Equals(last.DiskId, data.DiskId, StringComparison.OrdinalIgnoreCase) ||
            last.To != data.VhdBytes ||
            (data.ConfirmedDiskBytes > 0 && last.To != data.ConfirmedDiskBytes))
            return false;
        if (string.IsNullOrWhiteSpace(last.BackupPath) ||
            !string.Equals(Path.GetExtension(last.BackupPath), ".vhdx", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            if (!Path.IsPathFullyQualified(last.BackupPath) || last.BackupPath.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            var full = Path.GetFullPath(last.BackupPath);
            if (!File.Exists(full)) return false;
            var attrs = File.GetAttributes(full);
            if (attrs.HasFlag(FileAttributes.Directory) || attrs.HasFlag(FileAttributes.ReparsePoint))
                return false;
            if (!string.IsNullOrWhiteSpace(data.DiskPath))
            {
                var activeFull = Path.GetFullPath(data.DiskPath);
                if (string.Equals(full, activeFull, StringComparison.OrdinalIgnoreCase))
                    return false;
                var diskDir = (Path.GetDirectoryName(activeFull) ?? "").TrimEnd('\\') + @"\";
                if (diskDir.Length > 1 && full.StartsWith(diskDir, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            if (!string.IsNullOrWhiteSpace(taskRoot) && !string.IsNullOrWhiteSpace(vmName))
            {
                var vmDir = Path.GetFullPath(Path.Combine(taskRoot, "machines", vmName)).TrimEnd('\\') + @"\";
                if (full.StartsWith(vmDir, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            fullBackupPath = full;
            return true;
        }
        catch { return false; }
    }

    internal static string? DescribeGuestBlocker(string? blocker) => blocker switch
    {
        "EXPAND_LAYOUT" => "预检发现来宾 C 盘布局不符合首版扩容要求（例如 C 盘后存在恢复分区或其他阻挡分区、多块磁盘或非 GPT/NTFS）。本程序不会自动移动或删除分区。",
        "EXPAND_ENCRYPTED" => "预检发现来宾 C 盘已启用加密/BitLocker 或无法确认未加密状态。本程序不会自动关闭加密。",
        "EXPAND_GUEST_CHANNEL" => "当前尚未建立只读来宾核验通道（可能仍在开机或需确认来宾密码）；点击确认扩容时将先完成来宾校验，校验不通过不会写盘。",
        _ => null
    };
}

public sealed partial class SetupWindow
{
    private bool diskExpansionActive;
    private string diskExpansionProgressText = "";

    private string? ResolveExpansionPreviewPassword(SessionState target)
    {
        var current = CurrentGuestPassword();
        if (target.Options.HasUsableGuestPassword(current)) return current;
        if (target.Options.Remember && SecretStore.Load(target) is { } saved &&
            target.Options.HasUsableGuestPassword(saved.VmPassword))
            return saved.VmPassword;
        return null;
    }

    private void ShowHyperVResources()
    {
        if (busy || connectingConsole || SharingOperationActive || !state.SetupFinished || state.Options.PlatformId != "hyperv")
        {
            Notice("请先结束当前操作，并载入已完成的 Claudome Hyper-V 专线任务。");
            return;
        }
        var panel = new StackPanel { Margin = new Thickness(24) };
        var menu = new Window
        {
            Title = "资源调整",
            Owner = this,
            Width = 450,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = ModalSurface,
            Foreground = Ink,
            FontFamily = FontFamily,
            Content = panel
        };
        panel.Children.Add(Text("原地扩大当前 Claudome Hyper-V 虚拟机内的 C 盘，继续使用原宿主目录下的原 VHDX，不搬盘、不重装、不改网络与软件。", 13));
        panel.Children.Add(Action("扩容系统盘…", async (_, _) => { menu.Close(); await ShowDiskExpansion(); }, true));
        ShowDecisionDialog(menu);
    }

    internal Window BuildDiskExpansionDialog(
        string vmName,
        DiskExpansionPreview data,
        string? savedPassword,
        out Func<long> getSelectedTarget,
        out Func<string> getBackupPath,
        out Func<string> getEnteredPassword,
        string? taskRoot = null,
        Action<bool, string>? onBackupModeSelected = null,
        Func<string, Task<DiskExpansionDeleteBackupResult>>? onDeleteCompletedBackup = null)
    {
        var needBackup = !data.VolumePending;
        var hardGuestBlocker = data.GuestBlocker is "EXPAND_LAYOUT" or "EXPAND_ENCRYPTED";
        var commitReady = DiskExpansionLimits.IsResumeCommitReady(data);
        var panel = new StackPanel { Margin = new Thickness(24, 16, 24, 12) };
        var dialog = new Window
        {
            Title = "扩容系统盘 · " + vmName,
            Owner = this,
            Width = 610,
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(380, SystemParameters.WorkArea.Height - 44),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = ModalSurface,
            Foreground = Ink,
            FontFamily = FontFamily,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };

        var currentC = data.GuestVolumeKnown
            ? DiskExpansionLimits.Capacity(data.GuestVolumeBytes)
            : (data.State == "Off"
                ? "关机状态（只读预览未私自开机，待核验）"
                : "来宾暂无法回读（待核验）");

        var lastSummary = "";
        if (!data.Pending && data.LastExpansion is { } prev &&
            prev.From > 0 && prev.To > prev.From && prev.VolumeBytes > 0 &&
            string.Equals(prev.DiskId, data.DiskId, StringComparison.OrdinalIgnoreCase) &&
            prev.To == data.VhdBytes &&
            (data.ConfirmedDiskBytes == 0 || prev.To == data.ConfirmedDiskBytes))
        {
            lastSummary = $"\n上次已完成扩容：{DiskExpansionLimits.Capacity(prev.From)} → {DiskExpansionLimits.Capacity(prev.To)}（提交时验证的 C 盘：{DiskExpansionLimits.Capacity(prev.VolumeBytes)}）";
        }

        panel.Children.Add(Text(
            $"目标：虚拟机内的 C 盘（原地扩容，不换虚拟机、不搬目录）\n" +
            $"宿主原 VHDX：{data.DiskPath}\n" +
            $"当前 VHDX 容量：{DiskExpansionLimits.Capacity(data.VhdBytes)} · 宿主卷剩余：{DiskExpansionLimits.Capacity(data.FreeBytes)}\n" +
            $"当前来宾 C 盘：{currentC}{lastSummary}",
            13, false));

        if (DiskExpansionLimits.CanDeleteCompletedBackup(data, taskRoot, vmName, out var completedBackupPath))
        {
            var backupSizeBytes = data.LastExpansion!.BackupSizeBytes > 0
                ? data.LastExpansion.BackupSizeBytes
                : new FileInfo(completedBackupPath).Length;
            var cleanupStatus = Text(
                $"检测到上次扩容前已登记的离线备份：{completedBackupPath}（约 {DiskExpansionLimits.Capacity(backupSizeBytes)}）",
                12);
            Button? cleanupButton = null;
            cleanupButton = Action("清理上次扩容离线备份…", async (_, _) =>
            {
                if (onDeleteCompletedBackup is null) return;
                var answer = MessageBox.Show(
                    dialog,
                    $"请先确认扩容后的虚拟机已正常启动且文件和软件均可用。删除后无法通过该备份回退。\n\n" +
                    $"已登记备份：{completedBackupPath}\n" +
                    $"文件大小：约 {DiskExpansionLimits.Capacity(backupSizeBytes)}\n\n" +
                    "确认后将按任务互斥流程重新核对备份身份与未引用状态，仅删除该登记文件。是否继续？",
                    dialog.Title,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
                if (cleanupButton is not null) cleanupButton.IsEnabled = false;
                cleanupStatus.Text = "正在按任务互斥流程重新核对备份身份并清理…";
                try
                {
                    var deleted = await onDeleteCompletedBackup(completedBackupPath);
                    cleanupStatus.Text = $"已核验身份并清理上次扩容离线备份，释放约 {DiskExpansionLimits.Capacity(deleted.FreedBytes)} 空间。";
                }
                catch (Exception ex)
                {
                    var safe = Redaction.SafeError(ex);
                    cleanupStatus.Text = "未删除备份：" + safe;
                    MessageBox.Show(dialog, safe, dialog.Title);
                }
            });
            panel.Children.Add(cleanupStatus);
            panel.Children.Add(cleanupButton);
        }
        else if (!data.Pending && data.LastExpansion is { } prevWithPath &&
            !string.IsNullOrWhiteSpace(prevWithPath.BackupPath) &&
            string.Equals(prevWithPath.DiskId, data.DiskId, StringComparison.OrdinalIgnoreCase) &&
            prevWithPath.To == data.VhdBytes)
        {
            panel.Children.Add(Text(
                $"上次扩容记录的备份路径：{prevWithPath.BackupPath}（当前无法核验已登记备份身份、已被移动/引用或已清理，未开放一键删除）",
                12));
        }

        if (commitReady)
        {
            panel.Children.Add(Text(
                $"原 VHDX 与来宾 C 盘均已达到本次目标（实测 C 盘：{DiskExpansionLimits.Capacity(data.GuestVolumeBytes)}），尚待完成提交。确认后只回读核验并提交记录，不会再次扩大 VHDX 或调整分区。",
                12));
        }
        else if (data.VolumePending && data.GuestVolumeKnown)
        {
            panel.Children.Add(Text(
                $"虚拟硬盘已扩容，C 盘尚未完成（当前实测 C 盘：{DiskExpansionLimits.Capacity(data.GuestVolumeBytes)}）。继续只核对既定绝对目标并补完来宾 C 盘扩展，不会再次增加容量，也不自动缩回。",
                12));
        }
        else if (data.VolumePending)
        {
            panel.Children.Add(Text(
                "虚拟硬盘已扩容，来宾 C 盘状态待核验（当前未能回读来宾 C 盘）。继续将核对既定绝对目标并按实际状态补完 C 盘或完成提交，不会再次增加容量，也不自动缩回。",
                12));
        }
        else
        {
            panel.Children.Add(Text(
                "只提高原动态 VHDX 的容量上限，再把新增相邻空间扩给来宾 C 盘。VHDX 总容量与来宾 C 盘容量受分区及文件系统开销影响并不完全相等；宿主实际占用随来宾写入增长。",
                12));
        }

        if (DiskExpansionLimits.DescribeGuestBlocker(data.GuestBlocker) is { } blockerText)
            panel.Children.Add(Text(blockerText, 12, false));
        else if (data.GuestDefaultEncryption)
            panel.Children.Add(Text("检测到 Windows 11 默认未启用保护的设备加密（保护关闭且无密钥保护器）；确认扩容后程序将先完成离线备份并核验，再自动无损解密并扩容（耗时约增加 1–3 分钟）。", 12, false));

        if (data.Pending)
        {
            string pendingDetail;
            if (commitReady)
            {
                pendingDetail = $"（C 盘已达到目标，实测 {DiskExpansionLimits.Capacity(data.GuestVolumeBytes)}，待完成提交）";
            }
            else if (data.GuestVolumeKnown && data.PendingPartitionBytes > 0 &&
                DiskExpansionLimits.TryEstimateVolume(data.PendingPartitionBytes, data.FromBytes, data.TargetBytes, out var estFromBaseline))
            {
                pendingDetail = $"（当前实测 C 盘：{DiskExpansionLimits.Capacity(data.GuestVolumeBytes)}；基于扩容前基准预计可用 C 盘：约 {DiskExpansionLimits.Capacity(estFromBaseline)}）";
            }
            else if (data.GuestVolumeKnown)
            {
                pendingDetail = $"（当前实测 C 盘：{DiskExpansionLimits.Capacity(data.GuestVolumeBytes)}；缺少扩容前基准，预计容量待核验）";
            }
            else
            {
                pendingDetail = "（来宾暂无法回读，实际与预计容量待核验）";
            }
            panel.Children.Add(Text(
                $"已记录绝对目标：{DiskExpansionLimits.Capacity(data.FromBytes)} → {DiskExpansionLimits.Capacity(data.TargetBytes)}（锁定原目标，不重复累加）{pendingDetail}",
                12, false));
        }

        var increase = Input("40");
        var targetLabel = Text("", 12, false);
        if (!data.Pending)
        {
            panel.Children.Add(Field("增加量（整数 GiB）", increase));
            panel.Children.Add(targetLabel);
            void UpdateTarget()
            {
                if (!DiskExpansionLimits.TryTarget(data.FromBytes, increase.Text, out var bytes))
                {
                    targetLabel.Text = "请填写有效的正整数 GiB 增加量（总容量不超过 64 TiB）。";
                    return;
                }
                var estimateText = data.GuestVolumeKnown &&
                    DiskExpansionLimits.TryEstimateVolume(data.GuestVolumeBytes, data.FromBytes, bytes, out var estC)
                    ? $"\n扩容后预计可用 C 盘：约 {DiskExpansionLimits.Capacity(estC)}（略小于 VHDX 总容量）"
                    : "\n扩容后预计可用 C 盘：待回读来宾后核验（略小于目标 VHDX 总容量）";
                targetLabel.Text = $"目标 VHDX 容量：{DiskExpansionLimits.Capacity(bytes)}{estimateText}";
            }
            increase.TextChanged += (_, _) => UpdateTarget();
            UpdateTarget();
        }

        var suggestedBackupDir = !string.IsNullOrWhiteSpace(taskRoot)
            ? Path.Combine(taskRoot, "disk-backups", vmName)
            : (!string.IsNullOrWhiteSpace(data.DiskPath) && Path.GetPathRoot(data.DiskPath) is { Length: > 0 } rootDrive
                ? Path.Combine(rootDrive, "Claudome-DiskBackups", vmName)
                : "");
        var autoBackupCheck = new CheckBox
        {
            Content = "扩容前由程序自动创建并校验离线备份（推荐，无需手工复制）",
            IsChecked = true,
            Foreground = Ink,
            Margin = new Thickness(0, 4, 0, 8)
        };
        var autoBackupDirInput = Input(suggestedBackupDir);
        autoBackupDirInput.IsReadOnly = true;
        var backup = Input("");
        backup.IsReadOnly = true;
        var backupConfirmed = new CheckBox
        {
            Content = "这是扩容前创建、位于虚拟机目录之外且经核验可恢复的离线备份",
            Foreground = Ink,
            Margin = new Thickness(0, 5, 0, 12)
        };
        if (needBackup)
        {
            var fileSizeNote = data.VhdFileBytes > 0 ? $"（当前原盘实占约 {DiskExpansionLimits.Capacity(data.VhdFileBytes)}）" : "";
            var autoPanel = new StackPanel();
            autoPanel.Children.Add(Text(
                $"程序将在正常关机后自动只读复制原盘到下方目录{fileSizeNote}并执行 Test-VHD 完整核验，核验通过后才开始扩容；扩容完成并确认系统正常后，可自行删除备份释放空间。",
                12));
            autoPanel.Children.Add(Field("自动离线备份目录", autoBackupDirInput));
            autoPanel.Children.Add(Action("更改备份目录…", (_, _) =>
            {
                var folderPicker = new OpenFolderDialog
                {
                    Title = "选择离线备份存放目录（需位于虚拟机目录之外）"
                };
                if (!string.IsNullOrWhiteSpace(autoBackupDirInput.Text) && Directory.Exists(autoBackupDirInput.Text))
                    folderPicker.InitialDirectory = autoBackupDirInput.Text;
                else if (!string.IsNullOrWhiteSpace(taskRoot) && Directory.Exists(taskRoot))
                    folderPicker.InitialDirectory = taskRoot;
                if (folderPicker.ShowDialog(dialog) == true)
                    autoBackupDirInput.Text = folderPicker.FolderName;
            }));

            var manualPanel = new StackPanel { Visibility = Visibility.Collapsed };
            manualPanel.Children.Add(Text(
                "若你已提前手动复制了离线备份，可在此选择位于虚拟机目录之外的未挂载 VHDX 文件（程序将核对同盘标识、扩容前容量与 VHDX 完整性）。",
                12));
            manualPanel.Children.Add(Field("已有离线备份文件", backup));
            manualPanel.Children.Add(Action("选择备份文件…", (_, _) =>
            {
                var picker = new OpenFileDialog
                {
                    CheckFileExists = true,
                    Multiselect = false,
                    Filter = "Hyper-V 虚拟硬盘 (*.vhdx)|*.vhdx"
                };
                if (!string.IsNullOrWhiteSpace(suggestedBackupDir) && Directory.Exists(suggestedBackupDir))
                    picker.InitialDirectory = suggestedBackupDir;
                else if (!string.IsNullOrWhiteSpace(taskRoot))
                {
                    var backupsRoot = Path.Combine(taskRoot, "disk-backups");
                    if (Directory.Exists(backupsRoot)) picker.InitialDirectory = backupsRoot;
                    else if (Directory.Exists(taskRoot)) picker.InitialDirectory = taskRoot;
                }
                if (picker.ShowDialog(dialog) == true) backup.Text = picker.FileName;
            }));
            manualPanel.Children.Add(backupConfirmed);

            void SyncBackupMode()
            {
                var auto = autoBackupCheck.IsChecked == true;
                autoPanel.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
                manualPanel.Visibility = auto ? Visibility.Collapsed : Visibility.Visible;
            }
            autoBackupCheck.Checked += (_, _) => SyncBackupMode();
            autoBackupCheck.Unchecked += (_, _) => SyncBackupMode();
            SyncBackupMode();

            panel.Children.Add(autoBackupCheck);
            panel.Children.Add(autoPanel);
            panel.Children.Add(manualPanel);
        }

        panel.Children.Add(Text(
            (commitReady
                ? "确认后只执行来宾与宿主只读回读核验并提交完成记录。"
                : data.State == "Running" && !data.VolumePending
                    ? "请先保存虚拟机内正在编辑的工作。核验通过后将正常关机扩盘并重新启动扩展 C 盘；无法正常关机将立即停止，不强制断电。"
                    : data.State == "Off"
                        ? "当前虚拟机已关机：确认后将先正常开机核验来宾 C 盘布局，关机扩盘后再启动完成 C 盘扩展。"
                        : "继续将核对运行中的来宾并完成 C 盘扩展。") +
            (data.LeaveOff ? " 完成后将尝试恢复正常关机；不会强制断电。" : " 完成后保持运行。"),
            12));

        var credentials = new PasswordBox { Margin = new Thickness(0, 0, 0, 12) };
        if (string.IsNullOrEmpty(savedPassword))
        {
            panel.Children.Add(Text("来宾 Windows 管理员密码（仅用于本次受控 PowerShell Direct 通道，不落盘）", 12));
            panel.Children.Add(credentials);
        }

        long selected = data.Pending ? data.TargetBytes : 0;
        var confirmLabel = commitReady ? "确认回读并完成提交" : data.Pending ? "确认并继续本次扩容" : "确认并扩容";
        var confirmButton = Action(confirmLabel, (_, _) =>
        {
            if (hardGuestBlocker)
            {
                MessageBox.Show(dialog, DiskExpansionLimits.DescribeGuestBlocker(data.GuestBlocker) ?? "当前来宾磁盘状态不符合首版扩容要求。", dialog.Title);
                return;
            }
            if (data.Pending) selected = data.TargetBytes;
            else if (!DiskExpansionLimits.TryTarget(data.FromBytes, increase.Text, out selected))
            {
                MessageBox.Show(dialog, "请填写有效的正整数 GiB 增加量。", dialog.Title);
                return;
            }
            var useAutoBackup = needBackup && autoBackupCheck.IsChecked == true;
            if (needBackup && !useAutoBackup && (backupConfirmed.IsChecked != true || !File.Exists(backup.Text)))
            {
                MessageBox.Show(dialog, "请先选择并确认位于虚拟机目录之外的可恢复离线备份。", dialog.Title);
                return;
            }
            if (useAutoBackup && string.IsNullOrWhiteSpace(autoBackupDirInput.Text))
            {
                MessageBox.Show(dialog, "请指定自动离线备份的存放目录。", dialog.Title);
                return;
            }
            if (needBackup)
            {
                var sameDriveAuto = useAutoBackup &&
                    string.Equals(Path.GetPathRoot(autoBackupDirInput.Text), Path.GetPathRoot(data.DiskPath), StringComparison.OrdinalIgnoreCase);
                var requiredBytes = sameDriveAuto && data.VhdFileBytes > 0
                    ? data.VhdFileBytes + (selected - data.FromBytes) + (1L << 30)
                    : (selected - data.FromBytes) + (512L << 20);
                if (data.FreeBytes < requiredBytes)
                {
                    var msg = sameDriveAuto
                        ? $"原盘所在宿主卷剩余空间不足（自动备份约 {DiskExpansionLimits.Capacity(data.VhdFileBytes)} + 扩容增量 {DiskExpansionLimits.Capacity(selected - data.FromBytes)} + 1 GiB 余量）。请先清理空间，或点击「更改备份目录…」将备份放到其他盘。"
                        : "原盘所在宿主卷剩余空间不足（至少需要增加量再加 512 MiB 余量），未开始扩容。";
                    MessageBox.Show(dialog, msg, dialog.Title);
                    return;
                }
            }
            if (string.IsNullOrEmpty(savedPassword) && string.IsNullOrEmpty(credentials.Password))
            {
                MessageBox.Show(dialog, "请输入来宾 Windows 管理员密码。", dialog.Title);
                return;
            }
            onBackupModeSelected?.Invoke(useAutoBackup, useAutoBackup ? autoBackupDirInput.Text.Trim() : "");
            dialog.DialogResult = true;
        }, true);
        confirmButton.IsEnabled = !hardGuestBlocker;

        panel.Children.Add(Row(confirmButton, Action("取消", (_, _) => dialog.DialogResult = false)));

        getSelectedTarget = () => selected;
        getBackupPath = () => autoBackupCheck.IsChecked == true ? "" : backup.Text;
        getEnteredPassword = () =>
        {
            var value = string.IsNullOrEmpty(savedPassword) ? credentials.Password : savedPassword;
            credentials.Clear();
            return value;
        };
        return dialog;
    }

    private async Task ShowDiskExpansion()
    {
        if (busy || !state.SetupFinished || closeAfterPause) return;
        var original = state;
        var savedPassword = ResolveExpansionPreviewPassword(original);
        DiskExpansionPreview? preview = null;
        busy = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await using var backend = new HyperV();
            preview = await backend.InspectDiskExpansion(original, savedPassword, timeout.Token);
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
        finally { busy = false; CompleteCloseAfterPause(); }
        if (preview is null || state != original || closeAfterPause) return;
        if (preview.State is not ("Off" or "Running"))
        {
            Notice("虚拟机当前未处于正常运行或关机状态，请先处理当前状态后再试。");
            return;
        }

        var data = preview;
        var useAutoBackup = !data.VolumePending;
        var backupDirectory = "";
        var dialog = BuildDiskExpansionDialog(
            original.Options.VmName,
            data,
            savedPassword,
            out var getSelectedTarget,
            out var getBackupPath,
            out var getEnteredPassword,
            original.Options.Root,
            (auto, dir) => { useAutoBackup = auto; backupDirectory = dir; },
            async pathToDelete =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var workspaceLock = WorkspaceLock.Acquire(original);
                await using var cleaner = new HyperV();
                return await cleaner.DeleteDiskExpansionBackup(original, pathToDelete, timeout.Token);
            });

        if (ShowDecisionDialog(dialog) != true || state != original || closeAfterPause)
        {
            _ = getEnteredPassword();
            return;
        }

        var selected = getSelectedTarget();
        var backupPath = getBackupPath();
        var password = getEnteredPassword();
        var autoConnect = autoConnectDesktop;
        busy = true;
        diskExpansionActive = true;
        autoConnectDesktop = false;
        void ReportDiskExpansionProgress(string message, int? percent)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            diskExpansionProgressText = message;
            progress.IsIndeterminate = percent is null;
            if (percent is int pct) progress.Value = Math.Clamp(pct, 0, 100);
            var formatted = percent is int v ? $"{message}（{v}%）" : message;
            SetDesktopConnectionStatus(formatted);
            RecordTaskActivity(formatted);
        }
        ReportDiskExpansionProgress(
            useAutoBackup
                ? "步骤 1/5：正在核对虚拟机与自动备份前提（请勿同时操作这台虚拟机）…"
                : "步骤 1/5：正在核对虚拟机与原盘状态（请勿同时操作这台虚拟机）…",
            3);
        try
        {
            using var workspaceLock = WorkspaceLock.Acquire(original);
            await using var backend = new HyperV();
            var result = await backend.ExpandDisk(
                original, password, data, selected, backupPath, CancellationToken.None, useAutoBackup, backupDirectory,
                (msg, pct) => Dispatcher.InvokeAsync(() =>
                {
                    if (diskExpansionActive) ReportDiskExpansionProgress(msg, pct);
                }));
            ReportDiskExpansionProgress("已完成系统盘扩容，并回读确认原 VHDX 与来宾 C 盘容量。", 100);
            var backupSummary = string.IsNullOrWhiteSpace(result.BackupPath)
                ? ""
                : $"\n扩容前离线备份：{result.BackupPath}\n（进入桌面确认文件与软件均正常后，可直接删除该备份释放空间）";
            var reconnectNote = !data.LeaveOff ? "\n点击「确定」后将自动重新连接虚拟机桌面。" : "";
            Notice(
                $"系统盘扩容已完成。\n" +
                $"原 VHDX 容量：{DiskExpansionLimits.Capacity(result.VhdBytes)}\n" +
                $"来宾 C 盘容量：{DiskExpansionLimits.Capacity(result.VolumeBytes)}\n" +
                $"原盘路径：{result.DiskPath}{backupSummary}{reconnectNote}");
        }
        catch (Exception ex)
        {
            ReportDiskExpansionProgress("系统盘扩容响应中断，正在通过只读回读核对实际阶段…", null);
            DiskExpansionFailureOutcome? outcome = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await using var reader = new HyperV();
                var actual = await reader.InspectDiskExpansion(original, password, timeout.Token);
                outcome = DiskExpansionLimits.ResolveFailureReadback(original.VmId, data, selected, actual);
            }
            catch { /* Keep original error if follow-up readback fails. */ }
            if (outcome is { Completed: true })
            {
                ReportDiskExpansionProgress(outcome.StatusLine, 100);
                var reconnectNote = !data.LeaveOff ? "\n点击「确定」后将自动重新连接虚拟机桌面。" : "";
                Notice(outcome.DetailMessage + reconnectNote);
            }
            else
            {
                var status = outcome?.StatusLine ?? "未确认实际阶段；请重开「扩容系统盘」核对，不要手动再次叠加容量。";
                SetDesktopConnectionStatus(status);
                RecordTaskActivity(status);
                Notice(status + "\n\n" + Redaction.SafeError(ex));
            }
        }
        finally
        {
            diskExpansionActive = false;
            diskExpansionProgressText = "";
            progress.IsIndeterminate = false;
            progress.Value = 0;
            autoConnectDesktop = autoConnect && !data.LeaveOff && !closeAfterPause;
            busy = false;
            RecordTaskActivity("");
            CompleteCloseAfterPause();
        }
    }
}
