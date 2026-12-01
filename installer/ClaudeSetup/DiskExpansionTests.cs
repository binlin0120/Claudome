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
            const long expandedC = to - (300 * DiskExpansionLimits.MiB);

            var before = new DiskExpansionPreview(
                "Running", diskPath, diskId, from, 100 * DiskExpansionLimits.GiB, from, 0,
                Pending: false, VolumePending: false, LeaveOff: false,
                VmId: vmId, ConfirmedDiskBytes: from);

            var committedRecord = new DiskExpansionCompletedRecord(vmId, diskPath, diskId, from, to, expandedC, "2026-12-01T12:00:00Z");
            var actualCommittedLive = new DiskExpansionPreview(
                "Running", diskPath, diskId, to, 100 * DiskExpansionLimits.GiB, to, 0,
                Pending: false, VolumePending: false, LeaveOff: false,
                GuestVolumeKnown: true, GuestVolumeBytes: expandedC, GuestPartitionBytes: expandedC,
                VmId: vmId, ConfirmedDiskBytes: to, LastExpansion: committedRecord);

            // Positive 1: lost response after commit, VM running with live C: probe.
            var okLive = DiskExpansionLimits.ResolveFailureReadback(vmId, before, to, actualCommittedLive);
            Assert(okLive.Completed && okLive.DetailMessage.Contains("120 GiB") && okLive.DetailMessage.Contains("当前实测来宾 C 盘"),
                "lost response with live readback was not recognized as committed");

            // Positive 2: lost response after commit, VM already turned off (leaveOff=true), no live C: probe.
            var okOff = DiskExpansionLimits.ResolveFailureReadback(vmId, before, to,
                actualCommittedLive with { State = "Off", GuestVolumeKnown = false, GuestVolumeBytes = 0 });
            Assert(okOff.Completed && okOff.DetailMessage.Contains("提交时验证的来宾 C 盘") && !okOff.DetailMessage.Contains("当前实测来宾 C 盘"),
                "lost response on powered-off VM was not recognized from committed record");

            // Counterexample 1: stale prior expansion record (60 -> 80 GiB) must NOT match 80 -> 120 GiB.
            var staleRecord = committedRecord with { From = 60 * DiskExpansionLimits.GiB, To = from };
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { LastExpansion = staleRecord }, out _),
                "stale prior expansion record falsely matched current operation");

            // Counterexample 2: disk ID mismatch (either in actual VHD or in lastExpansion).
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { DiskId = otherDiskId }, out _),
                "actual diskId mismatch was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { LastExpansion = committedRecord with { DiskId = otherDiskId } }, out _),
                "record diskId mismatch was accepted");

            // Counterexample 3: VM ID mismatch or disk path mismatch.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { VmId = otherVmId }, out _),
                "VM ID mismatch was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { LastExpansion = committedRecord with { DiskPath = otherPath } }, out _),
                "diskPath mismatch was accepted");

            // Counterexample 4: actual VHDX size or confirmedDiskBytes anomaly.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { VhdBytes = 121 * DiskExpansionLimits.GiB }, out _),
                "actual VHDX size mismatch was accepted");
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { ConfirmedDiskBytes = from }, out _),
                "uncommitted confirmedDiskBytes was accepted");

            // Counterexample 5: legacy record missing vmId or diskPath must NOT match as lost-response completion.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { LastExpansion = committedRecord with { VmId = "" } }, out _),
                "legacy record without vmId falsely matched");

            // Counterexample 6: still pending must NOT be treated as committed.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { Pending = true }, out _),
                "pending record was falsely marked completed");

            // Counterexample 7: live guest C: unexpectedly smaller than committed volume must reject.
            Assert(!DiskExpansionLimits.TryMatchCommittedExpansion(vmId, before, to,
                actualCommittedLive with { GuestVolumeBytes = from - (300 * DiskExpansionLimits.MiB) }, out _),
                "live unexpanded guest volume was falsely marked completed");

            // Verify ResolveFailureReadback returns Completed=false on mismatch and preserves recovery guidance.
            var rejected = DiskExpansionLimits.ResolveFailureReadback(vmId, before, to,
                actualCommittedLive with { LastExpansion = staleRecord });
            Assert(!rejected.Completed && rejected.StatusLine.Contains("未确认实际阶段"),
                "mismatched recovery did not preserve warning state");
            return Task.CompletedTask;
        });
    }
}
