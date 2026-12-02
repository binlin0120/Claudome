using System.IO;

namespace ClaudeSetup;

internal static class DiskExpansionTests
{
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("hyperv-disk-expansion-target-positive-integer-bounded", () =>
        {
            const long current = 80 * DiskExpansionLimits.GiB;
            Assert(DiskExpansionLimits.TryTarget(current, "40", out var size) && size == 120 * DiskExpansionLimits.GiB, "wrong absolute target size");
            foreach (var input in new[] { "0", "-5", "1.5", "9223372036854775807", "65536", "", "abc" })
                Assert(!DiskExpansionLimits.TryTarget(current, input, out _), "accepted invalid increase: " + input);
            Assert(!DiskExpansionLimits.TryTarget(current + 512, "10", out _), "accepted non-GiB-aligned current size");
            return Task.CompletedTask;
        });

        await check("hyperv-disk-expansion-estimates-c-volume-and-resume-reached-parity", () =>
        {
            const long from = 80 * DiskExpansionLimits.GiB;
            const long to = 120 * DiskExpansionLimits.GiB;
            const long prePart = from - (300 * DiskExpansionLimits.MiB);
            const long expandedC = to - (300 * DiskExpansionLimits.MiB);

            Assert(DiskExpansionLimits.TryEstimateVolume(prePart, from, to, out var est) &&
                est == expandedC && est < to,
                "estimated C volume did not preserve VHDX vs C distinction");
            Assert(!DiskExpansionLimits.TryEstimateVolume(0, from, to, out _), "accepted zero current volume");
            Assert(!DiskExpansionLimits.TryEstimateVolume(prePart, from, from, out _), "accepted non-increasing target");

            // Same threshold as HyperVWorker.ps1 Test-DiskExpansionGuestReached.
            Assert(!DiskExpansionLimits.IsGuestVolumeReached(prePart, from, to, prePart, prePart), "unexpanded C: falsely marked reached");
            Assert(DiskExpansionLimits.IsGuestVolumeReached(prePart, from, to, expandedC, expandedC), "expanded 119.7 GiB C: missed commit-ready state");
            Assert(!DiskExpansionLimits.IsGuestVolumeReached(0, from, to, expandedC, expandedC), "missing baseline falsely marked reached");

            var basePending = new DiskExpansionPreview(
                "Running", @"D:\Tasks\A\Windows11.vhdx", "11111111-2222-3333-4444-555555555555",
                to, 100 * DiskExpansionLimits.GiB, from, to, Pending: true, VolumePending: true, LeaveOff: false,
                GuestVolumeKnown: true, GuestVolumeBytes: expandedC, GuestPartitionBytes: expandedC,
                VmId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", PendingPartitionBytes: prePart, GuestVolumeReached: false);
            Assert(DiskExpansionLimits.IsResumeCommitReady(basePending), "commit-ready fallback check failed");
            Assert(!DiskExpansionLimits.IsResumeCommitReady(basePending with { GuestVolumeKnown = false }), "unreadable guest marked commit-ready");
            Assert(!DiskExpansionLimits.IsResumeCommitReady(basePending with { GuestVolumeBytes = prePart, GuestPartitionBytes = prePart }), "unexpanded C: marked commit-ready");

            Assert(DiskExpansionLimits.DescribeGuestBlocker("EXPAND_LAYOUT")?.Contains("恢复分区") == true, "missing layout blocker copy");
            Assert(DiskExpansionLimits.DescribeGuestBlocker("EXPAND_ENCRYPTED")?.Contains("BitLocker") == true, "missing encryption blocker copy");
            Assert(DiskExpansionLimits.DescribeGuestBlocker("") is null, "unexpected blocker text for empty code");
            return Task.CompletedTask;
        });

        await check("hyperv-disk-expansion-lost-response-recovery-and-counterexamples", () =>
        {
            const string vmId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
            const string otherVmId = "bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee";
            const string diskPath = @"D:\ClaudomeTasks\Test\machines\VM1\VM1\Windows11.vhdx";
            const string otherPath = @"D:\ClaudomeTasks\Test\machines\VM2\VM2\Windows11.vhdx";
            const string diskId = "11111111-2222-3333-4444-555555555555";
            const string otherDiskId = "99999999-2222-3333-4444-555555555555";
            const long from = 80 * DiskExpansionLimits.GiB;
            const long to = 120 * DiskExpansionLimits.GiB;
            const long prePart = from - (300 * DiskExpansionLimits.MiB);
            const long expandedC = to - (300 * DiskExpansionLimits.MiB);
            const long minPart = prePart + (to - from) - (16 * DiskExpansionLimits.MiB);
            const long minVol = minPart - (16 * DiskExpansionLimits.MiB);

            var beforeRunning = new DiskExpansionPreview(
                "Running", diskPath, diskId, from, 100 * DiskExpansionLimits.GiB, from, 0,
                Pending: false, VolumePending: false, LeaveOff: false,
                GuestVolumeKnown: true, GuestVolumeBytes: prePart, GuestPartitionBytes: prePart,
                VmId: vmId, ConfirmedDiskBytes: from);

            var beforeOff = new DiskExpansionPreview(
                "Off", diskPath, diskId, from, 100 * DiskExpansionLimits.GiB, from, 0,
                Pending: false, VolumePending: false, LeaveOff: true,
                GuestVolumeKnown: false, GuestVolumeBytes: 0, GuestPartitionBytes: 0,
                VmId: vmId, ConfirmedDiskBytes: from);

            var committedRecord = new DiskExpansionCompletedRecord(
                vmId, diskPath, diskId, from, to, expandedC, "2026-12-01T12:00:00Z",
                PrePartitionBytes: prePart, PartitionBytes: expandedC);
            var actualCommittedLive = new DiskExpansionPreview(
                "Running", diskPath, diskId, to, 100 * DiskExpansionLimits.GiB, to, 0,
                Pending: false, VolumePending: false, LeaveOff: false,
                GuestVolumeKnown: true, GuestVolumeBytes: expandedC, GuestPartitionBytes: expandedC,
                VmId: vmId, ConfirmedDiskBytes: to, LastExpansion: committedRecord);

            // Positive 1: lost response after commit, VM running with live C: probe reaching target.
            var okLive = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, actualCommittedLive);
            Assert(okLive.Completed && okLive.DetailMessage.Contains("120 GiB") && okLive.DetailMessage.Contains("当前实测来宾 C 盘"),
                "lost response with live readback was not recognized as committed");

            // Positive 2: exact execution-side threshold boundary (minPart, minVol) must pass.
            var exactBoundary = actualCommittedLive with { GuestPartitionBytes = minPart, GuestVolumeBytes = minVol };
            Assert(DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to, exactBoundary, out _),
                "exact threshold boundary was falsely rejected");
            Assert(DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, exactBoundary).Completed,
                "exact threshold boundary did not resolve as completed");

