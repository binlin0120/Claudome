using System.IO;
using System.Net;
using System.Net.Http;
using Claudome.Transport;
namespace ClaudeSetup;

internal static class ThreeItemTests
{
    private static void Assert(bool condition,string message){if(!condition)throw new Exception(message);}
    public static async Task Run(Func<string,Func<Task>,Task> check,string root)
    {
        var result=new UpdateCheckResult(false,null,"","当前已是最新版本");
        await check("update-check-manual-and-background-share-one-request",async()=>
        {
            int calls=0;var pending=new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var coordinator=new UpdateCheckCoordinator(_=>{calls++;return pending.Task;});
            var first=coordinator.CheckAsync(false);var second=coordinator.CheckAsync(true);
            Assert(ReferenceEquals(first,second)&&calls==1,"duplicate update request");
            pending.SetResult(result);Assert((await second).Phase==UpdateCheckPhase.Current,"current state lost");
        });
        await check("update-check-transient-startup-failure-retries-once",async()=>
        {
            int calls=0,delays=0;using var coordinator=new UpdateCheckCoordinator(_=>
                ++calls==1?Task.FromException<UpdateCheckResult>(new HttpRequestException("offline")):Task.FromResult(result),
                (_,_)=>{delays++;return Task.CompletedTask;});
            await coordinator.StartAsync();await coordinator.StartAsync();
            Assert(calls==2&&delays==1&&coordinator.Snapshot.Phase==UpdateCheckPhase.Current,"retry scheduling incorrect");
        });
        await check("update-check-manual-success-cancels-queued-retry",async()=>
        {
            var delayed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);int calls=0;
            using var coordinator=new UpdateCheckCoordinator(_=>++calls==1?Task.FromException<UpdateCheckResult>(new HttpRequestException("offline")):Task.FromResult(result),(_,_)=>delayed.Task);
            var startup=coordinator.StartAsync();await coordinator.CheckAsync(true);delayed.SetResult();await startup;
            Assert(calls==2,"queued retry survived manual success");
        });
        await check("update-check-permanent-errors-do-not-loop",async()=>
        {
            foreach(var error in new Exception[]{new SetupException("bad manifest"),new HttpRequestException("missing",null,HttpStatusCode.NotFound)})
            {
                int calls=0;using var coordinator=new UpdateCheckCoordinator(_=>{calls++;return Task.FromException<UpdateCheckResult>(error);},(_,_)=>throw new Exception("unexpected delay"));
                await coordinator.StartAsync();Assert(calls==1&&coordinator.Snapshot.Phase==UpdateCheckPhase.Failed,"permanent error retried or hidden");
            }
        });
        await check("update-check-two-network-failures-stop-and-retain-update",async()=>
        {
            int calls=0;var manifest=new ReleaseManifest("9.0.0","hyperv-v9.0.0","Claudome-9.0.0.zip",new string('a',64),new string('b',64),"","","hyperv");
            using var coordinator=new UpdateCheckCoordinator(_=>++calls==1?Task.FromResult(new UpdateCheckResult(true,manifest,"","new")):Task.FromException<UpdateCheckResult>(new HttpRequestException("offline")));
            await coordinator.CheckAsync(true);var failed=await coordinator.CheckAsync(true);
            Assert(failed.Phase==UpdateCheckPhase.Failed&&failed.Result?.HasUpdate==true,"network error cleared known update");
            calls=0;using var twice=new UpdateCheckCoordinator(_=>{calls++;return Task.FromException<UpdateCheckResult>(new HttpRequestException("offline"));},(_,_)=>Task.CompletedTask);
            await twice.StartAsync();Assert(calls==2,"network failures looped");
        });
        await check("update-check-exit-cancels-delayed-retry",async()=>
        {
            int calls=0;var coordinator=new UpdateCheckCoordinator(_=>{calls++;return Task.FromException<UpdateCheckResult>(new HttpRequestException("offline"));});
            var task=coordinator.StartAsync();coordinator.Dispose();await task;Assert(calls==1,"retry ran after exit");
        });
        await check("shared-drive-real-files-and-boundary",()=>
        {
            var dir=Path.Combine(root,"shared-drive-files");Directory.CreateDirectory(dir);
            using var files=new SharedDriveFiles(dir);
            foreach(var path in new[]{"..\\outside","\\..\\outside","C:\\secret","\\\\host\\share","a:stream","NUL.txt","folder\\..\\outside"})
                Assert(files.Execute(new("open",Path:path,Access:0x120089)).Error!=0,"unsafe path accepted: "+path);
            var create=files.Execute(new("create",Path:"\\中文 file.txt",Access:0x1f01ff));Assert(create.Error==0,"create failed "+create.Error);
            byte[] content=System.Text.Encoding.UTF8.GetBytes("host and guest share one file");
            Assert(files.Execute(new("write",create.Handle,Data:content)).Error==0,"write failed");
            Assert(files.Execute(new("flush",create.Handle)).Error==0,"flush failed");
            var rename=files.Execute(new("rename",create.Handle,Destination:"\\renamed.txt"));Assert(rename.Error==0,"rename failed: "+rename.Error);
            Assert(files.Execute(new("read",create.Handle,Count:content.Length)).Data!.SequenceEqual(content),"read differs");
            Assert(files.Execute(new("close",create.Handle)).Error==0,"close failed");
            Assert(File.ReadAllBytes(Path.Combine(dir,"renamed.txt")).SequenceEqual(content),"host content differs");
            Assert(files.Execute(new("read",create.Handle,Count:1)).Error==6,"stale handle survived close");
            var outside=Path.Combine(root,"outside-share");Directory.CreateDirectory(outside);
            var external=Path.Combine(outside,"sentinel.txt");File.WriteAllText(external,"sentinel");
            var junction=Path.Combine(dir,"linked-folder");
            var psi=new System.Diagnostics.ProcessStartInfo("pwsh"){UseShellExecute=false,CreateNoWindow=true};
            foreach(var arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-Command",
                "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:TEST_JUNCTION -Target $env:TEST_OUTSIDE | Out-Null"})psi.ArgumentList.Add(arg);
            psi.Environment["TEST_JUNCTION"]=junction;psi.Environment["TEST_OUTSIDE"]=outside;
            using(var link=System.Diagnostics.Process.Start(psi)!)
                Assert(link.WaitForExit(15000)&&link.ExitCode==0,"could not create local junction fixture");
            Assert((File.GetAttributes(junction)&FileAttributes.ReparsePoint)!=0,"test junction not created");
            Assert(files.Execute(new("open",Path:"\\linked-folder\\sentinel.txt",Access:0x120089)).Error!=0,"junction followed");
            Assert(File.ReadAllText(external)=="sentinel","external file changed");
            return Task.CompletedTask;
        });
        await check("shared-drive-reports-distinct-stable-file-ids-and-volume-serial",()=>
        {
            var dir=Path.Combine(root,"shared-drive-fileids");Directory.CreateDirectory(dir);
            using var files=new SharedDriveFiles(dir);
            var vol=files.Execute(new("volume"));
            Assert(vol.Error==0&&vol.VolumeSerial!=0,"volume reply missing non-zero VolumeSerial");
            var rootStat=files.Execute(new("stat",Path:"\\"));
            Assert(rootStat.Error==0&&rootStat.Entry is {IndexNumber:>0},"root directory missing non-zero IndexNumber");
            var mkDir=files.Execute(new("create",Path:"\\lo_video",Access:0x120089,Options:1));
            Assert(mkDir.Error==0&&mkDir.Entry is {IndexNumber:>0},$"subdirectory create/IndexNumber failed (error={mkDir.Error}, id={mkDir.Entry?.IndexNumber})");
            var dirId=mkDir.Entry!.IndexNumber;
            Assert(dirId!=rootStat.Entry!.IndexNumber,"subdirectory IndexNumber collided with root");
            var f1=files.Execute(new("create",Path:"\\lo_video\\a.txt",Access:0x1f01ff));
            var f2=files.Execute(new("create",Path:"\\lo_video\\b.txt",Access:0x1f01ff));
            Assert(f1.Error==0&&f1.Entry is {IndexNumber:>0}&&f2.Error==0&&f2.Entry is {IndexNumber:>0},"files missing non-zero IndexNumber");
            var id1=f1.Entry!.IndexNumber;
            var id2=f2.Entry!.IndexNumber;
            Assert(new[]{rootStat.Entry.IndexNumber,dirId,id1,id2}.Distinct().Count()==4,"distinct entries did not report distinct IndexNumbers");
            Assert(files.Execute(new("info",f1.Handle)).Entry!.IndexNumber==id1,"info IndexNumber differed from create");
            Assert(files.Execute(new("stat",Path:"\\lo_video\\a.txt")).Entry!.IndexNumber==id1,"stat IndexNumber differed from create");
            var listed=files.Execute(new("list",mkDir.Handle,Path:""));
            Assert(listed.Error==0&&listed.Entries!.Single(e=>e.Name=="a.txt").IndexNumber==id1&&listed.Entries!.Single(e=>e.Name=="b.txt").IndexNumber==id2,"directory listing IndexNumbers did not match handle info");
            Assert(files.Execute(new("rename",f1.Handle,Destination:"\\lo_video\\a-renamed.txt")).Error==0,"rename failed");
            Assert(files.Execute(new("info",f1.Handle)).Entry!.IndexNumber==id1,"IndexNumber changed across rename");
            Assert(files.Execute(new("close",f1.Handle)).Error==0&&files.Execute(new("close",f2.Handle)).Error==0&&files.Execute(new("close",mkDir.Handle)).Error==0,"close failed");
            return Task.CompletedTask;
        });
        await check("shared-drive-creates-an-empty-child-without-adopting-existing-directories",()=>
        {
            var workspace=Path.Combine(root,"share-task-A");Directory.CreateDirectory(workspace);
            var privateDir=Path.Combine(workspace,"private");Directory.CreateDirectory(privateDir);
            File.WriteAllText(Path.Combine(privateDir,"secret.txt"),"private");
            var occupied=Path.Combine(workspace,SharedDriveFiles.FolderName);Directory.CreateDirectory(occupied);
            File.WriteAllText(Path.Combine(occupied,"customer.txt"),"do not share");
            var home=Path.Combine(root,"share-task-broker");
            using var runtime=new SharedDriveRuntime(home);
            Assert(runtime.Files is null&&!runtime.Enabled&&!Directory.Exists(Path.Combine(home,"Files")),"share was created before activation");
            runtime.EnsureFolder(workspace);
            var share=Path.Combine(workspace,SharedDriveFiles.FolderName+" (2)");
            Assert(runtime.Files==share&&!Directory.EnumerateFileSystemEntries(share).Any(),"did not create a fresh task child");
            using var files=runtime.OpenFolder();
            Assert(files.Execute(new("stat",Path:"\\..\\private\\secret.txt")).Error!=0,"task private directory was exposed");
            Assert(files.Execute(new("stat",Path:"\\customer.txt")).Error!=0,"existing folder was exposed");
            Assert(File.ReadAllText(Path.Combine(occupied,"customer.txt"))=="do not share","existing file was changed");
            return Task.CompletedTask;
        });
        await check("shared-drive-reuses-one-task-folder-and-rejects-path-replacement",()=>
        {
            var first=Path.Combine(root,"share-original-task");Directory.CreateDirectory(first);
            var second=Path.Combine(root,"share-other-task");Directory.CreateDirectory(second);
            var home=Path.Combine(root,"share-restart-broker");
            var expected=Path.Combine(first,SharedDriveFiles.FolderName);
            using(var runtime=new SharedDriveRuntime(home))
            {
                runtime.EnsureFolder(first);
                Assert(runtime.Files==expected,"first task was not used");
                File.WriteAllText(Path.Combine(expected,"persistent.txt"),"same file");
                using var opened=runtime.OpenFolder();
                try{Directory.Move(first,first+"-renamed");throw new Exception("active share did not pin its parent");}
                catch(IOException){}
            }
            using(var runtime=new SharedDriveRuntime(home))
            {
                runtime.EnsureFolder(second);
                Assert(runtime.Files==expected&&File.ReadAllText(Path.Combine(expected,"persistent.txt"))=="same file","restart or task switch relocated the share");
                Assert(!Directory.Exists(Path.Combine(second,SharedDriveFiles.FolderName)),"created a second shared directory");
            }
            Directory.Move(expected,expected+"-original");
            Directory.CreateDirectory(expected);
            File.WriteAllText(Path.Combine(expected,"not-consented.txt"),"unrelated");
            using(var runtime=new SharedDriveRuntime(home))
            {
                Assert(runtime.FolderIssue() is not null&&!runtime.Enabled,"replacement directory was accepted");
                try{runtime.EnsureFolder(second);throw new Exception("replacement was silently adopted");}
                catch(UnauthorizedAccessException){}
                Assert(File.ReadAllText(Path.Combine(expected,"not-consented.txt"))=="unrelated","replacement file was changed");
            }
            return Task.CompletedTask;
        });
        await check("shared-drive-does-not-adopt-or-delete-old-prototype-data",()=>
        {
            var home=Path.Combine(root,"share-prototype-broker");
            var old=Path.Combine(home,"Files");Directory.CreateDirectory(old);
            var sentinel=Path.Combine(old,"prototype.txt");File.WriteAllText(sentinel,"keep");
            File.WriteAllBytes(Path.Combine(home,"grants.bin"),SecretStore.Protect(System.Text.Encoding.UTF8.GetBytes("{\"Enabled\":true,\"Grants\":[]}")));
            using var runtime=new SharedDriveRuntime(home);
            Assert(runtime.Files is null&&!runtime.Enabled&&File.ReadAllText(sentinel)=="keep","prototype data was adopted or deleted");
            return Task.CompletedTask;
        });
        await check("shared-drive-cloud-sync-root-is-rejected",()=>
        {
            var original=Environment.GetEnvironmentVariable("OneDrive");
            var cloud=Path.Combine(root,"fake-cloud");Directory.CreateDirectory(cloud);
            try{Environment.SetEnvironmentVariable("OneDrive",cloud);try{SharedDriveFiles.ValidateLocalRoot(cloud);throw new Exception("cloud accepted");}catch(UnauthorizedAccessException){}}
            finally{Environment.SetEnvironmentVariable("OneDrive",original);}
            return Task.CompletedTask;
        });
        await check("shared-drive-mountmgr-policy-and-drive-normalization",()=>
        {
            Assert(SharedDriveMountPolicy.SelectMountPoint([@"C:\"])==@"\\.\S:","did not select MountMgr S: when free");
            Assert(SharedDriveMountPolicy.SelectMountPoint([@"C:\",@"S:\"])==@"\\.\Z:","did not fall back to MountMgr Z: when S: busy");
            Assert(SharedDriveMountPolicy.SelectMountPoint([@"C:\",@"\\.\S:",@"Z:\"])==@"\\.\Y:","did not avoid occupied MountMgr S:/Z:");
            Assert(SharedDriveMountPolicy.NormalizeReportedDrive(@"\\.\S:")=="S:","MountMgr S: not normalized");
            Assert(SharedDriveMountPolicy.NormalizeReportedDrive("Z:")=="Z:","plain drive altered");
            return Task.CompletedTask;
        });
        await check("shared-drive-volume-security-and-reparse-guard",()=>
        {
            var scoped=SharedDriveMountPolicy.BuildVolumeSecuritySddl("S-1-5-21-1000-2000-3000-1001");
            Assert(scoped=="O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;S-1-5-21-1000-2000-3000-1001)" && !scoped.Contains("WD"),"scoped volume SDDL invalid: "+scoped);
            Assert(SharedDriveMountPolicy.BuildVolumeSecuritySddl("S-1-5-18")=="O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)","SYSTEM SID duplicated");
            Assert(SharedDriveMountPolicy.BuildVolumeSecuritySddl(null)=="O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)","null SID SDDL invalid");
            var invalid=false;try{SharedDriveMountPolicy.BuildVolumeSecuritySddl("not-a-sid");}catch(Exception){invalid=true;}
            Assert(invalid,"malformed SID accepted");

            var junctionBase=Path.Combine(root,"share-junction-base");
            var realTarget=Path.Combine(junctionBase,"target");
            var linkDir=Path.Combine(junctionBase,"link");
            Directory.CreateDirectory(realTarget);
            var mk=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",$"/c mklink /J \"{linkDir}\" \"{realTarget}\""){CreateNoWindow=true,UseShellExecute=false})!;
            mk.WaitForExit(5000);
            Assert(mk.ExitCode==0,"mklink junction failed");
            Assert(!SharedDriveMountPolicy.HasReparsePointInHierarchy(Path.Combine(realTarget,"status.json")),"clean path flagged as reparse");
            Assert(SharedDriveMountPolicy.HasReparsePointInHierarchy(Path.Combine(linkDir,"status.json")),"junction child not blocked");
            return Task.CompletedTask;
        });
        await check("shared-drive-mirror-status-survives-reparse-or-io-failure",()=>
        {
            var mirrorRoot=Path.Combine(root,"share-mirror-resilience");
            var safeDir=Path.Combine(mirrorRoot,"safe");
            var realDir=Path.Combine(mirrorRoot,"real");
            var linkDir=Path.Combine(mirrorRoot,"link");
            var blockedDir=Path.Combine(mirrorRoot,"blocked");
            Directory.CreateDirectory(safeDir);
            Directory.CreateDirectory(realDir);
            Directory.CreateDirectory(Path.Combine(blockedDir,"status.json"));
            var mk=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",$"/c mklink /J \"{linkDir}\" \"{realDir}\""){CreateNoWindow=true,UseShellExecute=false})!;
            mk.WaitForExit(5000);
            Assert(mk.ExitCode==0,"mklink mirror junction failed");
            Assert(SharedDriveMountPolicy.TryWriteMirrorStatus(Path.Combine(safeDir,"status.json"),"{\"state\":\"mounted\"}"), "valid mirror write failed");
            Assert(!SharedDriveMountPolicy.TryWriteMirrorStatus(Path.Combine(linkDir,"status.json"),"{\"state\":\"mounted\"}"), "reparse mirror must be skipped");
            Assert(!File.Exists(Path.Combine(realDir,"status.json")),"wrote through reparse point");
            Assert(!SharedDriveMountPolicy.TryWriteMirrorStatus(Path.Combine(blockedDir,"status.json"),"{\"state\":\"mounted\"}"), "blocked mirror threw instead of returning false");
            return Task.CompletedTask;
        });
        await check("hyperv-guest-ready-wait-timeout-cancel-auth-and-winrm-wake", async () =>
        {
            var calls = new List<(int Attempt, int TimeoutMs, bool WakeWinRm)>();
            await Deployment.WaitForHyperVGuestReadyAsync((attempt, to, wake, ct) =>
            {
                calls.Add((attempt, to, wake));
                return Task.FromResult(attempt >= 1 ? HyperVGuestStatus.Ready : HyperVGuestStatus.SessionUnavailable);
            }, null, TimeSpan.FromSeconds(5), CancellationToken.None, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.Zero);
            Assert(calls.Count == 2 && calls[0] == (0, 10000, false) && calls[1] == (1, 12000, true), "unexpected wake progression");

            // Fast-skip probes (<fastSkipThreshold, simulating Heartbeat=NoContact) must NOT trigger premature WinRM wake.
            var skipCalls = new List<(int Attempt, int TimeoutMs, bool WakeWinRm)>();
            await Deployment.WaitForHyperVGuestReadyAsync(async (attempt, to, wake, ct) =>
            {
                skipCalls.Add((attempt, to, wake));
                if (attempt == 2) await Task.Delay(35, ct);
                return attempt >= 3 ? HyperVGuestStatus.Ready : HyperVGuestStatus.SessionUnavailable;
            }, null, TimeSpan.FromSeconds(5), CancellationToken.None, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(25));
            Assert(skipCalls.Count == 4 &&
                   skipCalls[0] == (0, 10000, false) &&
                   skipCalls[1] == (1, 10000, false) &&
                   skipCalls[2] == (2, 10000, false) &&
                   skipCalls[3] == (3, 12000, true), "fast-skip Heartbeat probes prematurely triggered WinRM wake");

            var authFailed = false;
            try
            {
                await Deployment.WaitForHyperVGuestReadyAsync((_, _, _, _) => Task.FromResult(HyperVGuestStatus.CredentialsRejected),
                    null, TimeSpan.FromSeconds(5), CancellationToken.None, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
            }
            catch (SetupException ex) { authFailed = ex.Message.Contains("凭据"); }
            Assert(authFailed, "credentials rejection did not stop immediately");

            var timedOut = false;
            try
            {
                await Deployment.WaitForHyperVGuestReadyAsync((_, _, _, _) => Task.FromResult(HyperVGuestStatus.SessionUnavailable),
                    null, TimeSpan.FromMilliseconds(30), CancellationToken.None, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5));
            }
            catch (SetupException ex) { timedOut = ex.Message.Contains("来宾未登录或工具尚未就绪"); }
            Assert(timedOut, "timeout did not raise expected setup error");

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceled = false;
            try
            {
                await Deployment.WaitForHyperVGuestReadyAsync((_, _, _, _) => Task.FromResult(HyperVGuestStatus.SessionUnavailable),
                    null, TimeSpan.FromSeconds(5), cts.Token, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
            }
            catch (OperationCanceledException) { canceled = true; }
            Assert(canceled, "cancellation was not propagated");
        });
        await check("hyperv-login-wait-and-egress-failure-checks", async () =>
        {
            var attempts = 0;
            var loginCallbacks = 0;
            var loginHandoff = new UserAction("先登录虚拟机 Windows 桌面", ["登录虚拟机后继续"], "guest-login");
            var result = await Deployment.WaitForHyperVLoginAsync(() =>
            {
                attempts++;
                if (attempts < 2) throw new HandoffException(loginHandoff);
                return Task.FromResult("ok");
            }, () => { loginCallbacks++; return Task.CompletedTask; }, TimeSpan.FromSeconds(2), CancellationToken.None, TimeSpan.FromMilliseconds(1));
            Assert(result == "ok" && attempts == 2 && loginCallbacks == 1, "unlogged-in login wait did not retry cleanly");

            using var cts = new CancellationTokenSource();
            var cancelCaught = false;
            try
            {
                await Deployment.WaitForHyperVLoginAsync(() =>
                {
                    cts.Cancel();
                    throw new HandoffException(loginHandoff);
                }, () => Task.CompletedTask, TimeSpan.FromSeconds(5), cts.Token, TimeSpan.FromMilliseconds(1));
            }
            catch (OperationCanceledException) { cancelCaught = true; }
            Assert(cancelCaught, "login wait did not honor cancellation");

            var state = new SessionState { VmId = "355f1237-3035-4b66-ae62-d1366ee17f56", Options = new() { WorkspaceId = "e6b50f518bc549048241a7e80f554b66" } };
            using var badRunId = System.Text.Json.JsonDocument.Parse("""{"schema":2,"runId":"wrong","vmId":"355f1237-3035-4b66-ae62-d1366ee17f56","workspaceId":"e6b50f518bc549048241a7e80f554b66","networkPassed":true}""");
            var rejectedStale = false;
            try { GuestEvidence.RequireCurrent(badRunId.RootElement, state, "expected-run"); }
            catch (SetupException) { rejectedStale = true; }
            Assert(rejectedStale, "stale validation result with wrong runId was accepted");

            using var failedEgress = System.Text.Json.JsonDocument.Parse("""{"schema":2,"runId":"expected-run","vmId":"355f1237-3035-4b66-ae62-d1366ee17f56","workspaceId":"e6b50f518bc549048241a7e80f554b66","networkPassed":false,"clashRuntimePassed":true,"exitCode":"COUNTRY_MISMATCH","code":"EXIT_MISMATCH"}""");
            GuestEvidence.RequireCurrent(failedEgress.RootElement, state, "expected-run");
            Assert(!failedEgress.RootElement.GetProperty("networkPassed").GetBoolean() &&
                   failedEgress.RootElement.GetProperty("exitCode").GetString() == "COUNTRY_MISMATCH", "egress failure status not preserved");
        });
        await check("validation-bundle-and-winrm-init-invariants", () =>
        {
            var worker = Catalog.EmbeddedText("HyperVWorker.ps1");
            Assert(worker.Contains("'sync-validation-bundle'") &&
                   worker.Contains("'Validate.ps1','Integrations.ps1','BrowserAudit.ps1','NetworkAudit.ps1'") &&
                   worker.Contains("Always rebuild and verify validation-input.json"), "validation bundle sync contract missing");
            var init = Catalog.EmbeddedText("HyperVInitialize.ps1");
            Assert(init.Contains("DelayedAutoStart") && init.Contains("sc.exe config WinRM start= auto") &&
                   init.Contains("IP:127.0.0.1") && init.Contains("IP:::1"), "WinRM loopback or non-delayed startup missing");
            return Task.CompletedTask;
        });
        await check("hyperv-audio-mic-profiles-defaults-and-16by9-geometry", () =>
        {
            var opts = new SetupOptions { PlatformId = "hyperv" };
            Assert(!opts.AutoLogonGuest && !opts.AudioPlaybackEnabled && !opts.MicrophoneEnabled && !opts.NeedsHyperVEnhancedAudioSession,
                "new autologon/audio/mic options must default off with Basic Session default");

            var vmId = "355f1237-3035-4b66-ae62-d1366ee17f56";
            var basic = HyperVRdpConnectionProfile.CreateVerifiedBasic(vmId);
            Assert(!basic.EnhancedMode && basic.Pcb == vmId && basic.AudioRedirectionMode == 2 && !basic.AudioCaptureRedirectionMode,
                "Basic profile altered");

            var playbackOnly = HyperVRdpConnectionProfile.CreateVerifiedEnhancedAudio(vmId, audioPlayback: true, audioCapture: false);
            Assert(playbackOnly.EnhancedMode && playbackOnly.Pcb == vmId + ";EnhancedMode=1" &&
                   playbackOnly.AudioRedirectionMode == 0 && !playbackOnly.AudioCaptureRedirectionMode &&
                   !playbackOnly.RedirectDrives && !playbackOnly.RedirectPrinters && !playbackOnly.RedirectPorts &&
                   !playbackOnly.RedirectSmartCards && !playbackOnly.RedirectPosDevices && !playbackOnly.RedirectDevices &&
                   !playbackOnly.RedirectDynamicDevices && !playbackOnly.RedirectDynamicDrives && !playbackOnly.RedirectClipboard &&
                   playbackOnly.DisableCredentialsDelegation && playbackOnly.SmartSizing,
                "Playback-only Enhanced Audio profile leaked non-audio redirection");

            var micOnly = HyperVRdpConnectionProfile.CreateVerifiedEnhancedAudio(vmId, audioPlayback: false, audioCapture: true);
            Assert(micOnly.EnhancedMode && micOnly.AudioRedirectionMode == 2 && micOnly.AudioCaptureRedirectionMode && !micOnly.RedirectDrives,
                "Mic-only profile did not keep playback independent");

            var bothOff = HyperVRdpConnectionProfile.CreateVerifiedEnhancedAudio(vmId, audioPlayback: false, audioCapture: false);
            Assert(!bothOff.EnhancedMode && bothOff.Pcb == vmId && bothOff.AudioRedirectionMode == 2 && !bothOff.AudioCaptureRedirectionMode,
                "Disabling both audio and mic did not fall back to Basic profile");

            var fit = HyperVRdpDisplayGeometry.ComputeForSource(1280, 720, 1920, 1080);
            Assert(fit.IsSource16By9 && Math.Abs(fit.Bounds.Width / fit.Bounds.Height - 16.0 / 9.0) < 0.02, "16:9 scaling broken");

            var ext17Msg = HyperVRdpConsoleHost.DescribeEnhancedAudioFallback(3, "ext=17:session ended");
            Assert(ext17Msg.Contains("ext=17") && ext17Msg.Contains("Windows 26300 + GPU-P") && ext17Msg.Contains("保留原有共享 GPU 配置"), "ext=17 GPU-P conflict diagnostic missing");
            var genericMsg = HyperVRdpConsoleHost.DescribeEnhancedAudioFallback(2308, "ext=7:closed");
            Assert(genericMsg.Contains("已自动回退基础会话") && !genericMsg.Contains("ext=17"), "generic fallback message wrong");
            return Task.CompletedTask;
        });
        await check("hyperv-admx-audio-policy-and-lsa-autologon-invariants", () =>
        {
            var clipPolicy = Catalog.EmbeddedText("HyperVClipboardPolicy.ps1");
            Assert(clipPolicy.Contains("AllowAudioPlayback") && clipPolicy.Contains("AllowAudioCapture") &&
                   clipPolicy.Contains("fDisableCam = [int](-not $AllowAudioPlayback)") &&
                   clipPolicy.Contains("fDisableAudioCapture = [int](-not $AllowAudioCapture)") &&
                   clipPolicy.Contains("fDisableCameraRedir = 1") && clipPolicy.Contains("fDisableCdm = 1") &&
                   clipPolicy.Contains("fDisableCpm = 1"),
                "HyperVClipboardPolicy.ps1 missing unified TerminalServer.admx keys (including fDisableCpm)");

            var integrations = Catalog.EmbeddedText("Integrations.ps1");
            Assert(integrations.Contains("AllowAudioPlayback") && integrations.Contains("AllowAudioCapture") &&
                   integrations.Contains("fDisableCam=") && integrations.Contains("fDisableCameraRedir=1") &&
                   integrations.Contains("fDisableCpm=1") &&
                   integrations.Contains("Restart-Service -Name 'TermService' -Force") &&
                   integrations.Contains("31c5ce94259d4006a9e4#"),
                "Integrations.ps1 missing unified redirection policy or safe TermService reload");

            var worker = Catalog.EmbeddedText("HyperVWorker.ps1");
            Assert(worker.Contains("'set-audio-policy'") && worker.Contains("fDisableCameraRedir=1") &&
                   worker.Contains("fDisableCpm=1") &&
                   worker.Contains("Restart-Service -Name 'TermService' -Force") &&
                   worker.Contains("$needsTermServiceReload=($policyChanged -or (-not $hasActiveEnhanced))") &&
                   worker.Contains("31c5ce94259d4006a9e4#") &&
                   worker.Contains("UmRdpService") &&
                   worker.Contains("31c5ce94259d4006a9e4") &&
                   worker.Contains("'set-autologon'") && worker.Contains("LsaStorePrivateData") &&
                   worker.Contains("HasDefaultPassword") &&
                   worker.Contains("Remove-ItemProperty -Path $winlogon -Name DefaultPassword"),
                "HyperVWorker.ps1 missing audio/printer policy, idempotent TermService policy reload, or LSA autologon readback guarantees");
            return Task.CompletedTask;
        });
        await check("autologon-offline-revoke-blocked-until-online-readback", () =>
        {
            var offlineRevoke = AutoLogonSyncGate.Decide(wasEnabled: true, wasPendingSync: false, wantEnabled: false, onlineVerified: false);
            Assert(offlineRevoke.Outcome == AutoLogonSyncOutcome.BlockOfflineRevoke && offlineRevoke.FinalAutoLogonGuest,
                "offline autologon revoke must be blocked instead of falsely marking disabled");

            var legacyPendingRevoke = AutoLogonSyncGate.Decide(wasEnabled: false, wasPendingSync: true, wantEnabled: false, onlineVerified: false);
            Assert(legacyPendingRevoke.Outcome == AutoLogonSyncOutcome.BlockOfflineRevoke && legacyPendingRevoke.FinalPendingSync,
                "legacy pending revoke must require online readback");

            var onlineRevoke = AutoLogonSyncGate.Decide(wasEnabled: true, wasPendingSync: false, wantEnabled: false, onlineVerified: true);
            Assert(onlineRevoke.Outcome == AutoLogonSyncOutcome.AllowVerifiedDisable && !onlineRevoke.FinalAutoLogonGuest && !onlineRevoke.FinalPendingSync,
                "verified online autologon revoke did not clear state");

            var offlineEnable = AutoLogonSyncGate.Decide(wasEnabled: false, wasPendingSync: false, wantEnabled: true, onlineVerified: false);
            Assert(offlineEnable.Outcome == AutoLogonSyncOutcome.AllowPendingEnable && offlineEnable.FinalAutoLogonGuest && offlineEnable.FinalPendingSync,
                "offline enable should remain allowed as explicit pending sync");
            return Task.CompletedTask;
        });
        await check("audio-mic-revoke-guest-failure-reconnect-failure-and-sticky-fallback", async () =>
        {
            // 1. GuestApplied=false must fail online verification even when JSON parses cleanly.
            var unapplied = HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":false,"guestError":"VM_NOT_RUNNING","audioPlayback":true,"microphone":false}""");
            Assert(unapplied.Valid && !unapplied.IsOnlineVerified(true, false) && unapplied.GuestError == "VM_NOT_RUNNING",
                "GuestApplied=false passed online audio verification");
            var applied = HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":true,"guestError":"","audioPlayback":true,"microphone":false}""");
            Assert(applied.IsOnlineVerified(true, false) && !applied.IsOnlineVerified(true, true),
                "online audio status target matching broken");

            // 2. Revoking mic when guest write fails MUST disconnect old capture session FIRST and keep PolicyPendingSync=true.
            var events = new List<string>();
            var revokeGuestFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: true, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: true, togglePlayback: false,
                disconnectOldSession: () => { events.Add("disconnect"); return Task.FromResult(true); },
                applyPolicy: (a, m) => { events.Add($"policy:{a},{m}"); return Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":false,"guestError":"GUEST_POLICY_APPLY_FAILED","audioPlayback":true,"microphone":false}""")); },
                reconnectDesktop: (a, m) => { events.Add($"reconnect:{a},{m}"); return Task.FromResult(new AudioReconnectOutcome(true, false, 0, "", CaptureActive: false)); });
            Assert(events.Count == 3 && events[0] == "disconnect" && events[1] == "policy:True,False" && events[2] == "reconnect:True,False" &&
                   !revokeGuestFail.Succeeded && revokeGuestFail.PolicyPendingSync && revokeGuestFail.OldSessionDisconnected &&
                   revokeGuestFail.IsStickyNotice && revokeGuestFail.StatusMessage.Contains("撤销待同步"),
                "mic revoke did not disconnect first or hid guest policy write failure");

            // 3. Revoking mic when reconnect fails MUST still ensure capture session is disconnected and report error.
            var discCount = 0;
            var revokeReconnectFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: true, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: true, togglePlayback: false,
                disconnectOldSession: () => { discCount++; return Task.FromResult(true); },
                applyPolicy: (a, m) => Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":true,"audioPlayback":true,"microphone":false}""")),
                reconnectDesktop: (_, _) => throw new SetupException("rdp reconnect failed"));
            Assert(discCount >= 2 && !revokeReconnectFail.Succeeded && revokeReconnectFail.OldSessionDisconnected && revokeReconnectFail.IsStickyNotice,
                "mic revoke reconnect failure did not guarantee capture session cleanup");

            // 4. Enabling with Enhanced Fallback where policy revert fails must NOT swallow error; must mark PolicyPendingSync=true.
            var fallbackRevertFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: true,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) =>
                {
                    if (a) return Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":true,"audioPlayback":true,"microphone":false}"""));
                    throw new SetupException("guest unreachable during revert");
                },
                reconnectDesktop: (_, _) => Task.FromResult(new AudioReconnectOutcome(true, true, 3, "ext=17:driver failed")));
            Assert(fallbackRevertFail.FallbackToBasic && !fallbackRevertFail.FinalAudio && !fallbackRevertFail.FinalMic &&
                   fallbackRevertFail.PolicyPendingSync && fallbackRevertFail.IsStickyNotice &&
                   fallbackRevertFail.StatusMessage.Contains("ext=17") && fallbackRevertFail.StatusMessage.Contains("待同步"),
                "enhanced fallback swallowed policy revert failure");

            // 5. Post-OnLoginComplete immediate drop must fail ConfirmEnhancedStabilityAsync; stable session must pass.
            var immediateDropTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () => { await Task.Delay(25); immediateDropTcs.TrySetResult(false); });
            var dropped = await HyperVRdpConsoleHost.ConfirmEnhancedStabilityAsync(
                immediateDropTcs.Task, () => true, TimeSpan.FromMilliseconds(250), CancellationToken.None);
            Assert(!dropped, "immediate drop after OnLoginComplete was not caught");

            var stableTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stayedUp = await HyperVRdpConsoleHost.ConfirmEnhancedStabilityAsync(
                stableTcs.Task, () => true, TimeSpan.FromMilliseconds(40), CancellationToken.None);
            Assert(stayedUp, "stable enhanced session did not pass stability window");

            // 6. Sticky fallback notice must survive background GPU hints and clear only on explicit user action.
            var sticky = new StickyDesktopNoticeState();
            var s1 = sticky.Resolve("增强音频会话被来宾显示驱动中止（ext=17）", isSticky: true);
            var s2 = sticky.Resolve("桌面连接已打开。若登录画面黑屏，可在「更多 → 共享 GPU」运行修复。");
            Assert(s1 == s2 && sticky.HasSticky && s2.Contains("ext=17"), "background GPU hint overwrote sticky fallback notice");
            var s3 = sticky.Resolve("正在重新连接桌面…", clearSticky: true);
            Assert(!sticky.HasSticky && s3 == "正在重新连接桌面…", "explicit user action did not clear sticky notice");
        });
        await check("audio-enable-failure-rolls-back-host-and-guest-policy", async () =>
        {
            // HostEnhanced/HvSocket must also be verified when enabling audio or microphone.
            var hostOffGuestOn = HyperV.ParseAudioHostStatus("""{"hostEnhanced":false,"hvSocket":true,"guestApplied":true,"guestError":"","audioPlayback":true,"microphone":false}""");
            Assert(hostOffGuestOn.Valid && !hostOffGuestOn.IsOnlineVerified(true, false),
                "enabling audio passed online verification while hostEnhanced=false");

            // Regression 1: Host policy written (hostEnhanced=true), guest apply fails -> must roll back host+guest to (prevAudio, prevMic) and verify readback.
            var calls1 = new List<(bool Audio, bool Mic)>();
            var reconnectCalls1 = 0;
            var hostWrittenGuestFailed = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: true,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) =>
                {
                    calls1.Add((a, m));
                    if (a || m)
                        return Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":false,"guestError":"GUEST_POLICY_APPLY_FAILED","audioPlayback":true,"microphone":false}"""));
                    return Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":false,"hvSocket":true,"guestApplied":true,"guestError":"","audioPlayback":false,"microphone":false}"""));
                },
                reconnectDesktop: (_, _) => { reconnectCalls1++; return Task.FromResult(new AudioReconnectOutcome(true, false, 0, "")); });
            Assert(calls1.Count == 2 && calls1[0] == (true, false) && calls1[1] == (false, false) && reconnectCalls1 == 0 &&
                   !hostWrittenGuestFailed.Succeeded && !hostWrittenGuestFailed.FinalAudio && !hostWrittenGuestFailed.FinalMic &&
                   !hostWrittenGuestFailed.PolicyPendingSync && hostWrittenGuestFailed.IsStickyNotice &&
                   hostWrittenGuestFailed.StatusMessage.Contains("已回滚"),
                "enable guest failure did not roll back mutated host policy with readback");

            // Regression 2A: Guest partial write / readback mismatch AND rollback also fails -> must persist PolicyPendingSync=true.
            var calls2 = new List<(bool Audio, bool Mic)>();
            var readbackMismatchRevertFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: false, wantAudio: true, wantMic: true,
                hadActiveEnhancedSession: true, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) =>
                {
                    calls2.Add((a, m));
                    if (m)
                        return Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":false,"guestError":"GUEST_POLICY_READBACK_MISMATCH","audioPlayback":true,"microphone":true}"""));
                    return Task.FromResult(HyperV.ParseAudioHostStatus("""{"hostEnhanced":true,"hvSocket":true,"guestApplied":false,"guestError":"GUEST_REVERT_UNREACHABLE","audioPlayback":true,"microphone":false}"""));
                },
                reconnectDesktop: (_, _) => throw new Exception("reconnect should not run after policy failure"));
            Assert(calls2.Count == 2 && calls2[0] == (true, true) && calls2[1] == (true, false) &&
                   !readbackMismatchRevertFail.Succeeded && readbackMismatchRevertFail.FinalAudio && !readbackMismatchRevertFail.FinalMic &&
                   readbackMismatchRevertFail.PolicyPendingSync && readbackMismatchRevertFail.IsStickyNotice &&
                   readbackMismatchRevertFail.StatusMessage.Contains("待同步"),
                "enable readback mismatch with failed rollback did not retain PolicyPendingSync");

            // Regression 2B: Enable policy throws mid-write AND rollback also throws -> must persist PolicyPendingSync=true.
            var calls3 = new List<(bool Audio, bool Mic)>();
            var throwBoth = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: false, wantMic: true,
                hadActiveEnhancedSession: false, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) =>
                {
                    calls3.Add((a, m));
                    throw new SetupException(m ? "guest write failed mid-way" : "guest rollback timeout");
                },
                reconnectDesktop: (_, _) => throw new Exception("reconnect should not run after throw"));
            Assert(calls3.Count == 2 && calls3[0] == (false, true) && calls3[1] == (false, false) &&
                   !throwBoth.Succeeded && !throwBoth.FinalAudio && !throwBoth.FinalMic &&
                   throwBoth.PolicyPendingSync && throwBoth.IsStickyNotice && throwBoth.StatusMessage.Contains("待同步"),
                "enable exception with failed rollback did not retain PolicyPendingSync");
        });
        await check("audio-standalone-window-connect-fail-fallback-and-success", async () =>
        {
            static Task<HyperV.HyperVAudioHostStatus> VerifiedPolicy(bool a, bool m) =>
                Task.FromResult(HyperV.ParseAudioHostStatus(
                    $"{{\"hostEnhanced\":{(a || m ? "true" : "false")},\"hvSocket\":true,\"guestApplied\":true,\"guestError\":\"\",\"audioPlayback\":{(a ? "true" : "false")},\"microphone\":{(m ? "true" : "false")}}}"));

            // 1. Standalone window opened, but async connect failed -> must NOT report connected or mic active; must roll back policy.
            var failedConnectOutcome = HyperVStandaloneRdpWindow.BuildConnectOutcome(
                connectReturnedTrue: false, isConnected: false, fallbackOccurred: false,
                enhancedCode: 0, enhancedDesc: "", lastCode: 516, lastDesc: "timeout", activeCaptureMode: false);
            Assert(!failedConnectOutcome.Connected && !failedConnectOutcome.CaptureActive, "failed standalone connect reported connected/capture");

            var toggleFailCalls = new List<(bool Audio, bool Mic)>();
            var standaloneToggleFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: false, wantMic: true,
                hadActiveEnhancedSession: false, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) => { toggleFailCalls.Add((a, m)); return VerifiedPolicy(a, m); },
                reconnectDesktop: (_, _) => Task.FromResult(failedConnectOutcome));
            Assert(toggleFailCalls.Count == 2 && toggleFailCalls[1] == (false, false) &&
                   !standaloneToggleFail.Succeeded && !standaloneToggleFail.FinalAudio && !standaloneToggleFail.FinalMic &&
                   !standaloneToggleFail.PolicyPendingSync && standaloneToggleFail.IsStickyNotice,
                "standalone connect failure during toggle did not roll back audio/mic policy");

            var directFailRevertCalls = new List<(bool Audio, bool Mic)>();
            var standaloneDirectFail = await HyperVAudioToggleCoordinator.ReconcileStandaloneConnectAsync(
                requestedAudio: true, requestedMic: true, failedConnectOutcome,
                applyPolicy: (a, m) => { directFailRevertCalls.Add((a, m)); return VerifiedPolicy(a, m); });
            Assert(directFailRevertCalls.Count == 1 && directFailRevertCalls[0] == (false, false) &&
                   !standaloneDirectFail.Succeeded && !standaloneDirectFail.FinalAudio && !standaloneDirectFail.FinalMic &&
                   !standaloneDirectFail.PolicyPendingSync && standaloneDirectFail.IsStickyNotice,
                "direct standalone open failure did not roll back active audio/mic policy");

            // 2. Standalone window fell back from Enhanced Session to Basic (ext=17) -> must roll back policy and set sticky fallback notice.
            var fallbackOutcome = HyperVStandaloneRdpWindow.BuildConnectOutcome(
                connectReturnedTrue: true, isConnected: true, fallbackOccurred: true,
                enhancedCode: 3, enhancedDesc: "ext=17:driver failure", lastCode: 0, lastDesc: "", activeCaptureMode: false);
            Assert(fallbackOutcome.Connected && fallbackOutcome.FallbackOccurred &&
                   fallbackOutcome.DisconnectCode == 3 && fallbackOutcome.DisconnectDesc.Contains("ext=17") && !fallbackOutcome.CaptureActive,
                "standalone fallback outcome mapping incorrect");

            var fallbackRevertFail = await HyperVAudioToggleCoordinator.ReconcileStandaloneConnectAsync(
                requestedAudio: true, requestedMic: true, fallbackOutcome,
                applyPolicy: (_, _) => throw new SetupException("guest unreachable on standalone fallback revert"));
            Assert(!fallbackRevertFail.Succeeded && fallbackRevertFail.FallbackToBasic &&
                   !fallbackRevertFail.FinalAudio && !fallbackRevertFail.FinalMic &&
                   fallbackRevertFail.PolicyPendingSync && fallbackRevertFail.IsStickyNotice &&
                   fallbackRevertFail.StatusMessage.Contains("ext=17") && fallbackRevertFail.StatusMessage.Contains("待同步"),
                "standalone enhanced fallback with failed policy revert did not set PolicyPendingSync and sticky notice");

            var standaloneSticky = new StickyDesktopNoticeState();
            var sFallback = standaloneSticky.Resolve(fallbackRevertFail.StatusMessage, isSticky: true);
            var sAfterResize = standaloneSticky.Resolve("1920 × 1080 · 16:9 铺满");
            Assert(sAfterResize == sFallback && standaloneSticky.HasSticky, "standalone layout status overwrote sticky fallback notice");

            // 3. Standalone window succeeded with real enhanced audio + mic capture active -> persists audio/mic with clean status.
            var successOutcome = HyperVStandaloneRdpWindow.BuildConnectOutcome(
                connectReturnedTrue: true, isConnected: true, fallbackOccurred: false,
                enhancedCode: 0, enhancedDesc: "", lastCode: 0, lastDesc: "", activeCaptureMode: true);
            Assert(successOutcome.Connected && !successOutcome.FallbackOccurred && successOutcome.CaptureActive,
                "standalone success outcome mapping incorrect");

            var standaloneToggleOk = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: false, wantAudio: true, wantMic: true,
                hadActiveEnhancedSession: true, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: VerifiedPolicy,
                reconnectDesktop: (_, _) => Task.FromResult(successOutcome));
            Assert(standaloneToggleOk.Succeeded && standaloneToggleOk.FinalAudio && standaloneToggleOk.FinalMic &&
                   !standaloneToggleOk.PolicyPendingSync && !standaloneToggleOk.IsStickyNotice,
                "standalone verified enhanced connect did not succeed cleanly");

            var standaloneDirectOk = await HyperVAudioToggleCoordinator.ReconcileStandaloneConnectAsync(
                requestedAudio: true, requestedMic: true, successOutcome, VerifiedPolicy);
            Assert(standaloneDirectOk.Succeeded && standaloneDirectOk.FinalAudio && standaloneDirectOk.FinalMic &&
                   !standaloneDirectOk.PolicyPendingSync && !standaloneDirectOk.IsStickyNotice,
                "direct standalone verified connect did not retain audio/mic");

            // Connected without actual mic capture channel when mic was requested must roll back.
            var missingCaptureOutcome = HyperVStandaloneRdpWindow.BuildConnectOutcome(
                connectReturnedTrue: true, isConnected: true, fallbackOccurred: false,
                enhancedCode: 0, enhancedDesc: "", lastCode: 0, lastDesc: "", activeCaptureMode: false);
            var missingCaptureToggle = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: false, wantMic: true,
                hadActiveEnhancedSession: false, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: VerifiedPolicy,
                reconnectDesktop: (_, _) => Task.FromResult(missingCaptureOutcome));
            Assert(!missingCaptureToggle.Succeeded && !missingCaptureToggle.FinalMic && missingCaptureToggle.IsStickyNotice,
                "standalone connect without active capture channel falsely confirmed microphone enabled");
        });
        await check("audio-no-rdp-session-and-native-vmconnect-surface-gating", async () =>
        {
            static Task<HyperV.HyperVAudioHostStatus> VerifiedPolicy(bool a, bool m) =>
                Task.FromResult(HyperV.ParseAudioHostStatus(
                    $"{{\"hostEnhanced\":{(a || m ? "true" : "false")},\"hvSocket\":true,\"guestApplied\":true,\"guestError\":\"\",\"audioPlayback\":{(a ? "true" : "false")},\"microphone\":{(m ? "true" : "false")}}}"));

            // Button enablement: enabling blocked without live Embedded/Standalone RDP; revoking stays allowed.
            Assert(!HyperVAudioToggleCoordinator.CanToggleOnSurface(HyperVAudioSessionSurface.NoRdpSession, currentlyEnabled: false) &&
                   HyperVAudioToggleCoordinator.CanToggleOnSurface(HyperVAudioSessionSurface.NoRdpSession, currentlyEnabled: true) &&
                   !HyperVAudioToggleCoordinator.CanToggleOnSurface(HyperVAudioSessionSurface.NativeVmConnect, currentlyEnabled: false) &&
                   HyperVAudioToggleCoordinator.CanToggleOnSurface(HyperVAudioSessionSurface.NativeVmConnect, currentlyEnabled: true) &&
                   HyperVAudioToggleCoordinator.CanToggleOnSurface(HyperVAudioSessionSurface.EmbeddedRdp, currentlyEnabled: false) &&
                   HyperVAudioToggleCoordinator.CanToggleOnSurface(HyperVAudioSessionSurface.StandaloneRdp, currentlyEnabled: false),
                "audio/mic surface button enablement rules incorrect");

            // Entry 1: Guest running but NO active RDP session -> enable rejected without mutating policy or faking connected.
            var noRdpPolicyCalls = 0;
            var noRdpReconnectCalls = 0;
            var noRdpEnable = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: false, wantMic: true,
                hadActiveEnhancedSession: false, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) => { noRdpPolicyCalls++; return VerifiedPolicy(a, m); },
                reconnectDesktop: (_, _) => { noRdpReconnectCalls++; return Task.FromResult(new AudioReconnectOutcome(false, false, 0, "no-active-rdp-session")); },
                surface: HyperVAudioSessionSurface.NoRdpSession);
            Assert(noRdpPolicyCalls == 0 && noRdpReconnectCalls == 0 &&
                   !noRdpEnable.Succeeded && !noRdpEnable.FinalMic && noRdpEnable.IsStickyNotice &&
                   noRdpEnable.StatusMessage.Contains("没有已连接的") &&
                   !noRdpEnable.StatusMessage.Contains("已开启") && !noRdpEnable.StatusMessage.Contains("增强音频会话已连接"),
                "enable mic without RDP session falsely mutated policy or reported connected");

            // Entry 1B: Revoking saved mic when NO active RDP session -> cleans saved guest/host policy without faking RDP reconnect.
            var noRdpRevokePolicyCalls = 0;
            var noRdpRevokeReconnectCalls = 0;
            var noRdpRevoke = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: true, wantAudio: false, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) => { noRdpRevokePolicyCalls++; return VerifiedPolicy(a, m); },
                reconnectDesktop: (_, _) => { noRdpRevokeReconnectCalls++; return Task.FromResult(new AudioReconnectOutcome(false, false, 0, "no-active-rdp-session")); },
                surface: HyperVAudioSessionSurface.NoRdpSession);
            Assert(noRdpRevokePolicyCalls == 1 && noRdpRevokeReconnectCalls == 0 &&
                   noRdpRevoke.Succeeded && !noRdpRevoke.FinalMic && !noRdpRevoke.PolicyPendingSync &&
                   noRdpRevoke.StatusMessage.Contains("无已连接 RDP"),
                "revoking mic without RDP session failed to clear saved authorization cleanly");

            // Entry 2: Native VMConnect console -> enable rejected; revoke clears saved authorization cleanly.
            var vmConnectPolicyCalls = 0;
            var vmConnectEnable = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: true,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) => { vmConnectPolicyCalls++; return VerifiedPolicy(a, m); },
                reconnectDesktop: (_, _) => throw new Exception("must not reconnect on native VMConnect enable"),
                surface: HyperVAudioSessionSurface.NativeVmConnect);
            Assert(vmConnectPolicyCalls == 0 && !vmConnectEnable.Succeeded && !vmConnectEnable.FinalAudio &&
                   vmConnectEnable.IsStickyNotice && vmConnectEnable.StatusMessage.Contains("原生控制台"),
                "enable audio on native VMConnect was not rejected accurately");

            var vmConnectRevokeReconnects = 0;
            var vmConnectRevoke = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: true, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: VerifiedPolicy,
                reconnectDesktop: (_, _) => { vmConnectRevokeReconnects++; return Task.FromResult(new AudioReconnectOutcome(false, false, 0, "")); },
                surface: HyperVAudioSessionSurface.NativeVmConnect);
            Assert(vmConnectRevokeReconnects == 0 && vmConnectRevoke.Succeeded && !vmConnectRevoke.FinalMic &&
                   vmConnectRevoke.StatusMessage.Contains("原生控制台"),
                "revoke mic on native VMConnect failed or attempted unwanted RDP reconnect");
        });
        await check("audio-standalone-timeout-late-success-close-cancel-and-basic-fallback-failure", async () =>
        {
            // 1. Timeout cancels standalone connect token, releases session, and ignores a late Connected=true/CaptureActive=true result.
            using (var lifetime = new CancellationTokenSource())
            using (var attempt = new StandaloneConnectAttempt(lifetime.Token))
            {
                var lateResult = new TaskCompletionSource<AudioReconnectOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                var capturedToken = CancellationToken.None;
                var disconnectCalls = 0;
                var runTask = attempt.RunAsync(
                    async ct =>
                    {
                        capturedToken = ct;
                        return await lateResult.Task;
                    },
                    () => { Interlocked.Increment(ref disconnectCalls); return Task.FromResult(true); });

                var released = await attempt.CancelAndReleaseAsync(
                    "standalone-connect-timeout",
                    () => { Interlocked.Increment(ref disconnectCalls); return Task.FromResult(true); },
                    TimeSpan.FromMilliseconds(80));
                Assert(released && capturedToken.IsCancellationRequested && attempt.IsCancelled,
                    "standalone timeout did not propagate cancellation to connect attempt");

                // Simulate late success arriving AFTER main window already timed out and rolled back.
                lateResult.TrySetResult(new AudioReconnectOutcome(true, false, 0, "", CaptureActive: true));
                await runTask;
                var finalOutcome = await attempt.WaitAsync(CancellationToken.None);
                Assert(!finalOutcome.Connected && !finalOutcome.CaptureActive &&
                       finalOutcome.DisconnectDesc == "standalone-connect-timeout" && disconnectCalls >= 2,
                    "late standalone connect success was not torn down or overrode timeout outcome");
            }

            // 2. Closing standalone window cancels in-flight connect cleanly and releases session.
            using (var lifetime = new CancellationTokenSource())
            using (var attempt = new StandaloneConnectAttempt(lifetime.Token))
            {
                var connectCancelled = false;
                var disconnectCalls = 0;
                var runTask = attempt.RunAsync(
                    async ct =>
                    {
                        try { await Task.Delay(Timeout.Infinite, ct); }
                        catch (OperationCanceledException) { connectCancelled = true; throw; }
                        return new AudioReconnectOutcome(true, false, 0, "", CaptureActive: true);
                    },
                    () => { Interlocked.Increment(ref disconnectCalls); return Task.FromResult(true); });

                var released = await attempt.CancelAndReleaseAsync(
                    "standalone-closed-before-connect",
                    () => { Interlocked.Increment(ref disconnectCalls); return Task.FromResult(true); },
                    TimeSpan.FromSeconds(1));
                await runTask;
                var closeOutcome = await attempt.WaitAsync(CancellationToken.None);
                Assert(released && connectCancelled && disconnectCalls >= 1 &&
                       !closeOutcome.Connected && !closeOutcome.CaptureActive &&
                       closeOutcome.DisconnectDesc == "standalone-closed-before-connect",
                    "closing standalone window did not cancel in-flight connect and release session");
            }

            // 3. Post-drop Basic fallback failure must NOT falsely claim Basic connected; must display disconnected + retry cue.
            var basicFailedMsg = HyperVAudioToggleCoordinator.DescribeEnhancedDropRecovery(
                disconnectCode: 3, disconnectDesc: "ext=17:driver failed",
                basicReconnected: false, revertVerified: true, revertError: "");
            Assert(!basicFailedMsg.Contains("已自动回退基础会话") &&
                   basicFailedMsg.Contains("回退基础会话重连失败") &&
                   basicFailedMsg.Contains("重新连接桌面"),
                "Basic fallback failure falsely reported fallback connected or lacked retry cue");

            var basicFailedAndPendingMsg = HyperVAudioToggleCoordinator.DescribeEnhancedDropRecovery(
                disconnectCode: 3, disconnectDesc: "ext=17:driver failed",
                basicReconnected: false, revertVerified: false, revertError: "GUEST_UNREACHABLE");
            Assert(basicFailedAndPendingMsg.Contains("回退基础会话重连失败") && basicFailedAndPendingMsg.Contains("待同步"),
                "Basic fallback failure with failed policy revert omitted pending sync notice");

            var basicOkMsg = HyperVAudioToggleCoordinator.DescribeEnhancedDropRecovery(
                disconnectCode: 3, disconnectDesc: "ext=17:driver failed",
                basicReconnected: true, revertVerified: true, revertError: "");
            Assert(basicOkMsg.Contains("已自动回退基础会话") && basicOkMsg.Contains("Windows 26300 + GPU-P"),
                "Verified Basic fallback recovery message incorrect");
        });
        await check("audio-initial-fallback-when-basic-also-fails-across-all-three-entries", async () =>
        {
            static Task<HyperV.HyperVAudioHostStatus> VerifiedPolicy(bool a, bool m) =>
                Task.FromResult(HyperV.ParseAudioHostStatus(
                    $"{{\"hostEnhanced\":{(a || m ? "true" : "false")},\"hvSocket\":true,\"guestApplied\":true,\"guestError\":\"\",\"audioPlayback\":{(a ? "true" : "false")},\"microphone\":{(m ? "true" : "false")}}}"));

            var fallbackBasicFailed = new AudioReconnectOutcome(
                Connected: false, FallbackOccurred: true, DisconnectCode: 3, DisconnectDesc: "ext=17:driver failed", CaptureActive: false);
            var fallbackBasicConnected = new AudioReconnectOutcome(
                Connected: true, FallbackOccurred: true, DisconnectCode: 3, DisconnectDesc: "ext=17:driver failed", CaptureActive: false);

            // 1A. Enable entry: FallbackOccurred=true + Connected=false -> must NOT report FallbackToBasic=true or "已自动回退基础会话"; must roll back policy.
            var enableCalls = new List<(bool Audio, bool Mic)>();
            var enableDualFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: true,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: (a, m) => { enableCalls.Add((a, m)); return VerifiedPolicy(a, m); },
                reconnectDesktop: (_, _) => Task.FromResult(fallbackBasicFailed));
            Assert(enableCalls.Count == 2 && enableCalls[1] == (false, false) &&
                   !enableDualFail.Succeeded && !enableDualFail.FallbackToBasic &&
                   !enableDualFail.FinalAudio && !enableDualFail.FinalMic &&
                   !enableDualFail.PolicyPendingSync && enableDualFail.IsStickyNotice &&
                   !enableDualFail.StatusMessage.Contains("已自动回退基础会话") &&
                   enableDualFail.StatusMessage.Contains("回退基础会话重连失败") &&
                   enableDualFail.StatusMessage.Contains("重新连接桌面"),
                "enable entry with FallbackOccurred=true & Connected=false falsely claimed Basic fallback connected");

            // 1B. Enable entry: FallbackOccurred=true + Connected=true -> Basic connected, reports FallbackToBasic=true.
            var enableBasicOk = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: false, prevMic: false, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: false, togglePlayback: true,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: VerifiedPolicy,
                reconnectDesktop: (_, _) => Task.FromResult(fallbackBasicConnected));
            Assert(!enableBasicOk.Succeeded && enableBasicOk.FallbackToBasic &&
                   !enableBasicOk.FinalAudio && !enableBasicOk.FinalMic &&
                   enableBasicOk.StatusMessage.Contains("已自动回退基础会话"),
                "enable entry with Basic connected did not preserve FallbackToBasic=true");

            // 2A. Revoke entry: FallbackOccurred=true + Connected=false -> must disconnect cleanup, roll back policy, and NOT claim Basic connected.
            var revokeDiscCalls = 0;
            var revokeDualFail = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: true, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: true, togglePlayback: false,
                disconnectOldSession: () => { revokeDiscCalls++; return Task.FromResult(true); },
                applyPolicy: (a, m) =>
                {
                    if (!a && !m) throw new SetupException("guest offline during fallback revert");
                    return VerifiedPolicy(a, m);
                },
                reconnectDesktop: (_, _) => Task.FromResult(fallbackBasicFailed));
            Assert(revokeDiscCalls >= 2 && !revokeDualFail.Succeeded && !revokeDualFail.FallbackToBasic &&
                   !revokeDualFail.FinalAudio && !revokeDualFail.FinalMic &&
                   revokeDualFail.PolicyPendingSync && revokeDualFail.IsStickyNotice &&
                   !revokeDualFail.StatusMessage.Contains("已自动回退基础会话") &&
                   revokeDualFail.StatusMessage.Contains("回退基础会话重连失败") &&
                   revokeDualFail.StatusMessage.Contains("待同步"),
                "revoke entry with FallbackOccurred=true & Connected=false falsely claimed Basic fallback or lost pending sync");

            // 2B. Revoke entry: FallbackOccurred=true + Connected=true -> Basic connected, FallbackToBasic=true.
            var revokeBasicOk = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio: true, prevMic: true, wantAudio: true, wantMic: false,
                hadActiveEnhancedSession: true, togglePlayback: false,
                disconnectOldSession: () => Task.FromResult(true),
                applyPolicy: VerifiedPolicy,
                reconnectDesktop: (_, _) => Task.FromResult(fallbackBasicConnected));
            Assert(!revokeBasicOk.Succeeded && revokeBasicOk.FallbackToBasic &&
                   !revokeBasicOk.FinalAudio && !revokeBasicOk.FinalMic &&
                   revokeBasicOk.StatusMessage.Contains("已自动回退基础会话"),
                "revoke entry with Basic connected did not preserve FallbackToBasic=true");

            // 3A. Direct standalone open: FallbackOccurred=true + Connected=false -> FallbackToBasic=false, rolls back policy, reports reconnect failure.
            var standDualFail = await HyperVAudioToggleCoordinator.ReconcileStandaloneConnectAsync(
                requestedAudio: true, requestedMic: true, fallbackBasicFailed, VerifiedPolicy);
            Assert(!standDualFail.Succeeded && !standDualFail.FallbackToBasic &&
                   !standDualFail.FinalAudio && !standDualFail.FinalMic &&
                   !standDualFail.PolicyPendingSync && standDualFail.IsStickyNotice &&
                   !standDualFail.StatusMessage.Contains("已自动回退基础会话") &&
                   standDualFail.StatusMessage.Contains("回退基础会话重连失败") &&
                   standDualFail.StatusMessage.Contains("重新连接桌面"),
                "direct standalone entry with FallbackOccurred=true & Connected=false falsely claimed Basic fallback connected");

            // 3B. Direct standalone open: FallbackOccurred=true + Connected=true -> Basic connected, FallbackToBasic=true.
            var standBasicOk = await HyperVAudioToggleCoordinator.ReconcileStandaloneConnectAsync(
                requestedAudio: true, requestedMic: true, fallbackBasicConnected, VerifiedPolicy);
            Assert(!standBasicOk.Succeeded && standBasicOk.FallbackToBasic &&
                   !standBasicOk.FinalAudio && !standBasicOk.FinalMic &&
                   standBasicOk.StatusMessage.Contains("已自动回退基础会话"),
                "direct standalone entry with Basic connected did not preserve FallbackToBasic=true");

            // 4. Disconnected mic/audio authorization button labels distinguish saved authorization from active capture.
            Assert(HyperVAudioToggleCoordinator.FormatMicrophoneButtonLabel(HyperVAudioSessionSurface.NoRdpSession, true) == "🎙 麦克风已授权 · 未连接" &&
                   HyperVAudioToggleCoordinator.FormatMicrophoneButtonLabel(HyperVAudioSessionSurface.NativeVmConnect, true) == "🎙 麦克风已授权 · 未连接" &&
                   HyperVAudioToggleCoordinator.FormatMicrophoneButtonLabel(HyperVAudioSessionSurface.EmbeddedRdp, true) == "🎙 麦开" &&
                   HyperVAudioToggleCoordinator.FormatMicrophoneButtonLabel(HyperVAudioSessionSurface.StandaloneRdp, true) == "🎙 麦开" &&
                   HyperVAudioToggleCoordinator.FormatMicrophoneButtonLabel(HyperVAudioSessionSurface.NoRdpSession, false) == "🎙 麦关" &&
                   HyperVAudioToggleCoordinator.FormatAudioButtonLabel(HyperVAudioSessionSurface.NoRdpSession, true) == "🔇 声音已授权 · 未连接" &&
                   HyperVAudioToggleCoordinator.FormatAudioButtonLabel(HyperVAudioSessionSurface.EmbeddedRdp, true) == "🔊 声音开",
                "disconnected mic/audio authorization labels did not clearly distinguish saved authorization from active session");
        });
    }
}
