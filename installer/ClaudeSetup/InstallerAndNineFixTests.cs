using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeSetup;

internal static class InstallerAndNineFixTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task Run(Func<string, Func<Task>, Task> check, string root)
    {
        var work = Path.Combine(root, "nine-fix-and-installer");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);

        await check("nine-fix-auto-handover-a-to-b-single-shot-and-guards", () =>
        {
            const string vm1 = "11111111-1111-1111-1111-111111111111";
            // First time guest-ready is reached while attached to A -> handover allowed.
            Assert(SetupWindow.ShouldAutoHandoverFromAToB("hyperv", guestReady: true, explicitFallbackToA: false,
                isAttachedA: true, isRouteBConnected: false, vm1, "", false), "should trigger first A->B handover");
            // Already switched for this VM -> never loop on subsequent ticks.
            Assert(!SetupWindow.ShouldAutoHandoverFromAToB("hyperv", guestReady: true, explicitFallbackToA: false,
                isAttachedA: true, isRouteBConnected: false, vm1, vm1, false), "must not repeat handover for same VM");
            // Explicit Route A fallback -> must NOT steal back to B.
            Assert(!SetupWindow.ShouldAutoHandoverFromAToB("hyperv", guestReady: true, explicitFallbackToA: true,
                isAttachedA: true, isRouteBConnected: false, vm1, "", false), "must respect explicit A fallback");
            // Before guest-ready (OOBE 4/7) -> must NOT trigger.
            Assert(!SetupWindow.ShouldAutoHandoverFromAToB("hyperv", guestReady: false, explicitFallbackToA: false,
                isAttachedA: true, isRouteBConnected: false, vm1, "", false), "must wait for guest-ready");
            // Closing / shutting down -> must NOT trigger.
            Assert(!SetupWindow.ShouldAutoHandoverFromAToB("hyperv", guestReady: true, explicitFallbackToA: false,
                isAttachedA: true, isRouteBConnected: false, vm1, "", true), "must guard closing/shutdown");
            // Already connected on B -> no-op.
            Assert(!SetupWindow.ShouldAutoHandoverFromAToB("hyperv", guestReady: true, explicitFallbackToA: false,
                isAttachedA: true, isRouteBConnected: true, vm1, "", false), "no-op when already on B");
            return Task.CompletedTask;
        });

        await check("nine-fix-wizard-step-validation-and-step2-collision", () =>
        {
            var dirRoot = Path.Combine(work, "wiz");
            Directory.CreateDirectory(dirRoot);
            var existingTaskDir = Path.Combine(dirRoot, "ExistingTask");
            Directory.CreateDirectory(existingTaskDir);
            JsonFile.Write(Path.Combine(existingTaskDir, "setup-state.json"), new SessionState
            {
                VmId = "22222222-2222-2222-2222-222222222222",
                Options = new SetupOptions { Root = existingTaskDir, VmName = "ExistingVm", WorkspaceId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
            });
            var nonEmptyDir = Path.Combine(dirRoot, "NonEmpty");
            Directory.CreateDirectory(Path.Combine(nonEmptyDir, "downloads"));
            var cleanDir = Path.Combine(dirRoot, "FreshClean");
            var fakeIso = Path.Combine(dirRoot, "win11.iso");
            File.WriteAllText(fakeIso, "iso-stub");

            WizardStepSnapshot MakeSnap(
                bool hostOk = true,
                string? targetRoot = null,
                string vmName = "Fresh-VM",
                bool mediaLoaded = true,
                bool licChecked = true,
                bool officialDl = false,
                bool hasNode = true,
                bool hasPwd = true,
                bool acceptChanges = true,
                IReadOnlyCollection<string>? hostVms = null) =>
                new(
                    HostEligible: hostOk,
                    HostBlockerReason: hostOk ? "" : "Home edition blocked",
                    HasCreatedVm: false,
                    CurrentWorkspaceId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    CurrentVmId: "",
                    Root: targetRoot ?? cleanDir,
                    VmName: vmName,
                    MemoryMb: 4096,
                    CpuCount: 2,
                    DiskGb: 80,
                    PlatformId: "hyperv",
                    IsoPath: fakeIso,
                    IsoSha256: new string('a', 64),
                    MediaLoadedAndMatchesIso: mediaLoaded,
                    SelectedImageBlocked: false,
                    WindowsLicenseChecked: licChecked,
                    IsOfficialIsoDownloadActive: officialDl,
                    NetworkSource: "已有订阅链接",
                    HasSelectedNode: hasNode,
                    ChainEnabled: false,
                    HasSelectedUpstreamNode: false,
                    Country: "KR",
                    TimeZoneId: "Korea Standard Time",
                    UserName: "ClaudeUser",
                    HasUsablePassword: hasPwd,
                    UsesMicrosoftGuestAccount: false,
                    AcceptChangesChecked: acceptChanges,
                    ExistingVmNames: hostVms);

            // Step 0 blocks ineligible host.
            Assert(!WizardStepValidator.ValidateStep(0, MakeSnap(hostOk: false)).Allowed, "step 0 must block ineligible host");
            // Step 1 detects existing setup-state.json collision and offers ExistingTask.
            var rTask = WizardStepValidator.ValidateStep(1, MakeSnap(targetRoot: existingTaskDir));
            Assert(!rTask.Allowed && rTask.Collision?.Kind == Step2CollisionKind.ExistingTask, "step 1 must flag existing task");
            // Step 1 detects non-empty directory with downloads cache (without workspace marker).
            var rNonEmpty = WizardStepValidator.ValidateStep(1, MakeSnap(targetRoot: nonEmptyDir));
            Assert(!rNonEmpty.Allowed && rNonEmpty.Collision?.Kind == Step2CollisionKind.NonEmptyDirectory && rNonEmpty.Message.Contains("Claudome-ISO"), "step 1 must flag non-empty dir with ISO reuse hint");
            // Step 1 allows navigating back & forward on an already-initialized draft workspace (created by Step 3 InspectMedia / Step 4 probe before setup-state.json exists).
            var draftDir = Path.Combine(dirRoot, "DraftInitialized");
            Paths.EnsureWorkspace(draftDir);
            Directory.CreateDirectory(Path.Combine(draftDir, "downloads"));
            Directory.CreateDirectory(Path.Combine(draftDir, "private"));
            Assert(WizardStepValidator.ValidateStep(1, MakeSnap(targetRoot: draftDir)).Allowed, "step 1 must allow initialized draft workspace without setup-state.json");
            // Same WorkspaceId setup-state.json with VmId="" (e.g. returning to Step 2 to rename VM after a collision) must NOT trigger NonEmptyDirectory!
            var retrySameWsDir = Path.Combine(dirRoot, "RetrySameWs");
            Paths.EnsureWorkspace(retrySameWsDir);
            JsonFile.Write(Path.Combine(retrySameWsDir, "setup-state.json"), new SessionState
            {
                VmId = "",
                Options = new SetupOptions { Root = retrySameWsDir, VmName = "Fresh-VM-2", WorkspaceId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }
            });
            Directory.CreateDirectory(Path.Combine(retrySameWsDir, "checkpoints-history"));
            Assert(WizardStepValidator.ValidateStep(1, MakeSnap(targetRoot: retrySameWsDir, vmName: "Fresh-VM-2")).Allowed, "same WorkspaceId draft state must not trigger NonEmptyDirectory");
            // If a foreign machines folder exists in a draft dir without setup-state.json, step 1 still blocks!
            var dirtyDraftDir = Path.Combine(dirRoot, "DirtyDraft");
            Paths.EnsureWorkspace(dirtyDraftDir);
            Directory.CreateDirectory(Path.Combine(dirtyDraftDir, "machines"));
            Assert(!WizardStepValidator.ValidateStep(1, MakeSnap(targetRoot: dirtyDraftDir)).Allowed, "step 1 must block draft dir containing machines folder");
            // Step 1 detects duplicate Hyper-V VM name.
            var rDupVm = WizardStepValidator.ValidateStep(1, MakeSnap(targetRoot: cleanDir, vmName: "Claude-Workspace", hostVms: ["Claude-Workspace"]));
            Assert(!rDupVm.Allowed && rDupVm.Collision?.Kind == Step2CollisionKind.DuplicateVmName && rDupVm.Collision.SuggestedVmName == "Claude-Workspace-2", "step 1 must flag duplicate VM name");
            // Step 2 blocks missing media when not downloading, allows active official download with notice, and Step 5 STILL blocks disk write while downloading!
            Assert(!WizardStepValidator.ValidateStep(2, MakeSnap(mediaLoaded: false, officialDl: false)).Allowed, "step 2 must block unread ISO");
            var rDl = WizardStepValidator.ValidateStep(2, MakeSnap(mediaLoaded: false, licChecked: false, officialDl: true));
            Assert(rDl.Allowed && rDl.ParallelDownloadNotice, "step 2 must allow active official ISO download");
            Assert(!WizardStepValidator.ValidateStep(5, MakeSnap(mediaLoaded: false, licChecked: false, officialDl: true)).Allowed, "step 5 must NEVER allow install start while ISO download is active");
            // Step 3 blocks missing node, Step 4 blocks missing password, Step 5 blocks missing consent.
            Assert(!WizardStepValidator.ValidateStep(3, MakeSnap(hasNode: false)).Allowed, "step 3 must block unselected node");
            Assert(!WizardStepValidator.ValidateStep(4, MakeSnap(hasPwd: false)).Allowed, "step 4 must block missing password");
            Assert(!WizardStepValidator.ValidateStep(5, MakeSnap(acceptChanges: false)).Allowed, "step 5 must block unchecked consent");
            Assert(WizardStepValidator.ValidateStep(5, MakeSnap()).Allowed, "valid full snapshot must pass step 5");
            return Task.CompletedTask;
        });

        await check("nine-fix-consent-scope-versioning-and-invalidation", () =>
        {
            var st = new SessionState
            {
                VmId = "",
                Options = new SetupOptions
                {
                    WorkspaceId = "cccccccccccccccccccccccccccccccc",
                    Root = Path.Combine(work, "ws1"),
                    VmName = "Claude-Workspace",
                    IsoSha256 = new string('1', 64),
                    WindowsImageIndex = 4,
                    AcceptChanges = true,
                    AcceptWindowsLicense = true
                }
            };
            // Legacy AcceptChanges=true without ConsentScope v2 MUST NOT authorize new-VM WFP drop audit!
            Assert(!ConsentScopePolicy.ShouldEnableNewVmBlockAudit(st.Options, resumeNetwork: false), "legacy AcceptChanges=true must not infer v2 audit consent");
            Assert(!ConsentScopePolicy.CanRestoreChangesConsent(st, st.Options.Root, st.Options.VmName), "missing scope record must not auto-restore");

            // Capture v2 consent -> restores cleanly for exact same workspace/root/VM and authorizes new-VM audit.
            st.Options.ConsentScope = ConsentScopePolicy.Capture(st, true, true, authorizeBlockAudit: true);
            Assert(ConsentScopePolicy.ShouldEnableNewVmBlockAudit(st.Options, resumeNetwork: false), "v2 consent must authorize new-VM audit");
            Assert(!ConsentScopePolicy.ShouldEnableNewVmBlockAudit(st.Options, resumeNetwork: true), "resumeNetwork must not run write audit enablement");
            Assert(ConsentScopePolicy.CanRestoreChangesConsent(st, st.Options.Root, st.Options.VmName), "same env must restore changes consent");
            Assert(ConsentScopePolicy.CanRestoreLicenseConsent(st, st.Options.IsoSha256, 4), "same ISO+index must restore license consent");

            // Changing directory, VM name, ISO hash, or image index MUST invalidate affected consent.
            Assert(!ConsentScopePolicy.CanRestoreChangesConsent(st, Path.Combine(work, "ws2"), st.Options.VmName), "different root must invalidate consent");
            Assert(!ConsentScopePolicy.CanRestoreChangesConsent(st, st.Options.Root, "Other-VM"), "different VM name must invalidate consent");
            Assert(!ConsentScopePolicy.CanRestoreLicenseConsent(st, new string('2', 64), 4), "different ISO hash must invalidate license");
            Assert(!ConsentScopePolicy.CanRestoreLicenseConsent(st, st.Options.IsoSha256, 5), "different image index must invalidate license");

            // Already installed VM with windows-started does not force re-checking Windows installation license even if ISO cache removed.
            st.VmId = "33333333-3333-3333-3333-333333333333";
            st.Completed.Add("windows-started");
            Assert(ConsentScopePolicy.CanRestoreLicenseConsent(st, "", 1), "installed VM must not force re-confirming Windows license");
            return Task.CompletedTask;
        });

        await check("nine-fix-host-tun-advisory-states", () =>
        {
            var noTun = new HostNetworkContext(false, false, [], "未检测到宿主 TUN");
            Assert(HostTunAdvisory.Build(noTun, true) is null, "no TUN must return null");
            var withTun = new HostNetworkContext(true, true, ["Meta", "Tailscale"], "检测到宿主 TUN（Meta、Tailscale）");
            var info = HostTunAdvisory.Build(withTun, hasConnectionTimeoutOrFailure: false);
            Assert(info is { IsProminent: false }, "healthy connection with TUN must be non-prominent info");
            var warn = HostTunAdvisory.Build(withTun, hasConnectionTimeoutOrFailure: true);
            Assert(warn is { IsProminent: true } && warn.Message.Contains("虚拟机隔离由 Claudome 自身策略提供"), "timeout with TUN must show prominent guidance");
            return Task.CompletedTask;
        });

        await check("legacy-migration-backup-cleanup-opt-in-safety-and-receipt", () =>
        {
            var caseDir = Path.Combine(work, "legacy-backup-cleanup");
            var appDir = Path.Combine(caseDir, "app");
            var backupDir = Path.Combine(caseDir, "app-legacy-backup-20261128");
            var bogusPrefixDir = Path.Combine(caseDir, "app-legacy-backup-unregistered");
            var wsDir = Path.Combine(caseDir, "ws");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(bogusPrefixDir);
            Directory.CreateDirectory(wsDir);

            var legacyExe = Path.Combine(backupDir, "Claudome.exe");
            File.WriteAllBytes(legacyExe, Encoding.UTF8.GetBytes("LEGACY-0.4.10-EXE-CONTENT"));
            var legacySha = StorageCleanupService.ComputeFileSha256Safe(legacyExe);
            File.WriteAllText(Path.Combine(backupDir, LegacyMigration.LegacyLauncherScriptName), "@echo off");
            File.WriteAllText(Path.Combine(appDir, "Claudome.exe"), "NEW-0.5.1-EXE");
            File.WriteAllText(Path.Combine(wsDir, "setup-state.json"), "{}");
            File.WriteAllText(Path.Combine(bogusPrefixDir, "keep.txt"), "do-not-delete-by-prefix");

            var txId = "abc123def456";
            JsonFile.Write(Path.Combine(backupDir, LegacyMigration.BackupManifestFileName), new
            {
                transactionId = txId,
                createdUtc = DateTime.UtcNow,
                legacyDirectory = appDir,
                legacyProductName = "Claudome",
                legacyVersion = "0.4.10",
                legacyExeSha256 = legacySha
            });
            var receiptPath = Path.Combine(appDir, LegacyMigration.MigrationReceiptFileName);
            JsonFile.Write(receiptPath, new
            {
                transactionId = txId,
                completedUtc = DateTime.UtcNow,
                targetDirectory = appDir,
                previousVersion = "0.4.10",
                previousExeSha256 = legacySha,
                installedVersion = "0.5.1",
                backupDirectory = backupDir,
                legacyLauncherExePath = legacyExe,
                legacyLauncherCmdPath = Path.Combine(backupDir, LegacyMigration.LegacyLauncherScriptName),
                preservedLegacyVmTasks = new[] { new { PlatformId = "virtualbox", VmName = "OldVB" } }
            });

            var ctx = new StorageCleanupContext(
                PlatformId: "windows",
                AppDirectory: appDir,
                TempDirectory: Path.Combine(caseDir, "tmp"),
                WorkspaceRoots: [wsDir],
                SettingsPath: Path.Combine(caseDir, "settings.json"),
                RegistryPath: Path.Combine(caseDir, "registry.json"),
                MigrationReceiptDirectories: [appDir]);

            // 1. Auto rotation MUST NEVER delete legacy migration backups!
            var autoRes = StorageCleanupService.RotateAfterVerifiedSuccess(BackupCategory.LegacyMigrationBackup, appDir, ctx);
            Assert(autoRes.DeletedCount == 0 && Directory.Exists(backupDir), "legacy backup must never auto-clean");

            // 2. While legacy EXE is locked/in-use, Inspect reports InUse & CanSelect=false.
            using (var lockExe = new FileStream(legacyExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var busyReport = StorageCleanupService.Inspect(ctx);
                var busyItem = busyReport.Items.SingleOrDefault(i => i.Category == BackupCategory.LegacyMigrationBackup);
                Assert(busyItem is { Status: CleanupItemStatus.InUse, CanSelect: false }, "locked legacy EXE must block cleanup");
            }

            // 3. After release, Inspect shows exact receipt-verified backup as Cleanable (ignoring bogusPrefixDir).
            var report = StorageCleanupService.Inspect(ctx);
            var legacyItems = report.Items.Where(i => i.Category == BackupCategory.LegacyMigrationBackup).ToList();
            Assert(legacyItems.Count == 1 && legacyItems[0].Status == CleanupItemStatus.Cleanable && legacyItems[0].CanSelect, "verified backup must be cleanable");
            Assert(legacyItems[0].Path.Equals(backupDir, StringComparison.OrdinalIgnoreCase), "only receipt-backed dir listed");

            // 4. Explicit manual cleanup deletes ONLY selected backup, keeps new app, tasks, bogus dir, AND updates receipt!
            var exec = StorageCleanupService.ExecuteManualCleanup([legacyItems[0]], ctx);
            Assert(exec.DeletedCount == 1 && !Directory.Exists(backupDir), "selected legacy backup must be deleted");
            Assert(File.Exists(Path.Combine(appDir, "Claudome.exe")) && File.Exists(Path.Combine(wsDir, "setup-state.json")), "new app and tasks must remain untouched");
            Assert(File.Exists(Path.Combine(bogusPrefixDir, "keep.txt")), "unregistered prefix folder must remain untouched");
            Assert(File.Exists(receiptPath), "migration receipt must be preserved");
            using (var rdoc = JsonDocument.Parse(File.ReadAllText(receiptPath)))
            {
                Assert(rdoc.RootElement.GetProperty("backupCleanup").GetProperty("cleaned").GetBoolean(), "receipt must record backupCleanup.cleaned=true");
                Assert(string.IsNullOrEmpty(rdoc.RootElement.GetProperty("legacyLauncherExePath").GetString()), "dead legacy launcher path must be cleared");
            }
            return Task.CompletedTask;
        });

        await check("installer-lifecycle-downgrade-guard-rollback-mutex-and-mixed-uninstall", async () =>
        {
            var caseDir = Path.Combine(work, "installer-lifecycle");
            Directory.CreateDirectory(caseDir);

            // Build synthetic embedded ZIP payloads for v0.5.1 and v0.5.2.
            (byte[] ZipBytes, EmbeddedPayloadMetadata Meta) BuildPayload(string ver, string exeBody)
            {
                var tmp = Path.Combine(caseDir, "pkg-" + ver);
                Directory.CreateDirectory(tmp);
                var files = new[] { "Claudome.exe", "快速开始-HyperV.txt", "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt" };
                File.WriteAllText(Path.Combine(tmp, "Claudome.exe"), exeBody, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(tmp, "快速开始-HyperV.txt"), "quickstart-" + ver, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(tmp, "PROJECT-LICENSE.txt"), "MIT-" + ver, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(tmp, "Gateway-THIRD-PARTY-NOTICES.txt"), "NOTICES-" + ver, new UTF8Encoding(false));
                var exeSha = StorageCleanupService.ComputeFileSha256Safe(Path.Combine(tmp, "Claudome.exe"));
                var zipPath = Path.Combine(caseDir, $"Claudome-HyperV_{ver}_win-x64.zip");
                if (File.Exists(zipPath)) File.Delete(zipPath);
                using (var zf = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    foreach (var f in files) zf.CreateEntryFromFile(Path.Combine(tmp, f), f);
                }
                var zipBytes = File.ReadAllBytes(zipPath);
                var zipSha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
                return (zipBytes, new EmbeddedPayloadMetadata(ver, "hyperv", "Claudome Hyper-V", Path.GetFileName(zipPath), zipSha, exeSha, files));
            }

            var p51 = BuildPayload("0.5.1", "HYPERV-EXE-0.5.1");
            var p52 = BuildPayload("0.5.2", "HYPERV-EXE-0.5.2");
            var eligibleHost = new MigrationHostCheck(true, "Windows 11 Pro (Build 26300 · x64)", null, "ok");
            var homeHost = LegacyMigration.EvaluateHostEligibility(true, 26300, "CoreCountrySpecific", "Home China", true, true);

            (string ProductName, string Version) MockIdentity(string path)
            {
                var txt = File.ReadAllText(path);
                if (txt.Contains("0.5.1")) return ("Claudome Hyper-V", "0.5.1");
                if (txt.Contains("0.5.2")) return ("Claudome Hyper-V", "0.5.2");
                if (txt.Contains("LEGACY-0.4.10")) return ("Claudome", "0.4.10");
                return ("UnrelatedApp", "1.0.0");
            }

            // 1. Fresh install into Chinese + space path + mixed task/VHDX data preserved!
            var targetDir = Path.Combine(caseDir, "中文 测试 目录");
            Directory.CreateDirectory(Path.Combine(targetDir, "machines", "DemoVM"));
            File.WriteAllText(Path.Combine(targetDir, "setup-state.json"), "{\"VmId\":\"keep\"}");
            File.WriteAllText(Path.Combine(targetDir, "machines", "DemoVM", "disk.vhdx"), "VHDX-DATA");
            var recPath = Path.Combine(caseDir, "install-record.json");
            var startDir = Path.Combine(caseDir, "StartMenu");

            var installRes = await InstallationManager.ExecuteInstallOrUpgradeAsync(
                new MemoryStream(p51.ZipBytes), p51.Meta,
                new InstallOperationOptions(targetDir, CreateStartMenuShortcut: true, CreateDesktopShortcut: false,
                    WriteWindowsRegistry: false, RecordPathOverride: recPath, StartMenuDirectoryOverride: startDir,
                    HostCheckOverride: eligibleHost, BinaryIdentityReader: MockIdentity));
            Assert(installRes.Succeeded && installRes.InstalledVersion == "0.5.1", "fresh install 0.5.1 must succeed");
            Assert(File.Exists(installRes.StartMenuShortcutPath), "Start Menu shortcut must be created");

            // 2. Home edition host blocked BEFORE mutation.
            var homeBlocked = false;
            try
            {
                await InstallationManager.ExecuteInstallOrUpgradeAsync(
                    new MemoryStream(p52.ZipBytes), p52.Meta,
                    new InstallOperationOptions(targetDir, WriteWindowsRegistry: false, RecordPathOverride: recPath,
                        StartMenuDirectoryOverride: startDir, HostCheckOverride: homeHost, BinaryIdentityReader: MockIdentity));
            }
            catch (SetupException) { homeBlocked = true; }
            Assert(homeBlocked && File.ReadAllText(Path.Combine(targetDir, "Claudome.exe")) == "HYPERV-EXE-0.5.1", "Home edition must block without mutating files");

            // 3. Fault injection mid-upgrade to 0.5.2 rolls back cleanly to exact 0.5.1 SHA-256!
            var rolledBack = false;
            try
            {
                await InstallationManager.ExecuteInstallOrUpgradeAsync(
                    new MemoryStream(p52.ZipBytes), p52.Meta,
                    new InstallOperationOptions(targetDir, WriteWindowsRegistry: false, RecordPathOverride: recPath,
                        StartMenuDirectoryOverride: startDir, HostCheckOverride: eligibleHost, BinaryIdentityReader: MockIdentity,
                        FaultInjectionBeforeFileCommit: f => f == "PROJECT-LICENSE.txt" ? throw new IOException("simulated disk error") : Task.CompletedTask));
            }
            catch (SetupException ex) { rolledBack = ex.Message.Contains("已自动完整恢复原程序"); }
            Assert(rolledBack && File.ReadAllText(Path.Combine(targetDir, "Claudome.exe")) == "HYPERV-EXE-0.5.1", "failed upgrade must rollback cleanly to 0.5.1");

            var elsewhere = Path.Combine(caseDir, "unregistered-copy");
            Directory.CreateDirectory(elsewhere);
            File.WriteAllText(Path.Combine(elsewhere, "Claudome.exe"), "other copy");
            var mismatchRejected = false;
            try { InstallationManager.ExecuteUninstall(elsewhere, writeWindowsRegistry: false, recordPathOverride: recPath); }
            catch (SetupException) { mismatchRejected = true; }
            Assert(mismatchRejected && File.Exists(Path.Combine(elsewhere, "Claudome.exe")) &&
                File.Exists(recPath) && File.Exists(installRes.StartMenuShortcutPath), "unregistered uninstall must not affect either copy");

            var damaged = Path.Combine(caseDir, "interrupted-copy");
            Directory.CreateDirectory(damaged);
            File.WriteAllText(Path.Combine(damaged, "Claudome.exe"), "HYPERV-EXE-0.5.1");
            var damagedRecord = Path.Combine(caseDir, "damaged-record.json");
            var recoveryOptions = new InstallOperationOptions(damaged, CreateStartMenuShortcut: false, WriteWindowsRegistry: false,
                RecordPathOverride: damagedRecord, HostCheckOverride: eligibleHost, BinaryIdentityReader: MockIdentity);
            FileStream? lockExe = null;
            var recoveryRequired = false;
            try
            {
                await InstallationManager.ExecuteInstallOrUpgradeAsync(new MemoryStream(p52.ZipBytes), p52.Meta,
                    recoveryOptions with { FaultInjectionBeforeFinalize = () =>
                    {
                        lockExe = new FileStream(Path.Combine(damaged, "Claudome.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("simulated failure after replacement");
                    } });
            }
            catch (SetupException ex) { recoveryRequired = ex.Message.Contains("备份保留"); }
            finally { lockExe?.Dispose(); }
            Assert(recoveryRequired && InstallationManager.HasInterruptedSetup(damaged) &&
                Directory.GetDirectories(damaged, ".claudome-setup-bak-*").Length == 1,
                "incomplete rollback must retain verified recovery material");
            Assert(SelfUpdater.TryGetPendingUpdateBlocker(damaged, out _), "online update must wait for setup recovery");
            var recovered = await InstallationManager.ExecuteInstallOrUpgradeAsync(new MemoryStream(p51.ZipBytes), p51.Meta, recoveryOptions);
            Assert(recovered.Succeeded && recovered.InstalledVersion == "0.5.1" && !InstallationManager.HasInterruptedSetup(damaged),
                "restart the installer to recover before comparing candidate versions");

            var firstInstall = Path.Combine(caseDir, "failed-fresh-install");
            var failedMenu = Path.Combine(caseDir, "failed-start-menu");
            var blockedDesktop = Path.Combine(caseDir, "blocked-desktop");
            File.WriteAllText(blockedDesktop, "not a directory");
            var failedRecord = Path.Combine(caseDir, "failed-record.json");
            var failedInstall = false;
            try
            {
                await InstallationManager.ExecuteInstallOrUpgradeAsync(new MemoryStream(p51.ZipBytes), p51.Meta,
                    new InstallOperationOptions(firstInstall, CreateDesktopShortcut: true, WriteWindowsRegistry: false,
                        RecordPathOverride: failedRecord, StartMenuDirectoryOverride: failedMenu, DesktopDirectoryOverride: blockedDesktop,
                        HostCheckOverride: eligibleHost, BinaryIdentityReader: MockIdentity));
            }
            catch (SetupException) { failedInstall = true; }
            Assert(failedInstall && !File.Exists(Path.Combine(failedMenu, "Claudome.lnk")) &&
                !File.Exists(Path.Combine(firstInstall, "Claudome.exe")) && !File.Exists(failedRecord),
                "failed shortcut creation must restore all installer-owned artifacts");

            // 4. Shared cross-process mutex blocks SelfUpdater while installer holds directory lock!
            using (var dirLock = InstallationManager.AcquireDirectoryMutationLock(targetDir))
            {
                Assert(SelfUpdater.TryGetPendingUpdateBlocker(targetDir, out var blockerMsg) && blockerMsg.Contains("安装器"),
                    "SelfUpdater must respect shared directory mutex");
            }

            // 5. Upgrade to 0.5.2 succeeds, then 0.5.1 installer refuses downgrade!
            var upRes = await InstallationManager.ExecuteInstallOrUpgradeAsync(
                new MemoryStream(p52.ZipBytes), p52.Meta,
                new InstallOperationOptions(targetDir, WriteWindowsRegistry: false, RecordPathOverride: recPath,
                    StartMenuDirectoryOverride: startDir, HostCheckOverride: eligibleHost, BinaryIdentityReader: MockIdentity));
            Assert(upRes.Succeeded && upRes.InstalledVersion == "0.5.2", "upgrade to 0.5.2 must succeed");

            var downgradeBlocked = false;
            try
            {
                await InstallationManager.ExecuteInstallOrUpgradeAsync(
                    new MemoryStream(p51.ZipBytes), p51.Meta,
                    new InstallOperationOptions(targetDir, WriteWindowsRegistry: false, RecordPathOverride: recPath,
                        StartMenuDirectoryOverride: startDir, HostCheckOverride: eligibleHost, BinaryIdentityReader: MockIdentity));
            }
            catch (SetupException ex) { downgradeBlocked = ex.Message.Contains("拒绝降级"); }
            Assert(downgradeBlocked, "older installer must refuse downgrade over 0.5.2");

            // 6. SyncAfterVerifiedOnlineUpdate records 0.5.3 + extra owned file, then safe uninstall removes ONLY owned files and preserves task/VHDX!
            File.WriteAllText(Path.Combine(targetDir, "new-owned-doc.txt"), "owned-by-0.5.3");
            InstallationManager.SyncAfterVerifiedOnlineUpdate(targetDir, "0.5.3", p52.Meta.ExeSha256,
                ["Claudome.exe", "快速开始-HyperV.txt", "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt", "new-owned-doc.txt"],
                writeWindowsRegistry: false, recordPathOverride: recPath);
            var synced = InstallationManager.LoadInstallRecord(recPath);
            Assert(synced?.Version == "0.5.3" && synced.OwnedFiles.ContainsKey("new-owned-doc.txt"), "online update must sync record version and owned files");

            var unRes = InstallationManager.ExecuteUninstall(targetDir, writeWindowsRegistry: false, recordPathOverride: recPath);
            Assert(unRes.Succeeded && unRes.PreservedNonOwnedData && !unRes.DirectoryRemovedBecauseEmpty, "mixed dir uninstall must preserve non-owned data");
            Assert(!File.Exists(Path.Combine(targetDir, "Claudome.exe")) && !File.Exists(Path.Combine(targetDir, "new-owned-doc.txt")), "owned program files must be removed");
            Assert(!File.Exists(installRes.StartMenuShortcutPath), "managed shortcut must be removed");
            Assert(File.Exists(Path.Combine(targetDir, "setup-state.json")) && File.Exists(Path.Combine(targetDir, "machines", "DemoVM", "disk.vhdx")), "task state and VHDX must remain intact after uninstall");
        });

        await check("hyperv-console-permission-preflight-and-vmconnect-runas-fallback", () =>
        {
            var proHost = new HostInfo("Professional", 16L << 30, 8L << 30, 8, true, 26100, null);
            var okFacts = new PlatformFacts("Windows", "x64", "Professional", true, true, 16, false, false, Build: 26100);
            var deniedPreflight = Machine.ReadHyperVPreflight(proHost, okFacts, hasConsolePermissionOverride: false);
            Assert(!deniedPreflight.HasConsolePermission && deniedPreflight.SummaryLine.Contains("尚未生效"),
                "preflight must explicitly warn when Hyper-V console permission is absent in current token");
            var grantedPreflight = Machine.ReadHyperVPreflight(proHost, okFacts, hasConsolePermissionOverride: true);
            Assert(grantedPreflight.HasConsolePermission && grantedPreflight.ConsolePermissionSummary.Contains("Hyper-V 控制台权限"),
                "preflight must report console permission ready when token has access");

            var normalStart = HyperV.BuildVmConnectStartInfo("Claude-Workspace", hasConsoleAccess: true);
            Assert(string.IsNullOrEmpty(normalStart.Verb) && normalStart.ArgumentList.SequenceEqual(["localhost", "Claude-Workspace"]),
                "normal vmconnect launch must not prompt UAC when token already has access");
            var elevatedStart = HyperV.BuildVmConnectStartInfo("Claude-Workspace", hasConsoleAccess: false);
            Assert(string.Equals(elevatedStart.Verb, "runas", StringComparison.OrdinalIgnoreCase) && elevatedStart.ArgumentList.SequenceEqual(["localhost", "Claude-Workspace"]),
                "vmconnect must auto-elevate via runas when standard token lacks Hyper-V Administrators access");
            return Task.CompletedTask;
        });

        await check("apply-route-state-write-guard-blocks-foreign-workspace-overwrite", () =>
        {
            var caseDir = Path.Combine(work, "apply-route-guard");
            var foreignDir = Path.Combine(caseDir, "ForeignTask");
            var draftDir = Path.Combine(caseDir, "NewDraft");
            Paths.EnsureWorkspace(foreignDir);
            Paths.EnsureWorkspace(draftDir);

            // Foreign production task already on disk with a real VmId.
            var existingProd = new SessionState
            {
                VmId = "355f1237-3035-4b66-ae62-d1366ee17f56",
                SetupFinished = true,
                Options = new SetupOptions { Root = foreignDir, VmName = "Claude-Workspace", WorkspaceId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
            };
            existingProd.Save();

            // Uncreated session pointing to foreignDir MUST be blocked from overwriting existingProd.
            var foreignTarget = new SessionState
            {
                VmId = "",
                Options = new SetupOptions { Root = foreignDir, VmName = "Claude-Workspace", WorkspaceId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }
            };
            var blockedDifferentRoot = false;
            try { SetupWindow.ValidateApplyRouteStateWriteTarget(foreignTarget, draftDir); }
            catch (SetupException ex) { blockedDifferentRoot = ex.Message.Contains("已切换到新的任务目录"); }
            Assert(blockedDifferentRoot, "mismatched UI root must block writing to old state root");

            var blockedForeignState = false;
            try { SetupWindow.ValidateApplyRouteStateWriteTarget(foreignTarget, foreignDir); }
            catch (SetupException ex) { blockedForeignState = ex.Message.Contains("已阻止覆写"); }
            Assert(blockedForeignState, "uncreated session must never overwrite foreign setup-state.json with VmId or different WorkspaceId");

            // Same-WorkspaceId uncreated draft is still allowed.
            var sameDraft = new SessionState
            {
                VmId = "",
                Options = new SetupOptions { Root = draftDir, VmName = "Claude-Test", WorkspaceId = "cccccccccccccccccccccccccccccccc" }
            };
            sameDraft.Save();
            SetupWindow.ValidateApplyRouteStateWriteTarget(sameDraft, draftDir);
            return Task.CompletedTask;
        });

        await check("v2board-legacy-ws-path-and-ws-headers-normalize-to-ws-opts", () =>
        {
            var yaml = """
                proxies:
                  - {name: V2BoardDual, type: vmess, server: node1.example, port: 443, uuid: 11111111-2222-3333-4444-555555555555, alterId: 0, cipher: auto, tls: true, network: ws, ws-opts: {path: /v2, headers: {Host: cdn.example}}, ws-path: /v2, ws-headers: {Host: cdn.example}}
                  - {name: LegacyOnly, type: vmess, server: node2.example, port: 80, uuid: 11111111-2222-3333-4444-555555555555, alterId: 0, cipher: auto, network: ws, ws-path: /legacy, ws-headers: {Host: old.example}}
                  - {name: UnsupportedField, type: vmess, server: node3.example, port: 80, uuid: 11111111-2222-3333-4444-555555555555, alterId: 0, cipher: auto, unknown-plugin-flag: true}
                """;
            var parsed = NetworkImport.Parse(yaml);
            Assert(parsed.Nodes.Count == 2 && parsed.Unsupported == 1, $"expected 2 imported + 1 unsupported, got {parsed.Nodes.Count}/{parsed.Unsupported}");
            Assert(!parsed.Nodes[0].Json.Contains("ws-path") && !parsed.Nodes[0].Json.Contains("ws-headers") && parsed.Nodes[0].Json.Contains("\"ws-opts\""),
                "dual V2Board node must strip redundant ws-path/ws-headers and keep canonical ws-opts");
            Assert(parsed.Nodes[1].Json.Contains("\"ws-opts\"") && parsed.Nodes[1].Json.Contains("/legacy") && parsed.Nodes[1].Json.Contains("old.example"),
                "legacy-only ws-path/ws-headers must normalize into ws-opts");

            var rollbackOk = SetupWindow.FormatRouteRollbackMessage(new SetupException("Hyper-V 来宾初始化尚未完成"), restoredOriginalPassed: true);
            Assert(rollbackOk.StartsWith("本次切换新线路未完成，已自动恢复原线路并通过网络复测（当前可继续正常上网）"),
                "rollback success message must reassure user first");
            var rollbackFail = SetupWindow.FormatRouteRollbackMessage(new SetupException("超时"), restoredOriginalPassed: false);
            Assert(rollbackFail.Contains("受控连接已暂停"), "rollback failure must warn controlled connection paused");
            Assert(NetworkImport.SubscriptionUserAgent.Contains("clash", StringComparison.OrdinalIgnoreCase),
                "subscription fetch must send a Clash-compatible User-Agent so V2Board/Xboard servers return standard Clash YAML");
            return Task.CompletedTask;
        });
    }
}