            // Positive 3: lost response after commit on powered-off VM (before was also Off, relying on persisted PrePartitionBytes).
            var okOff = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeOff, to,
                actualCommittedLive with { State = "Off", GuestVolumeKnown = false, GuestVolumeBytes = 0, GuestPartitionBytes = 0 });
            Assert(okOff.Completed && okOff.DetailMessage.Contains("提交时验证的来宾 C 盘") && !okOff.DetailMessage.Contains("当前实测来宾 C 盘"),
                "lost response on powered-off VM was not recognized from persisted baseline and committed record");

            // Positive 4: VM running but guest channel temporarily unavailable (EXPAND_GUEST_CHANNEL) must still recognize verified commit.
            var okChannel = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to,
                actualCommittedLive with { GuestVolumeKnown = false, GuestVolumeBytes = 0, GuestPartitionBytes = 0, GuestBlocker = "EXPAND_GUEST_CHANNEL" });
            Assert(okChannel.Completed && okChannel.DetailMessage.Contains("来宾管理通道暂不可用"),
                "EXPAND_GUEST_CHANNEL was not distinguished from layout failure");

            // Remediation 1 Case A: live volume 48 MiB short of full expanded target must fail both execution threshold and completion readback.
            var short48M = actualCommittedLive with { GuestVolumeBytes = expandedC - (48 * DiskExpansionLimits.MiB) };
            Assert(!DiskExpansionLimits.IsGuestVolumeReached(prePart, from, to, short48M.GuestPartitionBytes, short48M.GuestVolumeBytes),
                "execution threshold unexpectedly accepted volume 48 MiB short");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to, short48M, out _),
                "TryMatchCommittedExpansion accepted volume 48 MiB short");
            var resShort48M = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, short48M);
            Assert(!resShort48M.Completed && resShort48M.StatusLine.Contains("来宾回读未达标") && resShort48M.DetailMessage.Contains("未达标"),
                "ResolveFailureReadback did not report live readback under-threshold for 48 MiB short volume");

            // Threshold boundary -1 byte on live partition and live volume must both fail.
            var partShort1B = actualCommittedLive with { GuestPartitionBytes = minPart - 1, GuestVolumeBytes = minVol };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to, partShort1B, out _),
                "live partition 1 byte below threshold was accepted");
            Assert(!DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, partShort1B).Completed,
                "live partition 1 byte below threshold resolved as completed");

            var volShort1B = actualCommittedLive with { GuestPartitionBytes = minPart, GuestVolumeBytes = minVol - 1 };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to, volShort1B, out _),
                "live volume 1 byte below threshold was accepted");
            Assert(!DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, volShort1B).Completed,
                "live volume 1 byte below threshold resolved as completed");

            // Remediation 1 Case B: committed record still holding pre-expansion volume must be rejected.
            var preVolRecord = committedRecord with { VolumeBytes = prePart };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = preVolRecord }, out _),
                "committed record with pre-expansion volume was accepted");
            var resPreVol = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = preVolRecord });
            Assert(!resPreVol.Completed && resPreVol.StatusLine.Contains("未确认实际阶段"),
                "pre-expansion committed record was not rejected cleanly");

            // Committed record with unexpanded partition or missing baseline/partition must be rejected.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = committedRecord with { PartitionBytes = prePart } }, out _),
                "committed record with pre-expansion partition was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeOff, to,
                actualCommittedLive with { State = "Off", GuestVolumeKnown = false, LastExpansion = committedRecord with { PrePartitionBytes = 0 } }, out _),
                "powered-off readback without any pre-expansion baseline was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = committedRecord with { PartitionBytes = 0 } }, out _),
                "committed record without PartitionBytes was accepted");

            // Remediation 1 Case C: read-only probe reporting EXPAND_LAYOUT must NOT declare completed,
            // and must preserve committed history while explicitly stating layout verification failed.
            var layoutFailed = actualCommittedLive with
            {
                GuestVolumeKnown = false,
                GuestVolumeBytes = 0,
                GuestPartitionBytes = 0,
                GuestBlocker = "EXPAND_LAYOUT"
            };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to, layoutFailed, out _),
                "EXPAND_LAYOUT probe failure was accepted as completed");
            var resLayout = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, layoutFailed);
            Assert(!resLayout.Completed &&
                resLayout.StatusLine.Contains("来宾布局核验失败") &&
                resLayout.DetailMessage.Contains("EXPAND_LAYOUT") &&
                resLayout.DetailMessage.Contains("提交时验证的来宾 C 盘") &&
                resLayout.DetailMessage.Contains("120 GiB"),
                "EXPAND_LAYOUT readback did not preserve committed history and report layout failure");

            // EXPAND_ENCRYPTED probe failure must also reject completion while preserving history.
            var encryptedFailed = layoutFailed with { GuestBlocker = "EXPAND_ENCRYPTED" };
            var resEnc = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, encryptedFailed);
            Assert(!resEnc.Completed && resEnc.StatusLine.Contains("加密状态核验失败") && resEnc.DetailMessage.Contains("提交时验证的来宾 C 盘"),
                "EXPAND_ENCRYPTED readback did not report encryption verification failure");

            // Legacy task without lastDiskExpansion must not throw and must not claim completed.
            var legacyNoRecord = actualCommittedLive with { LastExpansion = null };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to, legacyNoRecord, out _),
                "missing lastDiskExpansion falsely matched");
            var resLegacy = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to, legacyNoRecord);
            Assert(!resLegacy.Completed && resLegacy.StatusLine.Contains("未确认实际阶段"),
                "legacy task without lastDiskExpansion did not degrade safely");

            // Counterexample 1: stale prior expansion record (60 -> 80 GiB) must NOT match 80 -> 120 GiB.
            var staleRecord = committedRecord with { From = 60 * DiskExpansionLimits.GiB, To = from };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = staleRecord }, out _),
                "stale prior expansion record falsely matched current operation");

            // Counterexample 2: disk ID mismatch (either in actual VHD or in lastExpansion).
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { DiskId = otherDiskId }, out _),
                "actual diskId mismatch was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = committedRecord with { DiskId = otherDiskId } }, out _),
                "record diskId mismatch was accepted");

            // Counterexample 3: VM ID mismatch or disk path mismatch.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { VmId = otherVmId }, out _),
                "VM ID mismatch was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = committedRecord with { DiskPath = otherPath } }, out _),
                "diskPath mismatch was accepted");

            // Counterexample 4: actual VHDX size or confirmedDiskBytes anomaly.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { VhdBytes = 121 * DiskExpansionLimits.GiB }, out _),
                "actual VHDX size mismatch was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { ConfirmedDiskBytes = from }, out _),
                "uncommitted confirmedDiskBytes was accepted");

            // Counterexample 5: legacy record missing vmId or diskPath must NOT match as lost-response completion.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = committedRecord with { VmId = "" } }, out _),
                "legacy record without vmId falsely matched");

            // Counterexample 6: still pending must NOT be treated as committed.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { Pending = true }, out _),
                "pending record was falsely marked completed");

            // Counterexample 7: live guest C: unexpectedly unexpanded must reject.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, beforeRunning, to,
                actualCommittedLive with { GuestVolumeBytes = prePart, GuestPartitionBytes = prePart }, out _),
                "live unexpanded guest volume was falsely marked completed");

            // Verify ResolveFailureReadback returns Completed=false on mismatch and preserves recovery guidance.
            var rejected = DiskExpansionLimits.ResolveFailureReadback(vmId, beforeRunning, to,
                actualCommittedLive with { LastExpansion = staleRecord });
            Assert(!rejected.Completed && rejected.StatusLine.Contains("未确认实际阶段"),
                "mismatched recovery did not preserve warning state");
            return Task.CompletedTask;
        });

        await check("hyperv-disk-expansion-backup-cleanup-guards", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "claudome-backup-guard-" + Guid.NewGuid().ToString("N"));
            try
            {
                var vmDir = Path.Combine(root, "machines", "VM1", "VM1");
                var bakDir = Path.Combine(root, "disk-backups", "VM1");
                Directory.CreateDirectory(vmDir);
                Directory.CreateDirectory(bakDir);
                var activeDisk = Path.Combine(vmDir, "Windows11.vhdx");
                var insideVmBak = Path.Combine(vmDir, "inside.vhdx");
                var validBak = Path.Combine(bakDir, "Windows11-pre-expand-20261202-000000-abcd1234.vhdx");
                var nonVhdx = Path.Combine(bakDir, "notes.txt");
                File.WriteAllText(activeDisk, "active");
                File.WriteAllText(insideVmBak, "inside");
                File.WriteAllText(validBak, "backup");
                File.WriteAllText(nonVhdx, "txt");

                const string vmId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
                const string diskId = "11111111-2222-3333-4444-555555555555";
                const long from = 80 * DiskExpansionLimits.GiB;
                const long to = 90 * DiskExpansionLimits.GiB;
                const long prePart = from - (300 * DiskExpansionLimits.MiB);
                const long expandedC = to - (300 * DiskExpansionLimits.MiB);

                var rec = new DiskExpansionCompletedRecord(vmId, activeDisk, diskId, from, to, expandedC,
                    "2026-12-02T00:00:00Z", prePart, expandedC, validBak, BackupCleanupEligible: true, BackupSizeBytes: 6,
                    RecordId: "rec0123456789abcdef0123456789abc",
                    BackupFsVolumeSerial: "0123456789abcdef",
                    BackupFsFileId: "0123456789abcdef0123456789abcdef",
                    BackupHeaderSha256: new string('a', 64));
                var committed = new DiskExpansionPreview(
                    "Running", activeDisk, diskId, to, 100 * DiskExpansionLimits.GiB, to, 0,
                    Pending: false, VolumePending: false, LeaveOff: false,
                    GuestVolumeKnown: true, GuestVolumeBytes: expandedC, GuestPartitionBytes: expandedC,
                    VmId: vmId, ConfirmedDiskBytes: to, LastExpansion: rec);

                Assert(DiskExpansionLimits.TryBuildBackupCleanupRequest(committed, root, "VM1", out var resolved, out var req) &&
                    req is not null &&
                    string.Equals(resolved, Path.GetFullPath(validBak), StringComparison.OrdinalIgnoreCase) &&
                    req.ExpectedRecordId == rec.RecordId &&
                    req.ExpectedFsVolumeSerial == rec.BackupFsVolumeSerial &&
                    req.ExpectedFsFileId == rec.BackupFsFileId &&
                    req.ExpectedHeaderSha256 == rec.BackupHeaderSha256,
                    "valid completed backup was rejected or missing bound identity fields");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { BackupCleanupEligible = false } }, root, "VM1", out _),
                    "legacy record without verified backup identity allowed one-click deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { BackupFsFileId = "" } }, root, "VM1", out _),
                    "legacy record missing 128-bit FileId allowed one-click deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { RecordId = "" } }, root, "VM1", out _),
                    "legacy record missing RecordId allowed one-click deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { Pending = true }, root, "VM1", out _),
                    "pending expansion allowed backup deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { BackupPath = activeDisk } }, root, "VM1", out _),
                    "active disk was allowed for deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { BackupPath = insideVmBak } }, root, "VM1", out _),
                    "file inside VM directory was allowed for deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { BackupPath = nonVhdx } }, root, "VM1", out _),
                    "non-vhdx file was allowed for deletion");
                Assert(!DiskExpansionLimits.CanDeleteCompletedBackup(committed with { LastExpansion = rec with { BackupPath = Path.Combine(bakDir, "missing.vhdx") } }, root, "VM1", out _),
                    "missing file was allowed for deletion");
            }
            finally
            {
                if (Directory.Exists(root)) try { Directory.Delete(root, true); } catch { }
            }
            return Task.CompletedTask;
        });

        await check("hyperv-gpu-status-formatting-specific-reasons-and-code43-distinction", () =>
        {
            var zeroHost = SetupWindow.FormatGpuSharingStatus(new HyperV.GpuSharingStatus(
                Supported: false, Model: "", Mode: "off", Running: true, ProblemCode: null,
                ReasonCode: "GPU_NO_PARTITIONABLE",
                ReasonDetail: "宿主机未枚举到可由 Hyper-V 分区的显卡（显示设备 1 个，NVIDIA 0 个，可分区 0 个）。"));
            Assert(zeroHost.Contains("可分区 0 个") && !zeroHost.Contains("不满足共享 GPU 的启用条件"),
                "zero-candidate status fell back to generic text");

            var multiHost = SetupWindow.FormatGpuSharingStatus(new HyperV.GpuSharingStatus(
                Supported: false, Model: "", Mode: "off", Running: true, ProblemCode: null,
                ReasonCode: "GPU_MULTIPLE_CANDIDATES",
                ReasonDetail: "检测到 2 张满足条件的 NVIDIA 可分区显卡（RTX 4090、RTX 4070），当前版本仅支持单张目标 NVIDIA 显卡。"));
            Assert(multiHost.Contains("2 张") && multiHost.Contains("仅支持单张"),
                "multiple-candidate status did not distinguish from zero-candidate");

            var driverPath = SetupWindow.FormatGpuSharingStatus(new HyperV.GpuSharingStatus(
                Supported: false, Model: "", Mode: "off", Running: true, ProblemCode: null,
                ReasonCode: "GPU_DRIVER_PATH", ReasonDetail: ""));
            Assert(driverPath.Contains("DriverStore"), "driver path fallback text missing");

            var guestCode43 = SetupWindow.FormatGpuSharingStatus(new HyperV.GpuSharingStatus(
                Supported: false, Model: "NVIDIA GeForce RTX 4090", Mode: "enabled", Running: true, ProblemCode: 43,
                ReasonCode: "", ReasonDetail: ""));
            Assert(guestCode43.Contains("代码 43") && guestCode43.Contains("RTX 4090") && !guestCode43.Contains("可分区 0 个"),
                "guest Code 43 was not kept distinct from host screening");
            return Task.CompletedTask;
        });

        await check("hyperv-resources-validation-rollback-task-save-failure-and-stale-window", async () =>
        {
            var snap = new HyperVResourcesSnapshot("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "Off", 2, 4096, false, 4096, 32768, 2, 8, 4096, 32768);
            Assert(HyperVResourcesLimits.ValidateTarget(snap, 4, 8192) is null, "valid CPU/memory rejected");
            Assert(HyperVResourcesLimits.ValidateTarget(snap, 1, 8192) is not null, "1 CPU accepted for Hyper-V");
            Assert(HyperVResourcesLimits.ValidateTarget(snap, 9, 8192) is not null, "CPU above host max accepted");
            Assert(HyperVResourcesLimits.ValidateTarget(snap, 2, 2048) is not null, "memory below 4096 accepted");
            Assert(HyperVResourcesLimits.ValidateTarget(snap, 2, 65536) is not null, "memory above 32768 accepted");
            var dynSnap = snap with { DynamicMemoryEnabled = true, MinimumMemoryMb = 4096, MaximumMemoryMb = 12288 };
            Assert(HyperVResourcesLimits.ValidateTarget(dynSnap, 2, 16384) is not null, "dynamic memory above max accepted");
            Assert(HyperVResourcesLimits.ValidateTarget(dynSnap, 2, 8192) is null, "valid dynamic startup memory rejected");

            var task = new SessionState { VmId = snap.VmId, SetupFinished = true };
            task.Options.PlatformId = "hyperv";
            task.Options.CpuCount = 2;
            task.Options.MemoryMb = 4096;
            var activeTask = task;

            // 1. Success path updates options and saves task.
            var saved = false;
            var ok = await HyperVResourcesLimits.ApplyAndCommitAsync(
                task, task.VmId, task.Options.WorkspaceId, () => activeTask, 4, 8192,
                (c, m) => Task.FromResult(new HyperVResourcesApplyResult(true, false, "", task.VmId, "Off", 2, 4096, c, m, false, 4096, 32768)),
                _ => { saved = true; });
            Assert(ok.Succeeded && saved && task.Options.CpuCount == 4 && task.Options.MemoryMb == 8192 && task.Options.ManualCpuConfirmed,
                "successful Hyper-V resource commit did not update task state");

            // 2. Task save failure rolls back Hyper-V to previous values and restores in-memory options.
            var rollbackCalled = false;
            var saveFail = await HyperVResourcesLimits.ApplyAndCommitAsync(
                task, task.VmId, task.Options.WorkspaceId, () => activeTask, 6, 12288,
                (c, m) =>
                {
                    if (c == 4 && m == 8192) rollbackCalled = true;
                    return Task.FromResult(new HyperVResourcesApplyResult(true, false, "", task.VmId, "Off", 4, 8192, c, m, false, 4096, 32768));
                },
                _ => throw new IOException("disk full"));
            Assert(!saveFail.Succeeded && saveFail.RolledBack && rollbackCalled && task.Options.CpuCount == 4 && task.Options.MemoryMb == 8192,
                "task save failure did not roll back Hyper-V and restore task options");

            // 3. Rollback failure surfaces exact actual Hyper-V readback values.
            var rbFail = await HyperVResourcesLimits.ApplyAndCommitAsync(
                task, task.VmId, task.Options.WorkspaceId, () => activeTask, 6, 12288,
                (_, _) => Task.FromResult(new HyperVResourcesApplyResult(false, false, "RESOURCES_ROLLBACK_FAILED", task.VmId, "Off", 4, 8192, 6, 8192, false, 4096, 32768)),
                _ => { });
            Assert(!rbFail.Succeeded && !rbFail.RolledBack && rbFail.ActualCpuCount == 6 && rbFail.ActualMemoryMb == 8192 && rbFail.Message.Contains("6 核 / 8192 MB"),
                "rollback failure did not surface actual readback values");

            // 4. Stale dialog rejected before touching Hyper-V when active task switched.
            var otherTask = new SessionState { VmId = "bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee", SetupFinished = true };
            activeTask = otherTask;
            var applyInvoked = false;
            var stale = await HyperVResourcesLimits.ApplyAndCommitAsync(
                task, task.VmId, task.Options.WorkspaceId, () => activeTask, 6, 12288,
                (_, _) => { applyInvoked = true; return Task.FromResult(new HyperVResourcesApplyResult(true, false, "", task.VmId, "Off", 4, 8192, 6, 12288, false, 4096, 32768)); },
                _ => { });
            Assert(!stale.Succeeded && !applyInvoked && stale.Message.Contains("已切换"),
                "stale task window was not rejected before calling Hyper-V");
        });

        await check("hyperv-resources-two-windows-same-workspace-stale-window-blocked-without-writes", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "claudome-res-twowin-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                const string vmId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
                var initial = new SessionState { VmId = vmId, SetupFinished = true, Stage = "初始完成" };
                initial.Options.Root = root;
                initial.Options.VmName = "Claude-VM";
                initial.Options.PlatformId = "hyperv";
                initial.Options.CpuCount = 2;
                initial.Options.MemoryMb = 4096;
                initial.Save();

                // Both Window A and Window B load the same workspace checkpoint from disk.
                var windowA = TaskCheckpointStore.Read(initial.Options.StatePath);
                var windowB = TaskCheckpointStore.Read(initial.Options.StatePath);

                // Track lock span to verify WorkspaceLock wraps: readDiskCheckpoint -> applyHyperV -> saveTask.
                var trace = new List<string>();
                IDisposable TrackLock(SessionState s)
                {
                    var realLock = WorkspaceLock.Acquire(s);
                    trace.Add("lock-acquired");
                    return new ActionDisposable(() => { trace.Add("lock-released"); realLock.Dispose(); });
                }

                // Window B applies and saves first (4 CPU / 8192 MB + stage update).
                var windowBApplyCalls = 0;
                var outcomeB = await HyperVResourcesLimits.ApplyAndCommitAsync(
                    windowB, windowB.VmId, windowB.Options.WorkspaceId, () => windowB, 4, 8192,
                    (c, m) =>
                    {
                        windowBApplyCalls++;
                        trace.Add("apply");
                        return Task.FromResult(new HyperVResourcesApplyResult(true, false, "", vmId, "Off", 2, 4096, c, m, false, 4096, 32768));
                    },
                    s =>
                    {
                        trace.Add("save");
                        s.Stage = "窗口B已更新";
                        s.Save();
                    },
                    acquireWorkspaceLock: () => TrackLock(windowB),
                    readDiskCheckpoint: () =>
                    {
                        trace.Add("read-disk");
                        return TaskCheckpointStore.Read(windowB.Options.StatePath);
                    },
                    requireCurrentCheckpoint: SetupWindow.RequireCurrentCheckpoint);

                Assert(outcomeB.Succeeded && windowBApplyCalls == 1, "Window B apply failed");
                Assert(string.Join(">", trace) == "lock-acquired>read-disk>apply>save>lock-released",
                    "WorkspaceLock did not cover full read->apply->save sequence: " + string.Join(">", trace));

                // Stale Window A (still holding older UpdatedUtc) attempts to write 6 CPU / 12288 MB.
                var windowAApplyCalls = 0;
                var outcomeA = await HyperVResourcesLimits.ApplyAndCommitAsync(
                    windowA, windowA.VmId, windowA.Options.WorkspaceId, () => windowA, 6, 12288,
                    (c, m) =>
                    {
                        windowAApplyCalls++;
                        return Task.FromResult(new HyperVResourcesApplyResult(true, false, "", vmId, "Off", 4, 8192, c, m, false, 4096, 32768));
                    },
                    s => s.Save(),
                    acquireWorkspaceLock: () => WorkspaceLock.Acquire(windowA),
                    readDiskCheckpoint: () => TaskCheckpointStore.Read(windowA.Options.StatePath),
                    requireCurrentCheckpoint: SetupWindow.RequireCurrentCheckpoint);

                Assert(!outcomeA.Succeeded && windowAApplyCalls == 0 && outcomeA.Message.Contains("重新载入"),
                    "stale Window A was not rejected before Hyper-V write");

                // Disk checkpoint must still contain Window B's newer record intact.
                var onDisk = TaskCheckpointStore.Read(initial.Options.StatePath);
                Assert(onDisk.Options.CpuCount == 4 && onDisk.Options.MemoryMb == 8192 && onDisk.Stage == "窗口B已更新",
                    "stale Window A overwrote Window B's saved checkpoint on disk");
            }
            finally
            {
                if (Directory.Exists(root)) try { Directory.Delete(root, true); } catch { }
            }
        });
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
