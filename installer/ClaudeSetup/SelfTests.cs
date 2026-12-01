using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeSetup;

public static class SelfTests
{
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Reject(Action action, string message) { var rejected = false; try { action(); } catch (SetupException) { rejected = true; } Assert(rejected, message); }
    private static async Task RejectAsync(Func<Task> action, string message) { var rejected = false; try { await action(); } catch (SetupException) { rejected = true; } Assert(rejected, message); }
    public static async Task<int> Run(string output)
    {
        Directory.CreateDirectory(output);
        var root = Path.Combine(output, "fixtures-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var rows = new List<object>(); var failed = 0;
        async Task Check(string name, Func<Task> test)
        {
            try { await test(); rows.Add(new { name, passed = true }); }
            catch (Exception ex) { failed++; rows.Add(new { name, passed = false, errorType = ex.GetType().Name, detail = ex.ToString() }); }
        }
        Task Sync(Action test) { test(); return Task.CompletedTask; }
        await TransportTests.Run(Check, root);
        await MediaTests.Run(Check,root);
        await ReleaseReviewTests.Run(Check, root);
        await RecoveryTests.Run(Check, root);
        await CleanupProgressTests.Run(Check, root);
        await AlignmentTests.Run(Check, root);
        await ExperienceFixTests.Run(Check,root);
        await CommandFailureTests.Run(Check,root);
        await FirewallFailureTests.Run(Check);
        await ResolverTests.Run(Check);
        await FirewallRegistrationTests.Run(Check);
        await FirewallAddressTests.Run(Check);
        await DesktopRecoveryTests.Run(Check,root);
        await ThreeItemTests.Run(Check,root);
        await DiskExpansionTests.Run(Check);
        await BootstrapTests.Run(Check,root);
        await NetworkSniTests.Run(Check,root);
        await InstallerAndNineFixTests.Run(Check, root);
        await Check("network-paste-normalizes-chat-yaml-without-changing-node-secrets", () => Sync(() =>
        {
            const string pasted = """
                proxies:\
                &#x20; \- name: "sample"\
                &#x20;   type: vless\
                &#x20;   server: example.test\
                &#x20;   port: 443\
                &#x20;   uuid: "00000000-0000-0000-0000-000000000001"\
                &#x20;   servername: www\.example.test\
                &#x20;   reality-opts:\
                &#x20;     short-id: ""\
                &#x20;   network: tcp
                """;
            var result = NetworkImport.Parse(NetworkImport.NormalizePastedYaml(pasted));
            var node = result.Nodes.Single();
            using var json = JsonDocument.Parse(node.Json);
            Assert(result.Unsupported == 0 && json.RootElement.GetProperty("servername").GetString() == "www.example.test" &&
                json.RootElement.GetProperty("reality-opts").GetProperty("short-id").GetString() == "",
                "chat-escaped config should import with the original Reality short ID");
            const string normal = "socks5://u:p%26amp%3B@example.test:1080#Proxy";
            Assert(NetworkImport.NormalizePastedYaml(normal) == normal, "ordinary share links must retain encoded credentials");
        }));
        await Check("clipboard-transfers-unicode-multiline-and-checks-operation-identity", () => Sync(() => {
            const string text = "汉字 / English / 😀\r\n第二行\t!@#\n";
            const string runId = "c10b2def939a4a3480262dff0e95cb4c";
            var report = Path.Combine(root, "fictional-clipboard.json");
            JsonFile.Write(report, new { runId, status = "ok", text });
            Assert(ClipboardTransfer.ReadResult(report, runId, false) == text, "Unicode or original line endings changed");
            Assert(ClipboardTransfer.ReadResult(report, runId, true).Length == 0, "Send echoed clipboard text");
            Reject(() => ClipboardTransfer.ReadResult(report, Guid.NewGuid().ToString("N"), false), "Clipboard report from another operation was accepted");
            JsonFile.Write(report, new { runId, status = "no-desktop", text });
            Reject(() => ClipboardTransfer.ReadResult(report, runId, false), "A guest without an interactive session was accepted");
            Reject(() => ClipboardTransfer.RequireText("x\0y"), "A NUL-containing string was accepted");
            Reject(() => ClipboardTransfer.RequireText(new string('x', ClipboardTransfer.TextLimit + 1)), "Oversize text was accepted");
            File.WriteAllBytes(report, new byte[ClipboardTransfer.ReportLimit + 1]);
            Reject(() => ClipboardTransfer.ReadResult(report, runId, false), "Oversize clipboard result was accepted");
        }));
        await Check("vbox-live-video-mode-fits-without-stretching-or-overflow", () => Sync(() => {
            var guest = VirtualBoxDisplayFit.ReadGuestSize("VMState=\"running\"\r\nVideoMode=\"1024,768,32\"@0,0 1\r\n");
            Assert(guest == new ConsolePixelSize(1024, 768), "real VirtualBox machine-readable mode shape was not recognized");
            Assert(VirtualBoxDisplayFit.ReadGuestSize("VideoMode=\"0,0,0\"@0,0 0") is null, "boot transition fabricated a desktop size");
            foreach (var (viewport, size) in new[] {
                (new ConsolePixelSize(812, 607), guest!.Value),
                (new ConsolePixelSize(1015, 759), guest.Value),
                (new ConsolePixelSize(600, 800), new ConsolePixelSize(1920, 1080)),
                (new ConsolePixelSize(1800, 1012), new ConsolePixelSize(3840, 2160))
            }) {
                var fit = VirtualBoxDisplayFit.Calculate(viewport, size)!.Value;
                var scale = double.Parse(fit.ScaleFactor, System.Globalization.CultureInfo.InvariantCulture);
                Assert(size.Width * scale <= viewport.Width - 60 && size.Height * scale <= viewport.Height - 60,
                    "guest edges would crop inside the Qt frame");
                Assert(Math.Min(viewport.Width - 60 - size.Width * scale, viewport.Height - 60 - size.Height * scale) < 6,
                    "guest did not use the limiting viewport dimension");
            }
        }));
        await Check("vbox-fit-corrects-the-observed-native-scroll-frame-without-oscillating", () => Sync(() => {
            var observed = NativeConsoleHost.FindScrollingContent(
                [new System.Windows.Rect(16, 39, 642, 455), new System.Windows.Rect(658, 39, 12, 455),
                 new System.Windows.Rect(16, 494, 642, 12)], 430, 329);
            Assert(observed == new ConsolePixelSize(642, 455), "native scrollbar layout not recognized");
            var viewport = new ConsolePixelSize(670, 506);
            var guest = new ConsolePixelSize(1024, 768);
            var fit = VirtualBoxDisplayFit.Calculate(viewport, guest, observed)!.Value;
            var scale = double.Parse(fit.ScaleFactor, System.Globalization.CultureInfo.InvariantCulture);
            Assert(768 * scale <= 447, "scaled display still extends below the real inner viewport");
            Assert(VirtualBoxDisplayFit.Calculate(viewport, guest, previous: fit) == fit, "scale expanded when rails disappeared");
            Assert(VirtualBoxDisplayFit.Calculate(new(1024, 768), guest, previous: fit)!.Value.ScaleFactor != fit.ScaleFactor,
                "resize did not reconsider the earlier limit");
        }));
        await Check("vbox-only-wakes-the-running-guest-when-its-monitor-is-blank", async () => {
            const string id = "11111111-1111-1111-1111-111111111111";
            const string blank = "VMState=\"running\"\r\nVideoMode=\"1600,900,0\"@0,0 2\r\n";
            var runner = new FakeRunner(_ => "");
            await using var box = new VirtualBox(runner, "fixture-vbox");
            foreach (var other in new[] {
                blank.Replace("running", "paused"),
                blank.Replace("0\"@0,0 2", "32\"@0,0 1"),
                blank.Replace(" 2\r\n", " 0\r\n"),
                "VMState=\"running\"\r\n"
            })
                await VirtualBoxDisplayFit.WakeBlankGuest(box, id, other, CancellationToken.None);
            await VirtualBoxDisplayFit.WakeBlankGuest(box, "invalid", blank, CancellationToken.None);
            Assert(runner.Commands.Count == 0, "A paused, disabled, active or unknown display received input.");
            await VirtualBoxDisplayFit.WakeBlankGuest(box, id, blank, CancellationToken.None);
            Assert(runner.Commands.Single().SequenceEqual(["controlvm", id, "keyboardputscancode", "2a", "aa"]),
                "The blank guest did not receive one scoped Shift press and release.");
            Assert(VirtualBoxDisplayFit.ReadGuestSize(blank) is null, "Blank monitor was treated as a valid framebuffer.");
        });
        await Check("bootstrap-transport-retries-are-bounded-and-only-for-transient-failures", async () => {
            var attempts = 0;
            var retries = new List<int>();
            await ExternalGateway.RetryBootstrapTransport(_ =>
            {
                if (++attempts < 3) throw new BootstrapProbeException("BOOTSTRAP_DNS_TRANSPORT_FAILED");
                return Task.CompletedTask;
            }, retries.Add, CancellationToken.None);
            Assert(attempts == 3 && retries.SequenceEqual([2, 3]), "the same-node reconnect did not recover after transient failures");
            attempts = 0;
            await RejectAsync(() => ExternalGateway.RetryBootstrapTransport(_ =>
            {
                attempts++;
                throw new BootstrapProbeException("BOOTSTRAP_DNS_TLS_FAILED");
            }, retries.Add, CancellationToken.None), "invalid TLS passed");
            Assert(attempts == 1 && retries.Count == 2, "certificate error wrongly retried");
            using var cancelled = new CancellationTokenSource();
            try
            {
                await ExternalGateway.RetryBootstrapTransport(_ => throw new BootstrapProbeException("BOOTSTRAP_TIMEOUT"),
                    _ => cancelled.Cancel(), cancelled.Token);
                throw new Exception("retry ignored pause");
            }
            catch (OperationCanceledException) { }
        });
        await Check("vbox-display-settings-are-task-scoped-idempotent-and-read-back", async () => {
            const string id = "11111111-1111-1111-1111-111111111111";
            var values = new Dictionary<string, string>();
            var runner = new FakeRunner(args => {
                Assert(args[1] == id && args[0] is "getextradata" or "setextradata", "display changes escaped the owned VM");
                if (args[0] == "setextradata") { values[args[2]] = args[3]; return ""; }
                return values.TryGetValue(args[2], out var value) ? "Value: " + value + "\r\n" : "No value set!";
            });
            var vbox = new VirtualBox(runner, "fixture-vbox");
            var layout = VirtualBoxDisplayFit.Calculate(new(812, 607), new(1024, 768))!.Value;
            await VirtualBoxDisplayFit.Prepare(vbox, id, CancellationToken.None);
            await VirtualBoxDisplayFit.Apply(vbox, id, layout, CancellationToken.None);
            await VirtualBoxDisplayFit.Prepare(vbox, id, CancellationToken.None);
            Assert(values[VirtualBoxDisplayFit.MenuBar] == "false" && values[VirtualBoxDisplayFit.StatusBar] == "false"
                && values[VirtualBoxDisplayFit.Scale] == layout.ScaleFactor
                && values[VirtualBoxDisplayFit.AutoResize] == "false"
                && runner.Commands.Count(a => a[0] == "setextradata") == 4, "verified settings were not applied once");
            var ignoring = new VirtualBox(new FakeRunner(_ => "No value set!"), "fixture-vbox");
            await RejectAsync(() => VirtualBoxDisplayFit.Prepare(ignoring, id, CancellationToken.None), "missing display readback was accepted");
        });
        await Check("vbox-fit-scales-the-confirmed-frame-without-feeding-guest-resizes-back", async () => {
            const string id = "11111111-1111-1111-1111-111111111111";
            var viewport = new ConsolePixelSize(1180, 740);
            var mode = new ConsolePixelSize(1649, 1200);
            var settings = new Dictionary<string, string>();
            var fake = new FakeRunner(args => {
                Assert(args[1] == id, "Display adjustment targeted a different VM");
                if (args[0] == "showvminfo") return $"GuestAdditionsRunLevel=3\nVideoMode=\"{mode.Width},{mode.Height},32\"@0,0 1\n";
                if (args[0] == "getextradata") return settings.TryGetValue(args[2], out var value) ? "Value: " + value : "No value set!";
                if (args[0] == "setextradata") { settings[args[2]] = args[3]; return ""; }
                throw new Exception("Display fit tried to change the guest resolution.");
            });
            await using var vbox = new VirtualBox(fake, "fixture-vbox");
            var fit = await VirtualBoxDisplayFit.Fit(vbox, id, viewport, null, null, CancellationToken.None);
            Assert(fit?.Guest == mode && fit?.ScaleFactor == settings[VirtualBoxDisplayFit.Scale], "Fit did not use the reported frame.");
            var commandsBefore = fake.Commands.Count;
            mode = new ConsolePixelSize(1651, 1200);
            var settled = await VirtualBoxDisplayFit.Fit(vbox, id, viewport, new(1122, 683), fit, CancellationToken.None);
            Assert(settled == fit && fake.Commands.Count == commandsBefore, "Transient guest resize fed back into scaling.");
            var smallerViewport = new ConsolePixelSize(920, 650);
            var fallback = await VirtualBoxDisplayFit.Fit(vbox, id, smallerViewport, null, fit, CancellationToken.None);
            Assert(fallback?.Guest == mode && fallback?.ScaleFactor != fit?.ScaleFactor && fallback?.ScaleFactor == settings[VirtualBoxDisplayFit.Scale],
                "Changing the host viewport did not scale the guest frame.");
            Assert(VirtualBoxDisplayFit.ReadGuestSize("VideoMode=\"1649,1200,0\"@0,0 0") is null, "Mode transition frame was accepted.");
        });
        await Check("vbox-fit-adapts-both-window-shapes-and-uses-the-mode-readback", async () => {
            const string id = "11111111-1111-1111-1111-111111111111";
            var wide = new ConsolePixelSize(1570, 809);
            var restored = new ConsolePixelSize(950, 630);
            var reserve = new ConsolePixelSize(24, 47);
            var initial = new ConsolePixelSize(1649, 1200);
            foreach (var acceptsMode in new[] { true, false })
            {
                var mode = initial;
                var scaleSetting = "";
                var hints = new List<ConsolePixelSize>();
                var fake = new FakeRunner(args =>
                {
                    Assert(args[1] == id, "Display hint targeted another VM");
                    if (args[0] == "showvminfo") return $"GuestAdditionsRunLevel=3\nVideoMode=\"{mode.Width},{mode.Height},32\"@0,0 1\n";
                    if (args[0] == "getextradata") return "Value: " + scaleSetting;
                    if (args[0] == "setextradata") { scaleSetting = args[3]; return ""; }
                    Assert(args is ["controlvm", _, "setvideomodehint", _, _, "32"], "Unexpected display command");
                    var hint = new ConsolePixelSize(int.Parse(args[3]), int.Parse(args[4]));
                    hints.Add(hint);
                    if (acceptsMode) mode = hint;
                    return "";
                });
                await using var box = new VirtualBox(fake, "fixture-vbox");
                var target = VirtualBoxDisplayFit.ViewportModeTarget(wide, initial, reserve);
                Assert(target.HasValue, "Wide panel did not suggest a compatible mode");
                var fit = await VirtualBoxDisplayFit.Fit(box, id, wide, null, null, CancellationToken.None,
                    adaptRatio: true, frameAllowance: reserve);
                Assert(fit?.Guest == (acceptsMode ? target : initial) && fit?.LastCheckedAspect is not null &&
                    hints.SequenceEqual([target!.Value]), "Fit did not use the confirmed mode after its first hint");
                var checkedAspect = fit!.Value.LastCheckedAspect;
                foreach (var width in new[] { 1548, 1526, 1504 })
                    fit = await VirtualBoxDisplayFit.Fit(box, id, new(width, 809), null, fit, CancellationToken.None,
                        adaptRatio: true, frameAllowance: reserve);
                Assert(fit?.LastCheckedAspect != checkedAspect, "Gradual changes never accumulated into a new aspect check");

                target = VirtualBoxDisplayFit.ViewportModeTarget(restored, mode, reserve);
                Assert(target.HasValue, "Restored window did not suggest a compatible mode");
                var previousCount = hints.Count;
                fit = await VirtualBoxDisplayFit.Fit(box, id, restored, null, fit, CancellationToken.None,
                    adaptRatio: true, frameAllowance: reserve);
                Assert(hints.Count == previousCount + 1 && hints[^1] == target &&
                    fit?.Guest == (acceptsMode ? target : initial), "Restored window did not use the observed display mode");
                if (acceptsMode)
                {
                    var frame = VirtualBoxDisplayFit.ScaledGuestSize(fit!.Value);
                    Assert(Math.Abs(restored.Width - reserve.Width - frame.Width) < 8 &&
                        Math.Abs(restored.Height - reserve.Height - frame.Height) < 8,
                        "The restored window left large bars around the guest frame.");
                }
                previousCount = hints.Count;
                await VirtualBoxDisplayFit.Fit(box, id, new(952, 632), null, fit, CancellationToken.None,
                    adaptRatio: true, frameAllowance: reserve);
                Assert(hints.Count == previousCount, "Minor layout jitter issued another resolution hint");
            }
        });
        await Check("vbox-selects-the-rounded-render-surface-instead-of-the-white-qt-panel", () => Sync(() => {
            var render = new System.Windows.Rect(21, 9, 889, 500);
            var outer = new System.Windows.Rect(0, 0, 946, 557);
            var panel = new System.Windows.Rect(8, 0, 930, 518);
            var expected = VirtualBoxDisplayFit.ScaledGuestSize(new("0.556", new(950, 630), new(1600, 900)));
            Assert(expected.Width == 890 && NativeConsoleHost.FindGuestFrameViewport([panel, render], outer, expected) == render,
                "The rounded-down framebuffer was rejected in favor of its wider panel.");
            Assert(NativeConsoleHost.FindGuestFrameViewport([panel, new(21, 9, 889, 478)], outer, expected) is null,
                "A partial guest surface or outer panel was mistaken for the whole desktop.");
        }));
        await Check("bundled-guest-bridge-scripts-and-third-party-notices-present",()=>Sync(()=>{
            var bridge=Catalog.EmbeddedBytes("ClaudomeGuestNetwork.exe");Assert(bridge.Length>1000000&&bridge[0]==0x4d&&bridge[1]==0x5a,"guest helper was omitted or invalid");
            foreach(var name in new[]{"InteractiveRun.ps1","BridgeInstall.ps1","HyperVWorker.ps1","Configure.ps1","Rollback.ps1"}) Assert(Catalog.EmbeddedText(name).StartsWith("#requires -Version 7.0"),"required guest script missing: "+name);
            var notices=Catalog.EmbeddedText("Gateway-THIRD-PARTY-NOTICES.txt");foreach(var name in new[]{"Wintun","YamlDotNet","Microsoft.WindowsDesktop.App.Runtime.win-x64","Microsoft.NETCore.App.Runtime.win-x64"})Assert(notices.Contains(name),"bundled dependency license missing: "+name);
        }));
        const string SharingInfo = "clipboard=\"disabled\"\ndraganddrop=\"disabled\"\nclipboard_file_transfers=\"off\"\nusb=\"off\"\nehci=\"off\"\nxhci=\"off\"\nvrde=\"off\"\n";
        SessionState OwnedVm(string folder) => new() { VmId = "11111111-1111-1111-1111-111111111111", Options = new() { Root = Path.Combine(root, folder), PlatformId = "virtualbox" } };
        string VmInfo(SessionState state, string mode, bool offline) =>
            SharingInfo + $"UUID=\"{state.VmId}\"\nVMState=\"{mode}\"\nCfgFile=\"{Path.Combine(state.Options.VmDirectory, state.Options.VmName + ".vbox").Replace("\\", "\\\\")}\"\n" +
            (offline ? "nic1=\"none\"\n" : "nic1=\"generic\"\ngeneric1=\"UDPTunnel\"\nmacaddress1=\"021122334455\"\ncableconnected1=\"on\"\n") + string.Concat(Enumerable.Range(2, 7).Select(i => $"nic{i}=\"none\"\n"));
        await Check("vbox-shutdown-requests-one-acpi-event-and-waits-for-poweroff", async () => {
            foreach (var (initial, acknowledges) in new[] { ("running", true), ("running", false), ("stopping", true), ("poweroff", true), ("saved", false) })
            {
                var state = OwnedVm("shutdown-" + initial);
                var signaled = 0;
                var reads = 0;
                var fake = new FakeRunner(args =>
                {
                    if (args[0] == "list") return $"\"{state.Options.VmName}\" {{{state.VmId}}}";
                    Assert(args[1] == state.VmId, "Shutdown command targeted a different VM");
                    if (args[0] == "showvminfo")
                    {
                        var transitions = acknowledges && (signaled > 0 || initial == "stopping");
                        return VmInfo(state, transitions && ++reads >= 3 ? "poweroff" : initial, true);
                    }
                    Assert(args.SequenceEqual(["controlvm", state.VmId, "acpipowerbutton"]), "A forced or unrelated command was used");
                    signaled++;
                    return "";
                });
                await using var backend = new VirtualBox(fake, "fixture-vbox");
                if (acknowledges)
                    await backend.ShutdownOriginal(state, CancellationToken.None, attempts: 5, intervalMilliseconds: 1);
                else await RejectAsync(() => backend.ShutdownOriginal(state, CancellationToken.None, attempts: 3,
                    intervalMilliseconds: 1), "An unconfirmed shutdown was reported successful");
                Assert(signaled == (initial == "running" ? 1 : 0), "An additional ACPI event or a fixed-state mutation was issued");
            }
            var invalid = OwnedVm("shutdown-invalid");
            invalid.VmId = "";
            var noCommands = new FakeRunner(_ => throw new Exception("Empty VM identity ran a command"));
            await using var rejected = new VirtualBox(noCommands, "fixture-vbox");
            await RejectAsync(() => Backends.ShutdownOriginal(rejected, invalid, CancellationToken.None),
                "The shutdown dispatcher accepted a missing task ID");
        });

        await Check("workstation-shutdown-targets-only-the-registered-task-vmx-in-soft-mode", async () => {
            var state = OwnedVm("vmware-shutdown");
            state.Options.PlatformId = "workstation";
            Directory.CreateDirectory(state.Options.VmDirectory);
            JsonFile.Write(Paths.Under(state.Options.VmDirectory, ".claude-workspace.json"),
                new { vmId = state.VmId, workspaceId = state.Options.WorkspaceId });
            var config = Paths.Under(state.Options.VmDirectory, state.Options.VmName + ".vmx");
            var stops = 0;
            var fake = new FakeRunner(args =>
            {
                if (args.SequenceEqual(["list"])) return stops == 0 ? $"Total running VMs: 1\n{config}\n" : "Total running VMs: 0";
                Assert(args.SequenceEqual(["stop", config, "soft"]), "Wrong VM or hard stop was requested");
                stops++;
                return "";
            });
            await using var backend = new Workstation(fake, "fixture-vmware");
            await Backends.ShutdownOriginal(backend, state, CancellationToken.None);
            await Backends.ShutdownOriginal(backend, state, CancellationToken.None);
            Assert(stops == 1 && fake.Commands[^1][0] == "list", "An already stopped guest received another request");
        });

        await Check("saved-network-binding-is-read-without-modifying-or-discarding-state", async () => {
            var state = OwnedVm("saved-network"); var binding = new GatewayBinding(state.VmId, 49152, 49153, "02:11:22:33:44:55");
            var fake = new FakeRunner(args => args[0] == "list" ? $"\"Claude-Workspace\" {{{state.VmId}}}\n" : VmInfo(state, "saved", false));
            await VirtualBoxBoundary.Prepare(new VirtualBox(fake, "fixture-vbox"), state, binding, CancellationToken.None);
            Assert(fake.Commands.All(x => x[0] is "list" or "showvminfo"), "saved-state adapter was modified or discarded");
        });
        await Check("offline-saved-vm-does-not-require-modifiable-settings", async () => {
            var state = OwnedVm("saved-offline"); var fake = new FakeRunner(args => args[0] == "list" ? $"\"Claude-Workspace\" {{{state.VmId}}}\n" : VmInfo(state, "saved", true));
            await VirtualBoxBoundary.Disconnect(new VirtualBox(fake, "fixture-vbox"), state, CancellationToken.None);
            Assert(fake.Commands.All(x => x[0] is "list" or "showvminfo"), "offline saved VM settings changed");
        });
        await Check("offline-running-vm-with-network-is-rejected-without-modification", async () => {
            var state = OwnedVm("running-online"); var fake = new FakeRunner(args => args[0] == "list" ? $"\"Claude-Workspace\" {{{state.VmId}}}\n" : VmInfo(state, "running", false));
            await RejectAsync(() => VirtualBoxBoundary.Disconnect(new VirtualBox(fake, "fixture-vbox"), state, CancellationToken.None), "active network passed offline start");
            Assert(fake.Commands.All(x => x[0] is "list" or "showvminfo"), "active VM was modified without shutdown");
        });
        foreach (var initial in new[] { "poweroff", "saved", "aborted", "paused", "running" }) await Check("vm-console-open-" + initial, async () => {
            var state = OwnedVm("console-" + initial); var mode = initial; var starts = 0; var presenter = new FakeConsole();
            var fake = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] is "startvm" or "controlvm") { Assert(args[1] == state.VmId, "wrong VM launched"); mode = "running"; return ""; }
                return VmInfo(state, mode, true);
            });
            await new VirtualBox(fake, "fixture-vbox", presenter, _ => starts++).Open(state, CancellationToken.None);
            var cold = initial is "poweroff" or "saved" or "aborted";
            Assert(starts == (cold ? 1 : 0) && fake.Commands.Count(x => x[0] == "startvm") == (cold ? 1 : 0), "wrong start/memory-check behavior");
            Assert(fake.Commands.Count(x => x[0] == "controlvm") == (initial == "paused" ? 1 : 0), "wrong resume behavior");
            Assert(presenter.Calls == 1 && presenter.Attaches == 0 && mode == "running", "console activation was not verified");
        });
        await Check("hyperv-errors-distinguish-permission-components-and-timeout", () => Sync(() => {
            var denied = VmInventory.HyperVFailure(new System.Runtime.InteropServices.COMException("fixture", unchecked((int)0x80041003)));
            var missing = VmInventory.HyperVFailure(new System.Runtime.InteropServices.COMException("fixture", unchecked((int)0x8004100E)));
            Assert(denied.Contains("权限") && !denied.Contains("未启用"), "access denial misdiagnosed as missing feature");
            Assert(missing.Contains("管理接口不可用") && !missing.Contains("没有读取"), "missing namespace misdiagnosed as permission");
            Assert(VmInventory.HyperVFailure(new TimeoutException()).Contains("超时"), "timeout not distinguished");
        }));
        await Check("diagnostic-export-excludes-vm-names-and-private-paths", () => Sync(() => {
            var host = new HostInfo("Professional", 16L << 30, 9L << 30, 16, true, 26100, @"C:\PRIVATE_TOKEN\VBoxManage.exe");
            var facts = new PlatformFacts("Windows", "x64", "Professional", true, true, 16, true, false);
            var inventory = new VmInventoryResult([new("VirtualBox", "PRIVATE_TOKEN", "PRIVATE_TOKEN", "运行中", @"C:\PRIVATE_TOKEN\Windows.vbox")], ["尚未安装 VMware Workstation。"]);
            var report = Diagnostics.Create(host, facts, inventory); var text = JsonSerializer.Serialize(report);
            Assert(!text.Contains("PRIVATE_TOKEN") && report.RegisteredVmCounts["VirtualBox"] == 1, "diagnostic output exposed registration data");
        }));
        await Check("inventory-vbox-escaped-path-and-status", () => Sync(() => {
            var row = VmInventory.ParseVBoxInfo("11111111-1111-1111-1111-111111111111", "已有环境", "VMState=\"saved\"\nCfgFile=\"D:\\\\虚拟机\\\\My \\\"VM\\\"\\\\Windows.vbox\"\n");
            Assert(row.State == "已保存" && row.Location == "D:\\虚拟机\\My \"VM\"\\Windows.vbox", "VBox inventory parse corrupted path");
        }));
        await Check("inventory-vmware-registered-only", () => Sync(() => {
            var rows = VmInventory.ParseWorkstationInventory("vmlist0.config = \"D:\\已有环境\\Windows.vmx\"\nvmlist0.DisplayName = \"工作环境\"\nvmlist9.DisplayName = \"no config\"\nvmlist1.config = \"D:|5CVMs|5COther.vmx\"\n");
            Assert(rows.Count == 2 && rows[0].Name == "工作环境" && rows[1].Location == "D:\\VMs\\Other.vmx", "VMware inventory parse failed");
        }));
        await Check("gateway-adapter-no-fallback-and-exact-binding", () => Sync(() => {
            const string id = "11111111-1111-1111-1111-111111111111";
            var binding = new GatewayBinding(id, 49152, 49153, "02:11:22:33:44:55");
            var args = VirtualBoxBoundary.Arguments(binding);
            Assert(args.Contains("UDPTunnel") && args.Contains("dest=127.0.0.1") && !args.Contains("nat") && args.Contains("--nic8"), "adapter has fallback path");
            var state = new SessionState { VmId = id, Options = new() { Root = root } };
            string info = SharingInfo + $"UUID=\"{id}\"\nnic1=\"generic\"\ngeneric1=\"UDPTunnel\"\nmacaddress1=\"021122334455\"\ncableconnected1=\"on\"\nCfgFile=\"{Path.Combine(state.Options.VmDirectory, state.Options.VmName + ".vbox").Replace("\\", "\\\\")}\"\n" + string.Concat(Enumerable.Range(2, 7).Select(i => $"nic{i}=\"none\"\n"));
            VirtualBoxBoundary.CheckInfo(state, binding, info);
            Reject(() => VirtualBoxBoundary.CheckInfo(state, binding, info.Replace("nic8=\"none\"", "nic8=\"nat\"")), "secondary NIC bypass accepted");
            Reject(() => VirtualBoxBoundary.CheckInfo(state, binding, info.Replace("generic1=\"UDPTunnel\"", "generic1=\"other\"")), "unverified driver accepted");
            var unused = new FakeRunner(_ => throw new Exception("must not access another VM"));
            Reject(() => VirtualBoxBoundary.Connect(new VirtualBox(unused, "fixture-vbox"), state, binding with { VmId = "22222222-2222-2222-2222-222222222222" }, ["1.1.1.1"], 443, "node.example", CancellationToken.None).GetAwaiter().GetResult(), "foreign binding reached mutation");
            Reject(() => VirtualBoxBoundary.Disconnect(new VirtualBox(unused, "fixture-vbox"), new SessionState(), CancellationToken.None).GetAwaiter().GetResult(), "disconnect created a missing VM");
            Assert(unused.Commands.Count == 0, "invalid binding reached VM command runner");
        }));
        await Check("host-firewall-plan-scoped-to-vm-port-and-program", () => Sync(() => {
            var request = new GatewayFirewallRequest(root, "11111111-1111-1111-1111-111111111111", 49152);
            var plan = GatewayFirewall.Plan(request, @"C:\Program Files\Oracle\VirtualBox");
            Assert(plan.Count == 2 && plan.All(x => x.Port == 49152 && x.Name.Contains(request.VmId) && x.Program.EndsWith(".exe")), "unscoped firewall plan");
            Reject(() => GatewayFirewall.Plan(request with { GuestPort = 53 }, root), "privileged port accepted");
        }));
        await Check("gateway-policy-rejects-private-and-colliding-ports", () => Sync(() => {
            var binding = new GatewayBinding("11111111-1111-1111-1111-111111111111", 49152, 49153, "02:11:22:33:44:55");
            Reject(() => ExternalGateway.Policy(binding, ["127.0.0.1"], 443, "node.example", Guid.NewGuid().ToString("N")), "local node accepted");
            Reject(() => ExternalGateway.Policy(binding with { ListenPort = 49152 }, ["1.1.1.1"], 443, "node.example", Guid.NewGuid().ToString("N")), "self UDP loop accepted");
        }));
        await Check("gateway-guest-config-has-no-direct-dns-bootstrap", () => Sync(() => {
            var node = NetworkImport.Parse("socks5://node.example:1080#Fixture").Nodes.Single();
            using var config = JsonDocument.Parse(NetworkImport.CoreConfig(node, ["1.1.1.1"]));
            var dns = config.RootElement.GetProperty("dns");
            Assert(dns.GetProperty("nameserver")[0].GetString() == "https://1.1.1.1/dns-query#Claude" && dns.GetProperty("proxy-server-nameserver")[0].GetString() == "198.19.250.1", "DNS can fall back to physical direct resolver");
            Assert(config.RootElement.GetProperty("hosts").GetProperty("node.example")[0].GetString() == "1.1.1.1", "node resolution not pinned");
        }));
        await Check("embedded-gateway-control-binding-and-owner-exit", async () => {
            var file = Path.Combine(root, "gateway-fixture.exe"); File.WriteAllBytes(file, Catalog.EmbeddedBytes("ClaudeNetworkGateway.exe"));
            using var one = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); using var two = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var binding = new GatewayBinding("11111111-1111-1111-1111-111111111111", ((IPEndPoint)one.Client.LocalEndPoint!).Port, ((IPEndPoint)two.Client.LocalEndPoint!).Port, "02:11:22:33:44:55"); two.Dispose();
            var policy = ExternalGateway.Policy(binding, ["1.1.1.1"], 443, "node.example", Guid.NewGuid().ToString("N")); var text = JsonSerializer.Serialize(policy);
            var start = new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false) };
            using var worker = System.Diagnostics.Process.Start(start)!;
            try {
                await worker.StandardInput.WriteLineAsync(text); await worker.StandardInput.FlushAsync();
                var line = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)); using var ready = JsonDocument.Parse(line!); var row = ready.RootElement;
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
                Assert(row.GetProperty("ready").GetBoolean() && row.GetProperty("vmId").GetString() == binding.VmId && row.GetProperty("runId").GetString() == policy.runId && row.GetProperty("fingerprint").GetString() == hash && row.GetProperty("udpPort").GetInt32() == binding.ListenPort, "C# / Go binding mismatch");
                worker.StandardInput.Close(); await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); Assert(worker.ExitCode == 0, "owner EOF did not stop worker cleanly");
            } finally { if (!worker.HasExited) worker.Kill(true); }
        });
        await Check("isolation-blocks-local-reserved-and-ipv6-destinations", () => Sync(() => {
            foreach (var address in new[] { "0.0.0.0", "10.0.2.2", "127.0.0.1", "100.64.0.1", "169.254.169.254", "172.16.0.1", "172.31.255.255", "192.168.1.1", "192.0.0.1", "198.18.0.1", "224.0.0.1", "255.255.255.255", "::1", "::ffff:127.0.0.1", "fc00::1", "fe80::1" }) Reject(() => IsolationPolicy.ValidateEndpoints([address]), "local or reserved destination allowed: " + address);
            Assert(IsolationPolicy.ValidateEndpoints(["1.1.1.1", "8.8.8.8"]).Length == 2, "public endpoint rejected");
        }));
        await Check("guest-report-cannot-authorize-host-egress", () => Sync(() => {
            var session = new SessionState { NetworkPassed = true, ApplicationAccepted = true, Options = new() { Root = root, NetworkSource = "已有订阅链接" } };
            Reject(() => BoundaryRuntime.Require(session), "guest checks bypassed missing host boundary");
        }));
        await Check("unsupported-provider-cannot-reach-vm-launch", async () => {
            try { await Backends.Open(new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = new() { PlatformId = "unknown", Root = root } }, CancellationToken.None); }
            catch (HandoffException ex) { Assert(ex.Action.Id == "isolation-platform", "wrong launch guard"); return; }
            throw new Exception("open entry reached backend before boundary guard");
        });
        await Check("fresh-home-and-pro-platform-recommendations", () => Sync(() => {
            var fresh = new PlatformFacts("Windows", "x64", "Core", true, true, 16, false, false);
            foreach (var edition in new[] { "Core", "CoreN", "CoreCountrySpecific", "CoreSingleLanguage" })
            {
                Assert(Machine.IsHomeEdition(edition), $"Home edition was not detected: {edition}");
                var home = Platforms.Recommend(fresh with { Edition = edition });
                if (ProductProfile.IsHyperVStandalone)
                {
                    Assert(home.Count == 1 && home[0].Id == "hyperv" && !home[0].Compatible, $"Standalone Home recommendation was wrong: {edition}");
                }
                else
                {
                    Assert(home[0].Id == "virtualbox" && !home.Single(x => x.Id == "hyperv").Compatible, $"Home recommendation was wrong: {edition}");
                }
            }
            Assert(!Machine.IsHomeEdition("Professional") && !Machine.IsHomeEdition(null), "non-Home edition should not show the Home notice");
            var pro = Platforms.Recommend(fresh with { Edition = "Professional" }); Assert(pro[0].Id == "hyperv" && pro[0].Compatible, "Pro should prefer original supported route");
            Assert(Platforms.Recommend(fresh with { Architecture = "arm64" }).All(x => !x.Compatible), "Windows ARM offered unsupported automatic install");
            Assert(Platforms.Recommend(fresh with { VirtualizationReady = false }).All(x => !x.Compatible), "disabled virtualization accepted");
        }));
        await Check("hyperv-standalone-host-preflight-blocks-home-and-win10", () => Sync(() => {
            var proFacts = new PlatformFacts("Windows", "x64", "Professional", true, true, 16, true, false);
            var homeHost = new HostInfo("CoreCountrySpecific", 16L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, 8, true, 26100, null);
            var win10Host = homeHost with { Edition = "Professional", Build = 19045 };
            var armHost = homeHost with { Edition = "Professional", Is64Bit = false };
            var noVirtFacts = proFacts with { VirtualizationReady = false };
            var proHost = homeHost with { Edition = "Professional" };

            if (ProductProfile.IsHyperVStandalone)
            {
                Assert(Machine.HyperVStandaloneIneligibilityReason(homeHost, proFacts) is { Length: > 0 }, "Home host was not blocked in Hyper-V standalone");
                Assert(Machine.HyperVStandaloneIneligibilityReason(win10Host, proFacts) is { Length: > 0 }, "Windows 10 host was not blocked in Hyper-V standalone");
                Assert(Machine.HyperVStandaloneIneligibilityReason(armHost, proFacts) is { Length: > 0 }, "non-x64 host was not blocked in Hyper-V standalone");
                Assert(Machine.HyperVStandaloneIneligibilityReason(proHost, noVirtFacts) is { Length: > 0 }, "disabled virtualization was not blocked in Hyper-V standalone");
                Assert(Machine.HyperVStandaloneIneligibilityReason(proHost, proFacts) is null, "eligible Win11 Pro host was blocked unexpectedly");
                Reject(() => Machine.RequireHyperVStandaloneHostEligible(homeHost, proFacts), "Home host passed RequireHyperVStandaloneHostEligible");
            }
            else
            {
                Assert(Machine.HyperVStandaloneIneligibilityReason(homeHost, proFacts) is null, "Standard edition must not trigger standalone Hyper-V block");
            }
        }));
        await Check("hyperv-preflight-and-ntfs-drive-discovery", () => Sync(() => {
            var proHost = new HostInfo("Professional", 16L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, 8, true, 26100, null);
            var homeHost = proHost with { Edition = "CoreCountrySpecific" };
            var proFacts = new PlatformFacts("Windows", "x64", "Professional", true, true, 16, true, false);
            var prePro = Machine.ReadHyperVPreflight(proHost, proFacts);
            var preHome = Machine.ReadHyperVPreflight(homeHost, proFacts);
            Assert(prePro.EditionEligible && prePro.VirtualizationReady && !preHome.EditionEligible && !preHome.CanOfferEnableHyperV,
                "Hyper-V preflight misclassified Pro vs Home host eligibility");
            var drives = Machine.GetFixedNtfsDrives();
            Assert(drives.Count >= 1 && drives.All(d => !string.IsNullOrWhiteSpace(d.SuggestedWorkspacePath)),
                "Fixed NTFS drive discovery returned no usable drives");
        }));
        await Check("iso-official-url-validation-and-optional-sha-download", async () => {
            Assert(Deployment.IsOfficialMicrosoftDownloadUri("https://software.download.prss.microsoft.com/dbazure/Win11_24H2_x64.iso"),
                "Official Microsoft ISO CDN URL rejected");
            Assert(!Deployment.IsOfficialMicrosoftDownloadUri("http://software.download.prss.microsoft.com/Win11.iso"),
                "Insecure HTTP Microsoft URL accepted");
            Assert(!Deployment.IsOfficialMicrosoftDownloadUri("https://mirror.example.invalid/Win11.iso"),
                "Non-Microsoft domain URL accepted");

            if (!ProductProfile.IsHyperVStandalone)
            {
                var isoDir = Path.Combine(root, "iso-url-dl");
                var opts = new SetupOptions
                {
                    Root = isoDir,
                    PlatformId = "virtualbox",
                    IsoUrl = "https://software.download.prss.microsoft.com/dbazure/Win11_Fixture.iso"
                };
                var payload = Encoding.UTF8.GetBytes("synthetic-official-iso-stream-payload-0123456789");
                var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
                using var http = new HttpClient(new Handler(req => Reply(req, payload)));
                var dep = new Deployment(new Progress<string>(_ => { }), new Progress<DownloadProgress>(_ => { }));
                var (path, computed) = await dep.DownloadIso(opts, CancellationToken.None, http);
                Assert(File.Exists(path) && computed == expectedSha && opts.IsoSha256 == expectedSha && opts.IsoPath == path,
                    "Optional SHA official ISO download did not record computed hash");
            }
        });
        await Check("hyperv-restart-checkpoint-persists-hyperv-restart-action", () => Sync(() => {
            var ws = Path.Combine(root, "hv-restart-checkpoint");
            Paths.EnsureWorkspace(ws);
            var st = new SessionState { Options = new() { Root = ws, PlatformId = "hyperv" } };
            Deployment.RecordHyperVRestartPending(st);
            var reloaded = JsonFile.Read<SessionState>(st.Options.StatePath);
            Assert(reloaded.PendingActions.Any(a => a.Id == "hyperv-restart") && reloaded.Stage.Contains("重启"),
                "Hyper-V restart checkpoint was not persisted");
        }));
        await Check("hyperv-required-host-packages-includes-pwsh-and-skips-vcredist", () => Sync(() => {
            var packages = Deployment.RequiredHostPackages(new() { PlatformId = "hyperv" });
            Assert(packages.Any(p => p.Id == "pwsh") && packages.All(p => p.Id != "vcredist" && p.Id != "vbox"),
                "Hyper-V host package set should include pwsh and skip vcredist/vbox");
        }));
        await Check("downloader-16-thread-parallel-range-and-part-quarantine", async () => {
            var dlDir = Path.Combine(root, "parallel-16-dl");
            Directory.CreateDirectory(dlDir);
            var payload = new byte[64 * 1024];
            new Random(42).NextBytes(payload);
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var rangeRequests = 0;

            using var http = new HttpClient(new Handler(request =>
            {
                if (request.Headers.Range is { } rng && rng.Ranges.SingleOrDefault() is { From: long from, To: long to })
                {
                    Interlocked.Increment(ref rangeRequests);
                    var len = (int)(to - from + 1);
                    var slice = payload.AsSpan((int)from, len).ToArray();
                    var resp = Reply(request, slice, HttpStatusCode.PartialContent);
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                    resp.Headers.AcceptRanges.Add("bytes");
                    return resp;
                }
                var full = Reply(request, payload);
                full.Headers.AcceptRanges.Add("bytes");
                full.Content.Headers.ContentLength = payload.Length;
                return full;
            }));
            using var downloader = new Downloader(http);
            var res = new Resource("parallel-pkg", "Parallel Package", "parallel.bin", "https://cdn.example.invalid/parallel.bin", expectedSha, payload.Length, "MIT");
            var savedPath = await downloader.GetWithThresholdAsync(res, dlDir, 1024, null, CancellationToken.None);
            Assert(rangeRequests == Downloader.DefaultMaxParallelStreams && File.ReadAllBytes(savedPath).SequenceEqual(payload),
                $"Expected {Downloader.DefaultMaxParallelStreams} parallel Range chunks, got {rangeRequests}");

            // Corrupt .part should be quarantined on mismatch
            var badDir = Path.Combine(root, "quarantine-dl");
            Directory.CreateDirectory(badDir);
            var badPart = Path.Combine(badDir, "broken.bin.part");
            File.WriteAllText(badPart, "corrupt-stale-bytes");
            JsonFile.Write(badPart + ".json", new { Sha256 = new string('0', 64), ETag = "\"old\"" });
            using var singleHttp = new HttpClient(new Handler(req => Reply(req, payload)));
            using var qdl = new Downloader(singleHttp);
            var rejected = false;
            try { await qdl.Get(res with { FileName = "broken.bin" }, badDir, null, CancellationToken.None); }
            catch (SetupException) { rejected = true; }
            Assert(rejected && !File.Exists(badPart) && Directory.GetFiles(badDir, "*.quarantine").Length == 1,
                "Corrupt .part was not quarantined after version mismatch");
        });
        await Check("protection-evidence-4d-binds-task-vm-boot-and-config", () => Sync(() => {
            var st = new SessionState
            {
                VmId = "11111111-1111-1111-1111-111111111111",
                Options = new() { WorkspaceId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Country = "US" },
                Completed = ["software"],
                CoreConfigSha256 = new string('f', 64),
                NetworkPassed = true,
                Protection = new()
                {
                    WorkspaceId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    VmId = "11111111-1111-1111-1111-111111111111",
                    ConfigHash = new string('f', 64),
                    BootUtc = "2026-11-25T10:00:00Z",
                    Boundary = new(CheckStatus.Passed),
                    Exit = new(CheckStatus.Passed),
                    Browser = new(CheckStatus.Passed),
                    Dns = new(CheckStatus.Passed)
                }
            };
            if (st.Options.PlatformId == "hyperv")
            {
                Assert(!st.Protection.FourDimensionsPassed(st) && st.Protection.PendingNetworkChecks(st).SequenceEqual(["断线阻断与恢复"]),
                    "Hyper-V 4D evidence must require Outage pass");
                st.Protection.Outage = new(CheckStatus.Passed);
            }
            Assert(st.Protection.FourDimensionsPassed(st), "Matched 4D evidence did not pass");
            st.VmId = "22222222-2222-2222-2222-222222222222";
            Assert(!st.Protection.FourDimensionsPassed(st), "Changing VmId left 4D evidence passing");
            st.VmId = "11111111-1111-1111-1111-111111111111";
            st.RestartBootBefore = "2026-11-25T10:00:00Z";
            Assert(!st.Protection.FourDimensionsPassed(st), "Pending guest restart left 4D evidence passing");
        }));
        await Check("mac-recommendation-does-not-claim-windows-exe-support", () => Sync(() => {
            var mac = new PlatformFacts("macOS", "arm64", "", true, true, 16, false, false);
            Assert(Platforms.Recommend(mac)[0].Id == "fusion" && Platforms.Recommend(mac).All(x => !x.Automatic), "Mac claimed Windows EXE automation");
            Assert(Platforms.Recommend(mac with { ParallelsInstalled = true })[0].Id == "parallels", "existing licensed route not preferred");
        }));
        await Check("appearance-persistence-invalid-color-and-contrast", () => Sync(() => {
            var file = Path.Combine(root, "appearance-fixture.json"); var chosen = new Appearance("fixture", "#8732AC", "#16202C") { Opacity = 0.05 }; chosen.Save(file);
            Assert(Appearance.Load(file) == chosen, "custom appearance did not persist");
            Reject(() => Appearance.Validate(chosen with { Accent = "invalid" }), "invalid color accepted");
            Reject(() => Appearance.Validate(chosen with { Opacity = 0.04 }), "opacity below 5% accepted");
            Reject(() => Appearance.Validate(chosen with { Opacity = 1.01 }), "opacity above 100% accepted");
            foreach (var preset in Appearance.Presets) { var bg = Appearance.Color(preset.Background); Assert(Appearance.Contrast(bg, Appearance.Legible(bg)) >= 4.5, "illegible foreground"); }
        }));
        await Check("windows-answer-is-well-formed-and-does-not-embed-plaintext-password", () => Sync(() => {
            const string password = "fixture-<>&-password"; var text = WindowsSeed.Answer(new SetupOptions { UserName = "FixtureUser" }, password);
            var xml = System.Xml.Linq.XDocument.Parse(text); System.Xml.Linq.XNamespace ns = "urn:schemas-microsoft-com:unattend";
            Assert(!text.Contains(password) && xml.Descendants(ns + "PlainText").All(x => x.Value == "false"), "plaintext Windows password");
            Assert(xml.Descendants(ns + "DiskID").All(x => x.Value == "0"), "unexpected target disk");
        }));
        await Check("embedded-guest-runtime-helper-present", () => Sync(() => {
            var dll = Catalog.EmbeddedBytes("YamlDotNet.dll"); Assert(dll.Length > 1000 && dll[0] == 'M' && dll[1] == 'Z', "guest YAML runtime missing");
        }));
        await Check("local-path-boundary", () => Sync(() => { Assert(Paths.Under(root, "safe/file.txt").StartsWith(Path.GetFullPath(root)), "valid path rejected"); Reject(() => Paths.Under(root, "../escape.txt"), "path traversal allowed"); Reject(() => Paths.ValidateRoot("C:\\"), "drive root allowed"); Reject(() => Paths.ValidateRoot(@"\\server\share\folder"), "network directory allowed"); }));
        await Check("protected-system-directory", () => Sync(() => Reject(() => Paths.ValidateRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Claude")), "system directory allowed")));
        await Check("workspace-will-not-adopt-unrelated-directory", () => Sync(() =>
        {
            var folder = Path.Combine(root, "unrelated"); Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "keep.txt"), "fixture");
            Reject(() => Paths.EnsureWorkspace(folder), "unrelated directory adopted");
            var fresh = Path.Combine(root, "owned"); Paths.EnsureWorkspace(fresh); Paths.EnsureWorkspace(fresh); Assert(File.Exists(Path.Combine(fresh, ".claude-setup-workspace.json")), "workspace marker missing");
        }));
        await Check("credential-roundtrip-and-no-plaintext", () => Sync(() =>
        {
            var privateRoot = Path.Combine(root, "private"); var secrets = new Secrets { VmPassword = "  fixture-$#=【pass】  ", SubscriptionUrl = "https://example.invalid/sub?token=fixture" };
            SecretStore.Save(privateRoot, secrets); var read = SecretStore.Load(privateRoot)!;
            Assert(read.VmPassword == secrets.VmPassword && read.SubscriptionUrl == secrets.SubscriptionUrl, "secret changed");
            Assert(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(privateRoot, "credentials.dpapi"))).Contains(secrets.VmPassword), "plaintext store");
            SecretStore.Forget(privateRoot); Assert(SecretStore.Load(privateRoot) is null, "secret not removed");
        }));
        await Check("private-file-disposal", () => Sync(() => { string file; using (var secret = new PrivateFile(Path.Combine(root, "temporary"), "test-only")) { file = secret.FileName; Assert(File.Exists(file), "temporary missing"); } Assert(!File.Exists(file), "temporary remains"); }));
        await Check("clash-config-node-selection", () => Sync(() =>
        {
            var input = "proxies:\n  - name: '我的节点'\n    type: socks5\n    server: 192.0.2.10\n    port: 1080\n    username: test\n    password: '  p#=$  '\nrules: ['MATCH,DIRECT']\n";
            var parsed = NetworkImport.Parse(input); Assert(parsed.Nodes.Count == 1, "node missing");
            var config = NetworkImport.CoreConfig(parsed.Nodes[0]); using var json = JsonDocument.Parse(config);
            File.WriteAllText(Path.Combine(root, "core-test.yaml"), config, new UTF8Encoding(false));
            Assert(json.RootElement.GetProperty("proxies")[0].GetProperty("password").GetString() == "  p#=$  ", "password whitespace changed");
            Assert(json.RootElement.GetProperty("rules")[0].GetString() == "MATCH,Claude", "untrusted source rules used");
        }));
        await Check("uri-http-credentials", () => Sync(() => { var node = NetworkImport.Parse("https://user:p%40ss@192.0.2.11:443#Mine").Nodes.Single(); Assert(node.Type == "http" && node.Port == 443 && node.Json.Contains("p@ss"), "URI credentials changed"); }));
        await Check("uri-vless-websocket", () => Sync(() => { var n = NetworkImport.Parse("vless://11111111-1111-1111-1111-111111111111@node.example:443?security=tls&type=ws&path=%2Fapi&sni=node.example#Node").Nodes.Single(); Assert(n.Type == "vless" && n.Json.Contains("ws-opts"), "VLESS not parsed"); }));
        await Check("base64-node-list", () => Sync(() => { var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("socks5://192.0.2.12:1080#One")); Assert(NetworkImport.Parse(encoded).Nodes.Count == 1, "base64 list failed"); }));
        await Check("external-plugin-rejected", () => Sync(() => Reject(() => NetworkImport.Parse("proxies:\n- {name: x, type: ss, server: example.invalid, port: 443, plugin: arbitrary.exe}"), "external plugin allowed")));
        await Check("subscription-certificate-option-preserved",()=>Sync(()=>{var n=NetworkImport.Parse("proxies:\n- {name: x, type: trojan, server: example.invalid, port: 443, password: sample, skip-cert-verify: true}").Nodes.Single();Assert(n.Json.Contains("\"skip-cert-verify\":true"),"original certificate option lost");}));
        await Check("same-name-but-distinct-routes-are-preserved",()=>Sync(()=>{var list=NetworkImport.Parse("socks5://192.0.2.1:1#same\nsocks5://192.0.2.2:2#same");Assert(list.Nodes.Count==2 && list.Unsupported==0,"distinct routes with the same display name must be retained");}));
        await Check("invalid-port-rejected", () => Sync(() => Reject(() => NetworkImport.Validate(new() { ["name"] = "test", ["type"] = "socks5", ["server"] = "example.invalid", ["port"] = 70000 }), "bad port allowed")));
        await Check("source-state-does-not-serialize-secrets", () => Sync(() =>
        {
            var o = new SetupOptions { Root = root, IsoUrl = "https://example.invalid/secret-query" }; var state = new SessionState { Options = o }; state.Save();
            var text = File.ReadAllText(o.StatePath); Assert(!text.Contains("secret-query") && !text.Contains("VmPassword"), "private data in state");
            Assert(JsonFile.Read<SessionState>(o.StatePath).Status == "待配置", "state roundtrip failed");
        }));
        await Check("vm-list-parser", () => Sync(() => { var list = VirtualBox.ParseList("\"Claude-Workspace\" {11111111-1111-1111-1111-111111111111}\r\n"); Assert(list.Count == 1 && list[0].Name == "Claude-Workspace", "VM inventory parse failed"); }));
        await Check("vm-same-name-collision-does-not-overwrite", async () =>
        {
            var fake = new FakeRunner(args => args.SequenceEqual(new[] { "list", "vms" }) ? "\"Claude-Workspace\" {11111111-1111-1111-1111-111111111111}\n" : "");
            var box = new VirtualBox(fake, "fixture-vbox"); var state = new SessionState { Options = new() { Root = Path.Combine(root, "collision") } };
            await RejectAsync(async () => await box.EnsureMachine(state, CancellationToken.None), "existing VM overwritten");
            Assert(!fake.Commands.Any(a => a[0] == "createvm"), "create called after collision");
        });
        await Check("vm-resume-is-scoped-to-recorded-directory", async () =>
        {
            var id = "11111111-1111-1111-1111-111111111111";
            var state = new SessionState { VmId = id, Options = new() { Root = Path.Combine(root, "resume-vm") } };
            var config = Path.GetFullPath(Path.Combine(state.Options.VmDirectory, state.Options.VmName + ".vbox")).Replace("\\", "\\\\");
            var fake = new FakeRunner(args => args[0] == "list" ? "\"Claude-Workspace\" {" + id + "}\n" : "CfgFile=\"" + config + "\"\n");
            Assert(await new VirtualBox(fake, "fixture-vbox").EnsureMachine(state, CancellationToken.None) == id, "resume rejected");
            Assert(!fake.Commands.Any(a => a[0] == "createvm"), "resume created duplicate");
            var sibling = new FakeRunner(args => args[0] == "list" ? "\"Claude-Workspace\" {" + id + "}\n" : "CfgFile=\"" + config.Replace("Claude-Workspace", "Claude-Workspace-Other") + "\"\n");
            await RejectAsync(async () => await new VirtualBox(sibling, "fixture-vbox").EnsureMachine(state, CancellationToken.None), "similar directory accepted");
            var wrong = new FakeRunner(args => args[0] == "list" ? "\"Claude-Workspace\" {" + id + "}\n" : "CfgFile=\"C:\\\\wrong\\\\Claude.vbox\"\n");
            await RejectAsync(async () => await new VirtualBox(wrong, "fixture-vbox").EnsureMachine(state, CancellationToken.None), "foreign VM directory accepted");
        });
        await Check("guest-password-is-never-command-line-data", async () =>
        {
            var fake = new FakeRunner(_ => "fixture-output"); var box = new VirtualBox(fake, "fixture-vbox");
            var state = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = new() { Root = Path.Combine(root, "guest-call") } };
            var secret = new Secrets { VmPassword = "fixture-$#-secret" };
            await box.GuestRun(state, secret, @"C:\Windows\System32\whoami.exe", [], CancellationToken.None);
            Assert(fake.Commands.Single().Contains("--passwordfile") && !fake.Commands.Single().Any(a => a.Contains(secret.VmPassword)), "password in command args");
            Assert(!Directory.EnumerateFiles(state.Options.Private, "*.txt").Any(), "temporary credential remains");
        });
        await Check("catalog-hashes-and-official-https", () => Sync(() => { var list = Catalog.Resources; Assert(list.Count == 7 && list.Select(r => r.Id).ToHashSet().SetEquals(new[]{"vcredist","vbox","pwsh","adspower","windows-media","clash","bootstrap-core"}), "catalog invalid"); Assert(list.All(r => r.Sha256.Length == 64 && new Uri(r.Url).Scheme == "https" && r.Size > 0), "unverified resource"); }));
        var bytes = Encoding.UTF8.GetBytes("fixture resource for strict resume validation"); var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Resource Resource(string name) => new("fixture", "Fixture", name, "https://example.invalid/fixture", hash, bytes.Length, "test-only");
        await Check("download-hash-and-cache", async () =>
        {
            int requests = 0; using var http = new HttpClient(new Handler(request => { requests++; return Reply(request, bytes); })); using var downloader = new Downloader(http);
            var file = await downloader.Get(Resource("download.bin"), root, null, CancellationToken.None); Assert(File.ReadAllBytes(file).SequenceEqual(bytes), "content mismatch");
            var progress = new List<DownloadProgress>(); await downloader.Get(Resource("download.bin"), root, new ProgressSink<DownloadProgress>(progress), CancellationToken.None); Assert(requests == 1, "verified cache redownloaded");
            Assert(progress.Count == 1 && progress[0].FromCache && progress[0].Received == bytes.Length && progress[0].Display.Contains("已核验缓存"), "cache reuse left stale download progress");
        });
        await Check("strict-resume-content-range", async () =>
        {
            var name = "resume.bin"; File.WriteAllBytes(Path.Combine(root, name + ".part"), bytes[..8]); JsonFile.Write(Path.Combine(root, name + ".part.json"), new { Sha256 = hash, ETag = "\"fixture\"" });
            using var http = new HttpClient(new Handler(request => { Assert(request.Headers.Range?.Ranges.Single().From == 8, "Range missing"); var reply = Reply(request, bytes[8..], HttpStatusCode.PartialContent); reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(8, bytes.Length - 1, bytes.Length); return reply; }));
            using var downloader = new Downloader(http); var file = await downloader.Get(Resource(name), root, null, CancellationToken.None); Assert(File.ReadAllBytes(file).SequenceEqual(bytes), "resume corrupt");
        });
        await Check("server-ignoring-range-restarts-safely", async () =>
        {
            var name = "restart.bin"; File.WriteAllBytes(Path.Combine(root, name + ".part"), bytes[..8]); JsonFile.Write(Path.Combine(root, name + ".part.json"), new { Sha256 = hash, ETag = "\"fixture\"" });
            using var http = new HttpClient(new Handler(request => Reply(request, bytes))); using var downloader = new Downloader(http);
            var file = await downloader.Get(Resource(name), root, null, CancellationToken.None); Assert(File.ReadAllBytes(file).SequenceEqual(bytes), "old data appended");
        });
        await Check("incorrect-resume-offset-rejected", async () =>
        {
            var name = "offset.bin"; File.WriteAllBytes(Path.Combine(root, name + ".part"), bytes[..8]); JsonFile.Write(Path.Combine(root, name + ".part.json"), new { Sha256 = hash });
            using var http = new HttpClient(new Handler(request => { var reply = Reply(request, bytes[8..], HttpStatusCode.PartialContent); reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(9, bytes.Length, bytes.Length + 1); return reply; }));
            using var downloader = new Downloader(http); await RejectAsync(async () => await downloader.Get(Resource(name), root, null, CancellationToken.None), "invalid Content-Range accepted");
        });
        await Check("bad-hash-never-published", async () =>
        {
            using var http = new HttpClient(new Handler(request => Reply(request, new byte[bytes.Length]))); using var downloader = new Downloader(http);
            await RejectAsync(async () => await downloader.Get(Resource("bad.bin"), root, null, CancellationToken.None), "bad hash accepted"); Assert(!File.Exists(Path.Combine(root, "bad.bin")), "corrupt final published");
        });
        await Check("existing-corrupt-cache-is-preserved-and-rejected", async () =>
        {
            var path = Path.Combine(root, "existing.bin"); File.WriteAllText(path, "do-not-overwrite");
            using var http = new HttpClient(new Handler(_ => throw new Exception("no network expected"))); using var downloader = new Downloader(http);
            await RejectAsync(async () => await downloader.Get(Resource("existing.bin"), root, null, CancellationToken.None), "corrupt cache accepted");
            Assert(File.ReadAllText(path) == "do-not-overwrite", "existing file overwritten");
        });
        await Check("http-resource-rejected", async () =>
        {
            using var http = new HttpClient(new Handler(_ => throw new Exception("HTTP must not be attempted"))); using var downloader = new Downloader(http);
            await RejectAsync(async () => await downloader.Get(Resource("http.bin") with { Url = "http://example.invalid/fixture" }, root, null, CancellationToken.None), "HTTP allowed");
        });
        await Check("unsafe-resource-name-rejected", async () =>
        {
            using var http = new HttpClient(new Handler(_ => throw new Exception("request must not happen"))); using var downloader = new Downloader(http);
            await RejectAsync(async () => await downloader.Get(Resource("../escape.bin"), root, null, CancellationToken.None), "resource traversal allowed");
        });
        await Check("sensitive-errors-not-echoed", () => Sync(() => { var secret = "not-a-real-password-123"; Assert(!Redaction.SafeError(new IOException(secret)).Contains(secret), "secret leaked"); }));
        await Check("workspace-lock-prevents-busy-stale-overwrite-and-allows-owner-saves", () => Sync(() => {
            var taskRoot = Path.Combine(root, "concurrent-lock-fixture");
            Paths.EnsureWorkspace(taskRoot);
            var owner = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Stage = "6 / 7  初始阶段", Options = new() { Root = taskRoot } };
            owner.Completed.Add("guest-files");
            owner.Save();
            var stale = JsonFile.Read<SessionState>(owner.Options.StatePath);
            Thread.Sleep(20);
            using (var held = WorkspaceLock.Acquire(owner))
            {
                owner.Stage = "7 / 7  持有锁实例最新阶段";
                owner.Completed.Add("software");
                Assert(SetupWindow.TrySaveTaskState(owner) == TaskSaveOutcome.Saved, "lock owner could not checkpoint");
                Assert(SetupWindow.TrySaveTaskState(stale) == TaskSaveOutcome.LockedByAnotherInstance, "unowned instance bypassed .setup.lock");
                var duringLock = JsonFile.Read<SessionState>(owner.Options.StatePath);
                Assert(duringLock.Completed.Contains("software") && duringLock.Stage.StartsWith("7 / 7"), "stale instance overwrote locked workspace");
            }
            Assert(SetupWindow.TrySaveTaskState(stale) == TaskSaveOutcome.KeptNewer, "stale snapshot overwrote newer unlocked checkpoint");
            Assert(JsonFile.Read<SessionState>(owner.Options.StatePath).Completed.Contains("software"), "software milestone was lost after lock release");
        }));
        await Check("secret-store-save-merged-preserves-hidden-and-unloaded-fields", () => Sync(() => {
            var priv = Path.Combine(root, "secret-merge-fixture", "private");
            SecretStore.Save(priv, new Secrets { VmPassword = "InitialPassword!123", AdsPowerApiKey = "fictional-ads-key", SubscriptionUrl = "https://example.invalid/sub", SelectedNodeJson = "{\"name\":\"N\",\"type\":\"socks5\",\"server\":\"1.1.1.1\",\"port\":1080}" });
            SecretStore.SaveMerged(priv, new Secrets { VmPassword = "UpdatedPassword!456" }, preserveHiddenNetwork: true, preserveUnloadedSecrets: true);
            var merged = SecretStore.Load(priv)!;
            Assert(merged.VmPassword == "UpdatedPassword!456" && merged.AdsPowerApiKey == "fictional-ads-key" && merged.SubscriptionUrl == "https://example.invalid/sub" && merged.SelectedNodeJson.Contains("1.1.1.1"), "hidden or unloaded secrets were wiped");
        }));
        await Check("resource-stamp-ignores-host-only-bootstrap-core-updates", () => Sync(() => {
            var baseline = Catalog.Resources;
            var changedHost = baseline.Select(r => r.Id is "bootstrap-core" or "vbox" or "windows-media" ? r with { Sha256 = new string('f', 64) } : r).ToList();
            var changedGuest = baseline.Select(r => r.Id == "clash" ? r with { Sha256 = new string('e', 64) } : r).ToList();
            var changedRuntime = baseline.Select(r => r.Id == "vcredist" ? r with { Sha256 = new string('d', 64) } : r).ToList();
            Assert(ResumePlan.ComputeResourceStamp(baseline) == ResumePlan.ComputeResourceStamp(changedHost), "host-only resource hash triggered guest file re-transfer");
            Assert(ResumePlan.ComputeResourceStamp(baseline) != ResumePlan.ComputeResourceStamp(changedGuest), "guest resource update was not detected");
            Assert(ResumePlan.ComputeResourceStamp(baseline) != ResumePlan.ComputeResourceStamp(changedRuntime), "guest runtime is missing from the resource checkpoint");
        }));
        await Check("vbox-nem-compatibility-auto-migrates-default-task-to-1-cpu-and-is-idempotent", async () => {
            var state = OwnedVm("nem-auto-migrate");
            state.Options.AcceptChanges = true;
            state.Options.CpuCount = 4;
            var curCpu = "4"; var curParavirt = "minimal"; var curApic = "off"; var curIoApic = "on"; var curX2Apic = "off"; var curHpet = "on";
            string NemInfo() => VmInfo(state, "poweroff", true) + $"cpus={curCpu}\napic=\"{curApic}\"\nioapic=\"{curIoApic}\"\nparavirtprovider=\"{curParavirt}\"\nx2apic=\"{curX2Apic}\"\nhpet=\"{curHpet}\"\n";
            var fake = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] == "modifyvm") {
                    for (var i = 2; i + 1 < args.Length; i += 2) {
                        if (args[i] == "--cpus") curCpu = args[i + 1];
                        else if (args[i] == "--apic") curApic = args[i + 1];
                        else if (args[i] == "--x86-x2apic") curX2Apic = args[i + 1];
                        else if (args[i] == "--ioapic") curIoApic = args[i + 1];
                        else if (args[i] == "--paravirt-provider") curParavirt = args[i + 1];
                        else if (args[i] == "--x86-hpet") curHpet = args[i + 1];
                    }
                    return "";
                }
                return NemInfo();
            });
            var vbox = new VirtualBox(fake, "fixture-vbox");
            var migrated = await vbox.EnsureNemCompatibility(state, CancellationToken.None, hostNemOverride: true);
            Assert(migrated && curCpu == "1" && curApic == "on" && curIoApic == "on" && curParavirt == "default" && curX2Apic == "on" && curHpet == "off" && state.Options.CpuCount == 1, "legacy default task was not migrated to NEM-safe 1-vCPU profile");
            var modifyCount = fake.Commands.Count(c => c[0] == "modifyvm");
            Assert(!await vbox.EnsureNemCompatibility(state, CancellationToken.None, hostNemOverride: true) && fake.Commands.Count(c => c[0] == "modifyvm") == modifyCount, "already compatible VM was modified again");
        });
        await Check("vbox-nem-compatibility-respects-customer-custom-cpu-configuration", async () => {
            var state = OwnedVm("nem-respects-custom");
            state.Options.AcceptChanges = true;
            state.Options.CpuCount = 4;
            state.Options.ManualCpuConfirmed = true;
            var fake = new FakeRunner(args => args[0] == "list"
                ? $"\"Claude-Workspace\" {{{state.VmId}}}\n"
                : VmInfo(state, "poweroff", true) + "cpus=4\napic=\"on\"\nioapic=\"on\"\nparavirtprovider=\"default\"\nx2apic=\"on\"\nhpet=\"off\"\n");
            var migrated = await new VirtualBox(fake, "fixture-vbox").EnsureNemCompatibility(state, CancellationToken.None, hostNemOverride: true);
            Assert(!migrated && fake.Commands.All(c => c[0] != "modifyvm") && state.Options.CpuCount == 4 && state.Options.ManualCpuConfirmed, "customer custom CPU configuration was unexpectedly overridden");
        });
        await Check("vbox-nem-compatibility-leaves-a-running-vm-with-no-display-alone", async () => {
            var state = OwnedVm("nem-no-automatic-poweroff");
            state.Options.AcceptChanges = true;
            state.Options.CpuCount = 2;
            var fake = new FakeRunner(args => args[0] == "list"
                ? $"\"Claude-Workspace\" {{{state.VmId}}}\n"
                : VmInfo(state, "running", true) + "VideoMode=\"0,0,0\"@0,0 1\ncpus=2\n");
            Assert(!await new VirtualBox(fake, "fixture-vbox").EnsureNemCompatibility(state, CancellationToken.None, hostNemOverride: true),
                "Missing display triggered an automatic VM repair");
            Assert(fake.Commands.All(c => c[0] is "list" or "showvminfo") && state.Options.CpuCount == 2,
                "A running guest was stopped or configured without explicit repair");
        });
        foreach (var scenario in new[] { "saved", "save-unconfirmed", "old-log-only", "gui-log", "wrong-network" })
        await Check("vbox-framebuffer-recovery-" + scenario, async () => {
            var state = OwnedVm("framebuffer-" + scenario);
            var log = Path.Combine(state.Options.VmDirectory, "Logs", "VBox.log");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            const string error = "00:25:28.383281 ERROR [COM]: aComponent={DisplayWrap} aText={AttachFramebuffer: Framebuffer already attached to 0}";
            var header = "00:00:00.490463 Executable: C:\\Program Files\\Oracle\\VirtualBox\\" +
                (scenario == "gui-log" ? "VirtualBoxVM.exe" : "VBoxHeadless.exe");
            File.WriteAllText(log, header + "\n" + (scenario == "old-log-only" ? "Normal startup" : error));
            if (scenario == "old-log-only") File.WriteAllText(log + ".1", header + "\n" + error);
            var mode = "running";
            var runner = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] == "controlvm") {
                    Assert(args.SequenceEqual(new[] {"controlvm", state.VmId, "savestate"}), "Unexpected VM state command");
                    mode = scenario == "save-unconfirmed" ? "poweroff" : "saved";
                    return "";
                }
                if (args[0] == "startvm") {
                    Assert(mode == "saved", "Started a powered-off VM");
                    Assert(args.SequenceEqual(new[] {"startvm", state.VmId, "--type", "headless"}), "Wrong VM start parameters");
                    mode = "running";
                    return "";
                }
                var info = VmInfo(state, mode, true);
                return scenario == "wrong-network" ? info.Replace("nic1=\"none\"", "nic1=\"nat\"") : info;
            });
            var vbox = new VirtualBox(runner, "fixture-vbox");
            if (scenario == "saved") {
                await vbox.RecoverFramebufferConflict(state, CancellationToken.None);
                Assert(runner.Commands.Count(a => a[0] == "controlvm") == 1 && runner.Commands.Count(a => a[0] == "startvm") == 1,
                    "Recovery never completed or made duplicate state changes");
            } else {
                await RejectAsync(() => vbox.RecoverFramebufferConflict(state, CancellationToken.None), "Invalid recovery was allowed");
                Assert(runner.Commands.All(a => a[0] != "startvm") &&
                       runner.Commands.Count(a => a[0] == "controlvm") == (scenario == "save-unconfirmed" ? 1 : 0), "Rejected recovery mutated the VM");
            }
        });
        await Check("vbox-force-stop-and-repair-recovers-stuck-running-vm", async () => {
            var state = OwnedVm("nem-force-repair");
            state.Options.CpuCount = 4;
            state.Options.ManualCpuConfirmed = true;
            var curMode = "running"; var curCpu = "4"; var curApic = "off"; var curIoApic = "on"; var curParavirt = "minimal"; var curX2Apic = "off"; var curHpet = "on";
            var fake = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] == "controlvm" && args[2] == "poweroff") { curMode = "poweroff"; return ""; }
                if (args[0] == "modifyvm") {
                    for (var i = 2; i + 1 < args.Length; i += 2) {
                        if (args[i] == "--cpus") curCpu = args[i + 1];
                        else if (args[i] == "--apic") curApic = args[i + 1];
                        else if (args[i] == "--x86-x2apic") curX2Apic = args[i + 1];
                        else if (args[i] == "--ioapic") curIoApic = args[i + 1];
                        else if (args[i] == "--paravirt-provider") curParavirt = args[i + 1];
                        else if (args[i] == "--x86-hpet") curHpet = args[i + 1];
                    }
                    return "";
                }
                return VmInfo(state, curMode, true) + $"cpus={curCpu}\napic=\"{curApic}\"\nioapic=\"{curIoApic}\"\nparavirtprovider=\"{curParavirt}\"\nx2apic=\"{curX2Apic}\"\nhpet=\"{curHpet}\"\n";
            });
            await new VirtualBox(fake, "fixture-vbox").ForceStopAndRepair(state, CancellationToken.None, hostNemOverride: true);
            Assert(curMode == "poweroff" && curCpu == "1" && curApic == "on" && curX2Apic == "on" && curParavirt == "default" && curHpet == "off" && state.Options.CpuCount == 1 && !state.Options.ManualCpuConfirmed, "stuck running VM was not powered off and repaired to 1-vCPU clean profile");
        });
        await Check("vbox-cleanup-windows-media-ejects-dvd-and-floppy-safely-on-running-vm", async () => {
            var state = OwnedVm("media-cleanup-running");
            var aux = Paths.Under(state.Options.Private, "unattended");
            Directory.CreateDirectory(aux);
            var viso = Path.Combine(aux, "setup-aux-iso.viso");
            var floppy = Path.Combine(aux, "setup-aux-floppy.img");
            var userIso = Path.Combine(state.Options.Root, "Windows.iso");
            File.WriteAllText(viso, "viso"); File.WriteAllText(floppy, "floppy"); File.WriteAllText(userIso, "iso");
            var info = VmInfo(state, "running", true) +
                $"\"SATA-1-0\"=\"{userIso.Replace("\\", "\\\\")}\"\n" +
                $"\"SATA-2-0\"=\"{viso.Replace("\\", "\\\\")}\"\n" +
                $"\"Floppy-0-0\"=\"{floppy.Replace("\\", "\\\\")}\"\n";
            var fake = new FakeRunner(args => args[0] == "showvminfo" ? info : "");
            await new VirtualBox(fake, "fixture-vbox").CleanupWindowsMedia(state, CancellationToken.None);
            var attaches = fake.Commands.Where(c => c[0] == "storageattach").ToList();
            Assert(attaches.Count == 3 && attaches.All(c => c.Contains("emptydrive") && c.Contains("--forceunmount") && !c.Contains("none")), "running VM media cleanup used mutable-only --medium none or missed floppy");
            var closes = fake.Commands.Where(c => c[0] == "closemedium").ToList();
            Assert(closes.Count == 2 && closes.Any(c => c[1] == "dvd" && c[2] == viso) && closes.Any(c => c[1] == "floppy" && c[2] == floppy) && !closes.Any(c => c[2] == userIso), "wrong media closed in VBoxSVC");
            Assert(!Directory.Exists(aux) && File.Exists(userIso), "auxiliary folder remained or user ISO was deleted");
        });
        await Check("node-exit-probe-parses-geoip-and-converts-iana-timezone-while-rejecting-private-ip", () => Sync(() => {
            var ipsb = NodeExitProbe.ParseGeoJson("{\"ip\":\"1.1.1.1\",\"country_code\":\"JP\",\"timezone\":\"Asia/Tokyo\"}", 142);
            Assert(ipsb.ExitIp == "1.1.1.1" && ipsb.CountryCode == "JP" && ipsb.WindowsTimeZoneId == "Tokyo Standard Time" && ipsb.SupportedRegion && ipsb.LatencyMs == 142, "ip.sb GeoIP parse or IANA->Windows timezone conversion failed");
            var ipwho = NodeExitProbe.ParseGeoJson("{\"success\":true,\"ip\":\"8.8.8.8\",\"country_code\":\"KR\",\"timezone\":{\"id\":\"Asia/Seoul\"}}", 85);
            Assert(ipwho.CountryCode == "KR" && ipwho.WindowsTimeZoneId == "Korea Standard Time" && ipwho.SupportedRegion, "ipwho.is nested timezone parse failed");
            var ipinfo = NodeExitProbe.ParseGeoJson("{\"ip\":\"9.9.9.9\",\"country\":\"NL\",\"timezone\":\"Europe/Amsterdam\"}", 190);
            Assert(ipinfo.CountryCode == "NL" && ipinfo.WindowsTimeZoneId == "W. Europe Standard Time" && ipinfo.SupportedRegion, "ipinfo.io parse failed");
            Reject(() => NodeExitProbe.ParseGeoJson("{\"ip\":\"10.0.0.8\",\"country_code\":\"US\",\"timezone\":\"America/Los_Angeles\"}"), "private exit IP accepted");
            Reject(() => NodeExitProbe.ParseGeoJson("{\"ip\":\"127.0.0.1\",\"country_code\":\"US\",\"timezone\":\"America/Los_Angeles\"}"), "loopback exit IP accepted");
            Reject(() => NodeExitProbe.ParseGeoJson("{\"ip\":\"198.51.100.25\",\"country_code\":\"US\",\"timezone\":\"America/Los_Angeles\"}"), "reserved documentation IP accepted");
        }));
        await Check("outbound-interface-classifier-distinguishes-physical-and-virtual-tun", () => Sync(() => {
            var physical = NodeExitProbe.DescribeOutboundInterface("WLAN", "Intel(R) Wi-Fi 6E AX211 160MHz", System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211);
            var ethernet = NodeExitProbe.DescribeOutboundInterface("以太网", "Realtek PCIe GbE Family Controller", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet);
            var metaTun = NodeExitProbe.DescribeOutboundInterface("Meta", "Meta Tunnel", (System.Net.NetworkInformation.NetworkInterfaceType)53);
            var wintun = NodeExitProbe.DescribeOutboundInterface("tun0", "Wintun Userspace Tunnel", System.Net.NetworkInformation.NetworkInterfaceType.Unknown);
            Assert(physical == "物理网卡 WLAN" && ethernet == "物理网卡 以太网", "physical NIC was misclassified");
            Assert(metaTun.Contains("虚拟 TUN/代理接口 Meta") && wintun.Contains("虚拟 TUN/代理接口 tun0"), "virtual TUN adapter was not flagged");
        }));
        await Check("nem-multicore-warning-targets-virtualbox-home-and-nem-hosts", () => Sync(() => {
            var homeWarn = SetupOptions.MultiCoreNemWarning("virtualbox", 2, hostNemOverride: true, hostEditionOverride: "CoreCountrySpecific");
            var proWarn = SetupOptions.MultiCoreNemWarning("virtualbox", 2, hostNemOverride: true, hostEditionOverride: "Professional");
            Assert(homeWarn is not null && homeWarn.Contains("家庭版") && homeWarn.Contains("0x0"), "home NEM multi-core warning missing key details");
            Assert(proWarn is not null && !proWarn.Contains("家庭版"), "non-home host incorrectly showed home edition clause");
            Assert(SetupOptions.MultiCoreNemWarning("virtualbox", 1, true, "CoreCountrySpecific") is null, "1-core config triggered multi-core warning");
            Assert(SetupOptions.MultiCoreNemWarning("virtualbox", 2, false, "CoreCountrySpecific") is null, "non-NEM host triggered NEM warning");
            Assert(SetupOptions.MultiCoreNemWarning("workstation", 4, true, "CoreCountrySpecific") is null, "non-VirtualBox platform triggered VirtualBox warning");
            Assert(!SetupWindow.ShouldOfferMultiCoreBlankRecovery("virtualbox", 2, true, TimeSpan.FromSeconds(24)), "blank recovery offered too early");
            Assert(!SetupWindow.ShouldOfferMultiCoreBlankRecovery("virtualbox", 1, true, TimeSpan.FromSeconds(30)), "blank recovery offered for 1-core VM");
            Assert(!SetupWindow.ShouldOfferMultiCoreBlankRecovery("workstation", 2, true, TimeSpan.FromSeconds(30)), "blank recovery offered for non-VirtualBox VM");
            Assert(SetupWindow.ShouldOfferMultiCoreBlankRecovery("virtualbox", 2, true, TimeSpan.FromSeconds(25)), "blank recovery not offered after 25s on 2-core VirtualBox");
        }));
        await Check("gateway-cleanup-removes-stale-hashed-executables-only", () => Sync(() => {
            var dir = Path.Combine(root, "gateway-cleanup");
            Directory.CreateDirectory(dir);
            var current = Path.Combine(dir, "ClaudeNetworkGateway.aaaaaaaaaaaaaaaa.exe");
            var stale = Path.Combine(dir, "ClaudeNetworkGateway.bbbbbbbbbbbbbbbb.exe");
            var locked = Path.Combine(dir, "ClaudeNetworkGateway.cccccccccccccccc.exe");
            var custom = Path.Combine(dir, "ClaudeNetworkGateway.custom.exe");
            File.WriteAllText(current, "cur");
            File.WriteAllText(stale, "old");
            File.WriteAllText(locked, "busy");
            File.WriteAllText(custom, "keep");
            using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                ExternalGateway.CleanupStaleExecutables(dir, current);
            Assert(File.Exists(current) && !File.Exists(stale) && File.Exists(locked) && File.Exists(custom), "stale gateway cleanup deleted wrong files or failed on locked file");
        }));
        await Check("claudome-core-is-cross-platform-and-free-of-wpf-or-registry-dependencies", () => Sync(() => {
            var coreAssembly = typeof(SetupOptions).Assembly;
            var referenced = coreAssembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();
            var forbidden = new[] { "PresentationFramework", "PresentationCore", "WindowsBase", "System.Management", "Microsoft.Win32.Registry" };
            Assert(!referenced.Any(name => forbidden.Contains(name, StringComparer.OrdinalIgnoreCase)),
                "Claudome.Core unexpectedly referenced Windows-only assembly: " + string.Join(", ", referenced.Where(name => forbidden.Contains(name, StringComparer.OrdinalIgnoreCase))));
            Assert(HostPlatform.Environment is WindowsHostEnvironment, "WindowsHostEnvironment module initializer did not register");
            Assert(Catalog.Resources.Count >= 6 && Catalog.EmbeddedText("Configure.ps1").StartsWith("#requires -Version 7.0"),
                "Claudome.Core embedded catalog or guest scripts missing");
        }));
        await Check("gateway-heartbeat-survives-transient-host-load-hiccup-and-fails-closed-on-persistent-tamper", async () => {
            var transientCalls = 0;
            await ExternalGateway.RunResilientHeartbeat(_ => {
                if (++transientCalls < 3) throw new SetupException("transient VBoxSVC COM busy");
                return Task.CompletedTask;
            }, () => true, 5, CancellationToken.None);
            Assert(transientCalls == 3, "transient host jitter caused premature gateway disconnect");

            var persistentCalls = 0;
            var closed = false;
            try {
                await ExternalGateway.RunResilientHeartbeat(_ => {
                    persistentCalls++;
                    throw new SetupException("real boundary tamper");
                }, () => true, 5, CancellationToken.None);
            } catch (SetupException) { closed = true; }
            Assert(closed && persistentCalls == 3, "persistent tamper did not fail closed");
        });
        await Check("network-import-accepts-modern-mihomo-fields-while-still-blocking-plugins-and-host-interface", () => Sync(() => {
            var modern = NetworkImport.Parse("proxies:\n- {name: modern-node, type: vless, server: node.example, port: 443, uuid: 11111111-1111-1111-1111-111111111111, tls: true, udp-over-tcp: true, mptcp: false, benchmark-url: https://cp.cloudflare.com}\n").Nodes.Single();
            Assert(modern.Name == "modern-node" && modern.Json.Contains("\"udp-over-tcp\"") && !modern.Json.Contains("benchmark-url"), "modern Mihomo subscription fields were rejected or metadata leaked");
            Reject(() => NetworkImport.Parse("proxies:\n- {name: escape, type: socks5, server: node.example, port: 1080, interface-name: Ethernet}\n"), "host interface-name bypass was allowed");
        }));
        await Check("vbox-usbtablet-sharing-allows-xhci-for-tablet-while-blocking-usb-filters", async () => {
            VirtualBoxBoundary.CheckSharing(SharingInfo);
            VirtualBoxBoundary.CheckSharing(SharingInfo.Replace("xhci=\"off\"", "xhci=\"on\""));
            Reject(() => VirtualBoxBoundary.CheckSharing(SharingInfo.Replace("xhci=\"off\"", "xhci=\"on\"\nUSBFilterActive1=\"on\"")), "active host USB passthrough filter was accepted");
            var state = OwnedVm("pointer-tablet-upgrade");
            state.Options.AcceptChanges = true;
            var curPointing = "ps2mouse";
            var fake = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] == "modifyvm" && args.Contains("--mouse") && args.Contains("usbtablet")) { curPointing = "usbtablet"; return ""; }
                return VmInfo(state, "poweroff", true) + $"hidpointing=\"{curPointing}\"\n";
            });
            await new VirtualBox(fake, "fixture-vbox").EnsureSharing(state, CancellationToken.None);
            Assert(curPointing == "usbtablet", "powered-off legacy PS/2 mouse VM was not upgraded to absolute usbtablet");
        });
        await Check("vbox-native-clipboard-defaults-on-after-additions-and-respects-task-opt-out", async () => {
            var state = OwnedVm("clipboard-consent");
            Directory.CreateDirectory(state.Options.Root);
            var clipboard = "disabled";
            var additions = 3;
            var fileTransfers = "off";
            var applies = true;
            var fake = new FakeRunner(args =>
            {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                Assert(args[1] == state.VmId, "Clipboard was changed on another VM");
                if (args[0] == "showvminfo")
                    return VmInfo(state, "running", true)
                        .Replace("clipboard=\"disabled\"", $"clipboard=\"{clipboard}\"")
                        .Replace("clipboard_file_transfers=\"off\"", $"clipboard_file_transfers=\"{fileTransfers}\"") +
                        $"GuestAdditionsRunLevel={additions}\n";
                Assert(args is ["controlvm", _, "clipboard", "mode", "disabled" or "bidirectional"], "Unexpected clipboard change");
                if (applies) clipboard = args[4];
                return "";
            });
            await using var box = new VirtualBox(fake, "fixture-vbox");
            Assert(VirtualBoxClipboard.WantsSharedClipboard(state) && !VirtualBoxClipboard.IsAllowed(state), "Configured default enabled the sharing policy before activation.");
            additions = 1;
            Assert(!await VirtualBoxClipboard.RestoreDefault(box, state, CancellationToken.None) && clipboard == "disabled",
                "Clipboard enabled before the guest tools were ready.");
            additions = 3;
            fileTransfers = "on";
            await RejectAsync(() => VirtualBoxClipboard.Change(box, state, true, CancellationToken.None), "File transfers were allowed");
            fileTransfers = "off";
            additions = 1;
            await RejectAsync(() => VirtualBoxClipboard.Change(box, state, true, CancellationToken.None), "Clipboard was enabled before Guest Additions started");
            additions = 3;
            applies = false;
            await RejectAsync(() => VirtualBoxClipboard.RestoreDefault(box, state, CancellationToken.None), "No clipboard readback was accepted");
            Assert(!VirtualBoxClipboard.IsAllowed(state) && VirtualBoxClipboard.WantsSharedClipboard(state), "Failed enable retained permission or did not allow retry.");
            applies = true;
            Assert(await VirtualBoxClipboard.RestoreDefault(box, state, CancellationToken.None), "Shared clipboard did not start automatically.");
            Assert(VirtualBoxClipboard.IsAllowed(state) && clipboard == "bidirectional" && fileTransfers == "off", "Clipboard readback or task approval missing");
            var otherTask = OwnedVm("clipboard-consent");
            Assert(!VirtualBoxClipboard.IsAllowed(otherTask), "Consent crossed task identity");
            clipboard = "disabled";
            await VirtualBoxClipboard.RestoreDefault(box, state, CancellationToken.None);
            Assert(clipboard == "bidirectional", "Previously approved clipboard did not reconnect");
            await VirtualBoxClipboard.Change(box, state, false, CancellationToken.None);
            Assert(!VirtualBoxClipboard.IsAllowed(state) && clipboard == "disabled", "Disabling did not revoke both clipboard and approval");
            Assert(!VirtualBoxClipboard.WantsSharedClipboard(state) &&
                !await VirtualBoxClipboard.RestoreDefault(box, state, CancellationToken.None), "Explicit opt-out re-enabled clipboard.");
            Reject(() => VirtualBoxBoundary.CheckSharing(SharingInfo.Replace("clipboard=\"disabled\"", "clipboard=\"bidirectional\"")),
                "Boundary accepted an unapproved bidirectional clipboard");
        });
        await Check("vbox-fitted-window-centers-the-scaled-guest", () => Sync(() => {
            var fit = VirtualBoxDisplayFit.Calculate(new(1024, 720), new(1024, 768))!.Value;
            var fitted = VirtualBoxDisplayFit.FittedWindowSize(fit);
            Assert(fitted.Width < 1024 && fitted.Height <= 720 && fitted.Height - VirtualBoxDisplayFit.ScaledGuestSize(fit).Height >= 51,
                "Native Qt margins reduced the height available for the full guest frame");
        }));
        await Check("windows-seed-detects-iso-ui-language-and-includes-bypassnro-offline-oobe", () => Sync(() => {
            var fakeIso = Path.Combine(root, "fake-win11-zh.iso");
            File.WriteAllText(fakeIso, "PADDING\r\n[Available UI Languages]\r\nzh-cn = 3\r\n\r\n[Fallback Languages]\r\nzh-cn = en-us\r\n", Encoding.ASCII);
            Assert(WindowsSeed.DetectIsoUiLanguage(fakeIso) == "zh-CN", "failed to detect zh-CN media language from lang.ini block");
            var opts = new SetupOptions { UserName = "ClaudeUser", IsoPath = fakeIso, NetworkSource = "已有订阅链接", TimeZoneId = "Pacific Standard Time" };
            var xml = WindowsSeed.Answer(opts, "ValidPass!12345");
            Assert(xml.Contains("<UILanguage>zh-CN</UILanguage>") && xml.Contains("BypassNRO") && xml.Contains("BypassRAMCheck") && xml.Contains("HideOnlineAccountScreens"), "UEFI unattended XML missed UILanguage or BypassNRO OOBE protections");
            Assert(Catalog.EmbeddedText("VBoxSeedBootstrap.cmd").Contains("VBoxWindowsAdditions.exe"), "embedded VirtualBox Guest Additions seed bootstrap script missing");
        }));
        await Check("vbox-guest-stage-auto-mounts-additions-and-distinguishes-auth-mismatch", async () => {
            var state = OwnedVm("guest-stage-probe");
            var fakeVBoxDir = Path.Combine(root, "fake-vbox-bin");
            Directory.CreateDirectory(fakeVBoxDir);
            var fakeExe = Path.Combine(fakeVBoxDir, "VBoxManage.exe");
            var fakeAdditions = Path.Combine(fakeVBoxDir, "VBoxGuestAdditions.iso");
            File.WriteAllText(fakeExe, "stub");
            File.WriteAllText(fakeAdditions, "iso");
            var runLevel = 0;
            var sata2 = "D:\\\\ClaudeWorkspace\\\\private\\\\unattended\\\\setup-aux-iso.viso";
            var authFails = true;
            var setupResponse = "    SystemSetupInProgress    REG_DWORD    0x0\r\n";
            var fake = new FakeRunner(args => {
                if (args[0] == "showvminfo")
                    return VmInfo(state, "running", true) + $"GuestAdditionsRunLevel={runLevel}\n\"SATA-1-0\"=\"D:\\\\Windows.iso\"\n\"SATA-2-0\"=\"{sata2}\"\n\"SATA-3-0\"=\"none\"\n";
                if (args[0] == "storageattach") {
                    Assert(args.Contains("--port") && args[Array.IndexOf(args, "--port") + 1] == "2" && args.Contains("--forceunmount"), "did not hot-swap existing SATA-2-0 DVD slot");
                    sata2 = fakeAdditions.Replace("\\", "\\\\");
                    return "";
                }
                if (args[0] == "guestcontrol") {
                    Assert(args.Contains("--profile") &&
                        args[Array.IndexOf(args, "--exe") + 1].EndsWith("\\cmd.exe", StringComparison.OrdinalIgnoreCase) &&
                        args.Any(value => value.Contains("SystemSetupInProgress", StringComparison.Ordinal)) &&
                        !args.Any(value => value.Contains("whoami", StringComparison.OrdinalIgnoreCase)),
                        "Readiness used a separate direct executable or skipped loading the verified profile");
                    if (authFails)
                        throw new SetupException(CommandFailure.Describe(fakeExe, args, 1, "VBoxManage.exe: error: The specified user was not able to logon on guest\nVBOX_E_IPRT_ERROR"));
                    return setupResponse;
                }
                return "";
            });
            var vbox = new VirtualBox(fake, fakeExe);
            var loginChecks = 0;
            var stage1 = await vbox.ProbeGuestStage(state, new Secrets { VmPassword = "Password!12345" }, CancellationToken.None, () => loginChecks++);
            Assert(stage1.Stage == VirtualBoxGuestStage.WaitingForAdditions && stage1.AdditionsMounted && sata2.EndsWith("VBoxGuestAdditions.iso"), "did not auto-mount Guest Additions ISO onto running VM");
            Assert(loginChecks == 0, "Account verification was reported before Guest Additions");
            runLevel = 2;
            var stage2 = await vbox.ProbeGuestStage(state, new Secrets { VmPassword = "WrongPassword!123" }, CancellationToken.None, () => loginChecks++);
            Assert(stage2.Stage == VirtualBoxGuestStage.AuthMismatch && loginChecks == 1, "Manual OOBE credential mismatch or verification progress was missed");
            authFails = false;
            var stage3 = await vbox.ProbeGuestStage(state, new Secrets { VmPassword = "SyncedPassword!123" }, CancellationToken.None);
            Assert(stage3.Stage == VirtualBoxGuestStage.Ready, "synced guest credentials did not advance to Ready");
            setupResponse = "    SystemSetupInProgress    REG_DWORD    0x00000001\r\n";
            Assert((await vbox.ProbeGuestStage(state, new Secrets(), CancellationToken.None)).Stage == VirtualBoxGuestStage.NotReadyYet,
                "A nonzero setup flag was misread as complete.");
            setupResponse = "    OtherFlag    REG_DWORD    0x0\r\n";
            Assert((await vbox.ProbeGuestStage(state, new Secrets(), CancellationToken.None)).Stage == VirtualBoxGuestStage.SetupStatusUnreadable,
                "An unrelated registry value was accepted.");
            setupResponse = "";
            Assert((await vbox.ProbeGuestStage(state, new Secrets(), CancellationToken.None)).Stage == VirtualBoxGuestStage.SetupStatusUnreadable,
                "An empty guest response was interpreted as a system still installing.");
        });
        await Check("vbox-account-sync-verifies-login-and-uses-actual-profile-before-saving", async () => {
            var state = OwnedVm("guest-account-sync");
            var result = "LOCALAPPDATA=C:\\Users\\Other Folder\\AppData\\Local\r\n";
            var failLogin = false;
            var ready = true;
            var passwordFile = "";
            const string password = "FictionalPassword!42";
            var fake = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] == "showvminfo") return VmInfo(state, "running", true) + $"GuestAdditionsRunLevel={(ready ? 2 : 0)}\r\n";
                Assert(args[0] == "guestcontrol" && args[1] == state.VmId && args.Contains("--profile") &&
                    args[Array.IndexOf(args, "--username") + 1] == "Example User", "Credential probe did not use the proposed login and original VM");
                passwordFile = args[Array.IndexOf(args, "--passwordfile") + 1];
                Assert(!args.Contains(password) && File.ReadAllText(passwordFile) == password, "Credential passed outside the private password file");
                if (failLogin) throw new SetupException("VERR_LOGON_FAILURE");
                return result;
            });
            var box = new VirtualBox(fake, "fixture-vbox");
            var profile = await box.VerifyGuestLogin(state, "Example User", password, CancellationToken.None);
            Assert(profile == @"C:\Users\Other Folder\AppData\Local" && !File.Exists(passwordFile) &&
                state.Options.UserName == "ClaudeUser" && state.Options.GuestLocalAppData == "", "Login probe changed original state or left the password file");
            state.Options.GuestLocalAppData = profile;
            Assert(state.Options.GuestSetupDirectory == profile + @"\ClaudeEnvironmentSetup", "Verified profile was not used for deployment resources");
            failLogin = true;
            await RejectAsync(() => box.VerifyGuestLogin(state, "Example User", password, CancellationToken.None), "Rejected guest login passed");
            Assert(!File.Exists(passwordFile), "Failed guest login left credential file");
            failLogin = false;
            result = "LOCALAPPDATA=C:\\Windows\\System32\\config\\systemprofile\\AppData\\Local\r\n";
            await RejectAsync(() => box.VerifyGuestLogin(state, "Example User", password, CancellationToken.None), "Unscoped guest profile passed");
            ready = false;
            var probes = fake.Commands.Count(x => x[0] == "guestcontrol");
            await RejectAsync(() => box.VerifyGuestLogin(state, "Example User", password, CancellationToken.None), "Unavailable guest tools passed");
            Assert(fake.Commands.Count(x => x[0] == "guestcontrol") == probes, "Login was attempted without guest tools");
        });
        await Check("windows-sign-in-handoff-retains-only-the-active-vbox-installation-network", () => Sync(() => {
            var state = OwnedVm("retained-signin-network");
            state.Options.NetworkSource = "节点链接 / 本地配置";
            var next = new HandoffException(new("Fixture", [], "guest-auth-sync"));
            Assert(Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, next, false), "Account handoff would cut the installation network");
            Assert(!Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, next, true), "A cancelled installation retained a gateway");
            Assert(!Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, new HandoffException(new("Other", [], "guest-wait")), false), "An unrelated handoff retained a gateway");
            Assert(!Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, new SetupException("network"), false), "A network failure retained a gateway");
            state.Completed.Add("guest-ready");
            Assert(!Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, next, false), "Completed Windows setup retained bootstrap networking");
            state.Completed.Clear();
            state.Options.PlatformId = "hyperv";
            Assert(!Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, next, false), "Non-VirtualBox platform retained bootstrap networking");
            state.Options.PlatformId = "virtualbox";
            state.Options.NetworkSource = "稍后配置";
            Assert(!Deployment.CanHoldInstallationNetworkForWindowsSignIn(state, next, false), "Offline task could acquire a sign-in network");
            Assert(!BoundaryRuntime.TryHoldForWindowsSignIn(state, new VirtualBox(new FakeRunner(_ => ""), "fixture-vbox")), "Missing gateway could be retained");
        }));
        await Check("windows-sign-in-network-deadline-expires-at-the-boundary", () => Sync(() => {
            Assert(!ExternalGateway.WindowsSignInPeriodExpired(0, 60_000), "No pending handoff incorrectly expired");
            Assert(!ExternalGateway.WindowsSignInPeriodExpired(50_000, 49_999), "Active handoff expired before its deadline");
            Assert(ExternalGateway.WindowsSignInPeriodExpired(50_000, 50_000)
                && ExternalGateway.WindowsSignInPeriodExpired(50_000, 50_001), "Expired handoff could renew");
        }));
        await Check("node-exit-probe-respects-retry-after-and-keeps-http-and-transport-separate", async () => {
            var limited = new Uri("https://geo1.example.invalid/check");
            var other = new Uri("https://geo2.example.invalid/check");
            var cooldown = new NodeProbeCooldown();
            var callsToLimited = 0;
            var good = false;
            using var client = new HttpClient(new Handler(request => {
                if (request.RequestUri == limited)
                {
                    callsToLimited++;
                    var blocked = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    blocked.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
                    return blocked;
                }
                if (!good) throw new TaskCanceledException("must not disclose raw endpoint details");
                return Reply(request, Encoding.UTF8.GetBytes("{\"ip\":\"8.8.8.8\",\"country\":\"US\",\"timezone\":\"America/New_York\"}"));
            }));
            try
            {
                await NodeExitProbe.ProbeEndpoints(client, [limited, other], cooldown, CancellationToken.None);
                throw new Exception("Geolocation unexpectedly passed");
            }
            catch (NodeProbeException error)
            {
                Assert(error.Message.Contains("HTTP 429") && error.Message.Contains("请求超时") &&
                    error.Message.Contains("继续原任务") && !error.Message.Contains("must not disclose"), "Mixed probe failures were merged or leaked");
            }
            Assert(cooldown.Remaining(limited, DateTimeOffset.UtcNow) > TimeSpan.FromSeconds(60), "HTTP retry-after ignored");
            good = true;
            var result = await NodeExitProbe.ProbeEndpoints(client, [limited, other], cooldown, CancellationToken.None);
            Assert(callsToLimited == 1 && result.CountryCode == "US", "Retry-after request was sent early or fallback failed");
            var now = DateTimeOffset.UtcNow;
            cooldown.Record(other, null, now);
            Assert(cooldown.Remaining(other, now.AddSeconds(59)) > TimeSpan.Zero &&
                cooldown.Remaining(other, now.AddSeconds(60)) == TimeSpan.Zero, "Rate limits without headers had no finite cooldown");
        });
        await Check("virtualbox-microsoft-guest-auth-passes-the-complete-email-without-a-second-domain", async () => {
            var state = OwnedVm("microsoft-login");
            const string account = "SampleUser";
            const string localPath = @"C:\Users\DifferentProfile\AppData\Local";
            const string email = "sample.user@example.invalid";
            const string password = "Fictional1";
            var returnedAlias = account;
            var paths = new List<string>();
            var fake = new FakeRunner(args => {
                if (args[0] == "list") return $"\"Claude-Workspace\" {{{state.VmId}}}\n";
                if (args[0] == "showvminfo") return VmInfo(state, "running", true) + "GuestAdditionsRunLevel=2\n";
                Assert(args[0] == "guestcontrol" && args[1] == state.VmId, "Wrong VM or operation");
                Assert(!args.Contains("--domain") &&
                    args[Array.IndexOf(args, "--username") + 1] == email, "Microsoft identity omitted or lost");
                var file = args[Array.IndexOf(args, "--passwordfile") + 1];
                paths.Add(file);
                Assert(File.ReadAllText(file) == password && !args.Contains(password), "Credential exposed as a CLI argument");
                return args[2] == "run" ? $"fixture\\{returnedAlias}\nLOCALAPPDATA={localPath}\n" : "";
            });
            var vbox = new VirtualBox(fake, "fixture-vbox");
            var profile = await vbox.VerifyGuestLogin(state, account, password, CancellationToken.None, email);
            Assert(profile == localPath && !state.Options.UsesMicrosoftGuestAccount, "Verification persisted or misread the profile");
            returnedAlias = "Unrelated";
            await RejectAsync(() => vbox.VerifyGuestLogin(state, account, password, CancellationToken.None, email), "Wrong Microsoft-linked Windows account accepted");
            state.Options.UsesMicrosoftGuestAccount = true;
            state.Options.GuestLocalAppData = profile;
            state.Options.UserName = account;
            var secret = new Secrets { VmPassword = password, VmMicrosoftAddress = email };
            var stateDoc = JsonSerializer.Serialize(state, JsonFile.Format);
            Assert(!stateDoc.Contains(email) && !stateDoc.Contains(password), "Account details disclosed in public state");
            await vbox.GuestRun(state, secret, @"C:\Windows\System32\whoami.exe", [], CancellationToken.None);
            await vbox.CopyTo(state, secret, Path.Combine(root, "sample.txt"), profile + @"\sample.txt", CancellationToken.None);
            await vbox.CopyFrom(state, secret, profile + @"\sample.txt", Path.Combine(root, "sample.txt"), CancellationToken.None);
            await RejectAsync(() => vbox.GuestRun(state, new Secrets { VmPassword = password }, "guest.exe", [], CancellationToken.None), "Missing Microsoft address fell back to the local username");
            Assert(paths.Count == 5 && paths.All(path => !File.Exists(path)), "Scoped credential calls left a temporary password file");
            SecretStore.SaveMerged(state.Options.Private, secret, false, true);
            Assert(SecretStore.Load(state.Options.Private)?.VmMicrosoftAddress == email, "Microsoft identity not stored with the encrypted secret");
            SecretStore.SaveMerged(state.Options.Private, new Secrets { VmPassword = "DifferentLogin1" }, true, true);
            Assert(SecretStore.Load(state.Options.Private)?.VmMicrosoftAddress == "", "Switching to a local account retained the prior Microsoft identity");
        });
        await Check("self-updater-loopback-manifest-sha256-anti-downgrade-and-swap-script", async () => {
            var currentExe = Environment.ProcessPath;
            Assert(!string.IsNullOrWhiteSpace(currentExe) && File.Exists(currentExe), "Missing host process path for update fixture");
            var currentVer = SelfUpdater.CurrentVersion();
            var higherVer = new Version(currentVer.Major, currentVer.Minor, currentVer.Build + 1).ToString(3);
            var stageRoot = Path.Combine(root, "updater-fixture");
            var srcDir = Path.Combine(stageRoot, "src", $"Claudome_{higherVer}_win-x64");
            Directory.CreateDirectory(srcDir);
            var fixtureExe = Path.Combine(srcDir, "Claudome.exe");
            File.Copy(currentExe!, fixtureExe, overwrite: true);
            File.WriteAllText(Path.Combine(srcDir, "PROJECT-LICENSE.txt"), "fixture-license");
            File.WriteAllText(Path.Combine(srcDir, "Gateway-THIRD-PARTY-NOTICES.txt"), "fixture-notices");
            File.WriteAllText(Path.Combine(srcDir, "快速开始.txt"), "fixture quickstart");
            var validZip = Path.Combine(stageRoot, $"Claudome_{higherVer}_win-x64.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(Path.GetDirectoryName(srcDir)!, validZip);
            var zipHash = await SelfUpdater.ComputeSha256Async(validZip);
            var exeHash = await SelfUpdater.ComputeSha256Async(fixtureExe);

            var port = 0;
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            using var listener = new HttpListener();
            var baseUrl = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(baseUrl);
            listener.Start();
            var manifestJson = JsonSerializer.Serialize(new
            {
                version = higherVer,
                tag = "v" + higherVer,
                zipName = Path.GetFileName(validZip),
                zipSha256 = zipHash,
                exeSha256 = exeHash,
                notes = "fixture",
                publishedAtUtc = "2026-11-22T08:00:00Z",
                channel = ProductProfile.ChannelId
            });
            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); } catch { break; }
                    var rawUrl = ctx.Request.RawUrl ?? "/";
                    byte[] payload;
                    if (rawUrl.EndsWith("latest.json")) payload = Encoding.UTF8.GetBytes(manifestJson);
                    else if (rawUrl.EndsWith(Path.GetFileName(validZip))) payload = await File.ReadAllBytesAsync(validZip);
                    else { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; }
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = payload.Length;
                    await ctx.Response.OutputStream.WriteAsync(payload);
                    ctx.Response.Close();
                }
            });

            try
            {
                var check = await SelfUpdater.CheckForUpdateAsync(currentVer, baseUrl + "latest.json", baseUrl + "download");
                Assert(check.HasUpdate && check.Manifest?.Version == higherVer, "Expected higher version from loopback manifest");

                var upToDate = await SelfUpdater.CheckForUpdateAsync(new Version(99, 0, 0), baseUrl + "latest.json", baseUrl + "download");
                Assert(!upToDate.HasUpdate, "Same or older version must not advertise update");

                // Same FileVersion on copied currentExe must reject anti-downgrade when checked against currentVer.
                await RejectAsync(() => SelfUpdater.ExtractAndVerifyPackageAsync(
                    validZip, Path.Combine(stageRoot, "extract-downgrade"), currentVer, zipHash, exeHash, allowSameVersion: false, CancellationToken.None),
                    "Same-version package should be blocked unless newer");

                // Allow when checking from an older simulated client version (0.4.0).
                var staged = await SelfUpdater.ExtractAndVerifyPackageAsync(
                    validZip, Path.Combine(stageRoot, "extract-ok"), new Version(0, 4, 0), zipHash, exeHash, allowSameVersion: false, CancellationToken.None);
                Assert(staged.ExeSha256 == exeHash && File.Exists(staged.ExePath), "Valid staged update missing");

                // Tampered SHA-256 must fail closed.
                await RejectAsync(() => SelfUpdater.ExtractAndVerifyPackageAsync(
                    validZip, Path.Combine(stageRoot, "extract-badhash"), new Version(0, 4, 0), new string('0', 64), exeHash, allowSameVersion: false, CancellationToken.None),
                    "Tampered ZIP SHA-256 was accepted");

                // Zip-Slip traversal entry must be rejected.
                var slipZip = Path.Combine(stageRoot, "slip.zip");
                using (var archive = System.IO.Compression.ZipFile.Open(slipZip, System.IO.Compression.ZipArchiveMode.Create))
                {
                    var bad = archive.CreateEntry("..\\escape.txt");
                    using var w = new StreamWriter(bad.Open()); w.Write("bad");
                }
                await RejectAsync(() => SelfUpdater.ExtractAndVerifyPackageAsync(
                    slipZip, Path.Combine(stageRoot, "extract-slip"), new Version(0, 4, 0), null, null, allowSameVersion: true, CancellationToken.None),
                    "Zip-Slip entry escaped staging directory");

                // Blocker 1: ZIP missing any RequiredSideFile must be rejected with missing filename; partial staged payload must abort precheck without touching target files or writing completion receipt.
                foreach (var missingReq in new[] { "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt" })
                {
                    var partialSrc = Path.Combine(stageRoot, $"src-missing-{missingReq}");
                    var innerDir = Path.Combine(partialSrc, $"Claudome_{higherVer}_win-x64");
                    Directory.CreateDirectory(innerDir);
                    File.Copy(currentExe!, Path.Combine(innerDir, "Claudome.exe"), overwrite: true);
                    File.WriteAllText(Path.Combine(innerDir, "快速开始.txt"), "q");
                    foreach (var side in new[] { "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt" })
                    {
                        if (!string.Equals(side, missingReq, StringComparison.OrdinalIgnoreCase))
                            File.WriteAllText(Path.Combine(innerDir, side), "present");
                    }
                    var partialZip = Path.Combine(stageRoot, $"missing-{missingReq}.zip");
                    System.IO.Compression.ZipFile.CreateFromDirectory(partialSrc, partialZip);
                    var thrown = false;
                    try
                    {
                        await SelfUpdater.ExtractAndVerifyPackageAsync(
                            partialZip, Path.Combine(stageRoot, $"extract-missing-{missingReq}"), new Version(0, 4, 0), null, null, allowSameVersion: false, CancellationToken.None);
                    }
                    catch (SetupException ex) when (ex.Message.Contains(missingReq, StringComparison.Ordinal))
                    {
                        thrown = true;
                    }
                    Assert(thrown, $"Package missing {missingReq} was not rejected with missing filename");
                }

                // Swap script + stale cleanup verification.
                var script = SelfUpdater.BuildSwapScript(@"C:\App", staged.PayloadDirectory, staged.StagingDirectory, "Claudome.exe", "Claudome.exe.123.bak", 123, relaunch: true);
                Assert(script.Contains("ROLLBACK") && script.Contains("Claudome.exe.123.bak") && script.Contains("快速开始.txt"), "Swap script missing rollback or sidecar copy");

                var cleanupApp = Path.Combine(stageRoot, "cleanup-app");
                var cleanupOtherApp = Path.Combine(stageRoot, "cleanup-other-app");
                var cleanupTmp = Path.Combine(stageRoot, "cleanup-tmp");
                var cleanupSettings = Path.Combine(stageRoot, "cleanup-settings.json");
                var cleanupReg = Path.Combine(stageRoot, "cleanup-registry.json");
                Directory.CreateDirectory(cleanupApp);
                Directory.CreateDirectory(cleanupOtherApp);
                Directory.CreateDirectory(cleanupTmp);
                new CleanupSettings().Save(cleanupSettings);

                var stage1 = Path.Combine(cleanupTmp, "claudome-stage-abc");
                var script1 = Path.Combine(cleanupTmp, "claudome-update-xyz.cmd");
                var bak1 = Path.Combine(cleanupApp, "Claudome.exe.99.bak");
                var lic1 = Path.Combine(cleanupApp, "PROJECT-LICENSE.txt.99.bak");
                var not1 = Path.Combine(cleanupApp, "Gateway-THIRD-PARTY-NOTICES.txt.99.bak");
                var bak2 = Path.Combine(cleanupApp, "Claudome.exe.200.bak");
                var lic2 = Path.Combine(cleanupApp, "PROJECT-LICENSE.txt.200.bak");
                var not2 = Path.Combine(cleanupApp, "Gateway-THIRD-PARTY-NOTICES.txt.200.bak");
                var unownedBak = Path.Combine(cleanupApp, "Claudome.exe.888.bak");
                var unownedStage = Path.Combine(cleanupTmp, "claudome-stage-unowned");
                var otherStage = Path.Combine(cleanupTmp, "claudome-stage-other");
                Directory.CreateDirectory(stage1);
                Directory.CreateDirectory(unownedStage);
                Directory.CreateDirectory(otherStage);
                File.WriteAllText(script1, "old");
                File.WriteAllText(bak1, "old1");
                File.WriteAllText(lic1, "old-lic1");
                File.WriteAllText(not1, "old-not1");
                File.WriteAllText(bak2, "old2");
                File.WriteAllText(lic2, "old-lic2");
                File.WriteAllText(not2, "old-not2");
                File.WriteAllText(unownedBak, "unowned");

                var t1 = DateTime.UtcNow.AddMinutes(-10);
                var t2 = DateTime.UtcNow.AddMinutes(-2);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = bak1, StageRoot = stage1, TransactionId = "tx1", Role = "backup", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t1 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = lic1, StageRoot = stage1, TransactionId = "tx1", Role = "backup-sidecar", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t1 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = not1, StageRoot = stage1, TransactionId = "tx1", Role = "backup-sidecar", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t1 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = stage1, StageRoot = stage1, TransactionId = "tx1", Role = "staging", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t1 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = script1, StageRoot = stage1, TransactionId = "tx1", Role = "swap-script", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t1 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = bak2, TransactionId = "tx2", Role = "backup", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t2 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = lic2, TransactionId = "tx2", Role = "backup-sidecar", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t2 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupApp), ScopeLabel = "App1", Path = not2, TransactionId = "tx2", Role = "backup-sidecar", OpState = BackupOpState.VerifiedSuccess, CreatedUtc = t2 }, cleanupReg);
                StorageCleanupService.RegisterRecord(new BackupRegistryRecord { Category = BackupCategory.ProgramUpdate, ScopeId = Path.GetFullPath(cleanupOtherApp), ScopeLabel = "App2", Path = otherStage, StageRoot = otherStage, TransactionId = "txother", Role = "staging", OpState = BackupOpState.InProgress, CreatedUtc = t2 }, cleanupReg);

                SelfUpdater.CleanupStaleUpdateFiles(cleanupApp, cleanupTmp, cleanupSettings, cleanupReg);
                Assert(!File.Exists(bak1) && !File.Exists(lic1) && !File.Exists(not1) && !File.Exists(script1) && !Directory.Exists(stage1) &&
                       File.Exists(bak2) && File.Exists(lic2) && File.Exists(not2) && File.Exists(unownedBak) &&
                       Directory.Exists(unownedStage) && Directory.Exists(otherStage),
                    "Startup cleanup failed to rotate registered old update cleanly or touched retained/unowned/other-install items");

                // Real cmd.exe swap execution tests:
                // (1) WX01: Non-ASCII Chinese + space directory works under CP936 cmd.exe via chcp 65001 + UTF-8 without BOM.
                static int RunRealSwapCmd(string appDir, string payloadDir, string stageDir, int fakePid)
                {
                    var cmdPath = Path.Combine(Path.GetDirectoryName(stageDir)!, $"run-{Guid.NewGuid():N}.cmd");
                    var scriptText = SelfUpdater.BuildSwapScript(appDir, payloadDir, stageDir, "Claudome.exe", $"Claudome.exe.{fakePid}.bak", fakePid, relaunch: false);
                    File.WriteAllText(cmdPath, scriptText, new System.Text.UTF8Encoding(false));
                    using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", SelfUpdater.BuildCmdArguments(cmdPath))
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = Path.GetTempPath()
                    })!;
                    Assert(proc.WaitForExit(15000), "Swap cmd script timed out");
                    if (File.Exists(cmdPath)) File.Delete(cmdPath);
                    return proc.ExitCode;
                }

                (string app, string stage, string payload) CreateSwapFixture(string name)
                {
                    var app = Path.Combine(stageRoot, name);
                    var stage = Path.Combine(stageRoot, $"claudome-stage-{Guid.NewGuid():N}");
                    var payload = Path.Combine(stage, "payload");
                    Directory.CreateDirectory(app);
                    Directory.CreateDirectory(payload);
                    File.WriteAllText(Path.Combine(app, "Claudome.exe"), "old-exe");
                    File.WriteAllText(Path.Combine(app, "PROJECT-LICENSE.txt"), "old-lic");
                    File.WriteAllText(Path.Combine(app, "Gateway-THIRD-PARTY-NOTICES.txt"), "old-notices");
                    File.WriteAllText(Path.Combine(app, "快速开始.txt"), "old-quick");
                    File.WriteAllText(Path.Combine(payload, "Claudome.exe"), "new-exe");
                    File.WriteAllText(Path.Combine(payload, "PROJECT-LICENSE.txt"), "new-lic");
                    File.WriteAllText(Path.Combine(payload, "Gateway-THIRD-PARTY-NOTICES.txt"), "new-notices");
                    File.WriteAllText(Path.Combine(payload, "快速开始.txt"), "new-quick");
                    return (app, stage, payload);
                }

                var (cpApp, cpStage, cpPayload) = CreateSwapFixture("验收 目录 (中文)");
                var cpExit = RunRealSwapCmd(cpApp, cpPayload, cpStage, 999997);
                Assert(cpExit == 0 &&
                    File.ReadAllText(Path.Combine(cpApp, "Claudome.exe")) == "new-exe" &&
                    File.ReadAllText(Path.Combine(cpApp, "PROJECT-LICENSE.txt")) == "new-lic" &&
                    File.ReadAllText(Path.Combine(cpApp, "Gateway-THIRD-PARTY-NOTICES.txt")) == "new-notices" &&
                    File.ReadAllText(Path.Combine(cpApp, "快速开始.txt")) == "new-quick" &&
                    !File.Exists(Path.Combine(cpApp, SelfUpdater.UpdateErrorMarkerName)) &&
                    !File.Exists(Path.Combine(cpApp, SelfUpdater.UpdateDeferredManifestName)),
                    $"CP936 Chinese+space cmd swap failed (exit={cpExit})");

                // (2) WX04-a: Locked required sidecar (PROJECT-LICENSE.txt) forces full rollback of EXE + required files, error marker, non-zero exit.
                var (reqApp, reqStage, reqPayload) = CreateSwapFixture("req-lock-中文");
                int reqExit;
                using (var reqLock = new FileStream(Path.Combine(reqApp, "PROJECT-LICENSE.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    reqExit = RunRealSwapCmd(reqApp, reqPayload, reqStage, 999997);
                }
                var reqNotice = SelfUpdater.ReadPendingUpdateNotice(reqApp);
                Assert(reqExit != 0 &&
                    File.ReadAllText(Path.Combine(reqApp, "Claudome.exe")) == "old-exe" &&
                    File.ReadAllText(Path.Combine(reqApp, "PROJECT-LICENSE.txt")) == "old-lic" &&
                    !string.IsNullOrEmpty(reqNotice.ErrorReason) &&
                    reqNotice.ErrorReason.Contains("PROJECT-LICENSE.txt", StringComparison.Ordinal),
                    $"Locked required file did not roll back EXE and record error marker (exit={reqExit})");
                SelfUpdater.ClearUpdateErrorMarker(reqApp);
                Assert(SelfUpdater.ReadPendingUpdateNotice(reqApp).ErrorReason is null, "ClearUpdateErrorMarker did not clear marker");

                // (3) WX04-b & C04: Locked deferrable doc (快速开始.txt) tested for BOTH ZIP root layout (payload==stage) AND nested subfolder layout!
                foreach (var rootLayout in new[] { true, false })
                {
                    var tag = rootLayout ? "root" : "nested";
                    var defApp = Path.Combine(stageRoot, $"def-lock-{tag}-中文");
                    var defStage = Path.Combine(stageRoot, $"claudome-stage-{tag}-{Guid.NewGuid():N}");
                    var defPayload = rootLayout ? defStage : Path.Combine(defStage, "inner", "app");
                    Directory.CreateDirectory(defApp);
                    Directory.CreateDirectory(defPayload);
                    File.WriteAllText(Path.Combine(defApp, "Claudome.exe"), "old-exe");
                    File.WriteAllText(Path.Combine(defApp, "PROJECT-LICENSE.txt"), "old-lic");
                    File.WriteAllText(Path.Combine(defApp, "Gateway-THIRD-PARTY-NOTICES.txt"), "old-notices");
                    File.WriteAllText(Path.Combine(defApp, "快速开始.txt"), "old-quick");
                    File.WriteAllText(Path.Combine(defPayload, "Claudome.exe"), "new-exe");
                    File.WriteAllText(Path.Combine(defPayload, "PROJECT-LICENSE.txt"), "new-lic");
                    File.WriteAllText(Path.Combine(defPayload, "Gateway-THIRD-PARTY-NOTICES.txt"), "new-notices");
                    File.WriteAllText(Path.Combine(defPayload, "快速开始.txt"), $"new-quick-{tag}");

                    int defExit;
                    using (var defLock = new FileStream(Path.Combine(defApp, "快速开始.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        defExit = RunRealSwapCmd(defApp, defPayload, defStage, 999997);
                    }
                    var defNoticeBeforeCleanup = SelfUpdater.ReadPendingUpdateNotice(defApp);
                    SelfUpdater.CleanupStaleUpdateFiles(defApp, stageRoot);
                    Assert(defExit == 0 &&
                        File.ReadAllText(Path.Combine(defApp, "Claudome.exe")) == "new-exe" &&
                        File.ReadAllText(Path.Combine(defApp, "PROJECT-LICENSE.txt")) == "new-lic" &&
                        File.ReadAllText(Path.Combine(defApp, "快速开始.txt")) == "old-quick" &&
                        defNoticeBeforeCleanup.ErrorReason is null &&
                        defNoticeBeforeCleanup.DeferredFile == "快速开始.txt" &&
                        !string.IsNullOrEmpty(defNoticeBeforeCleanup.DeferredStageDir) &&
                        Directory.Exists(defStage),
                        $"Locked deferrable doc ({tag} ZIP layout) lost staging or failed deferred manifest (exit={defExit})");
                    SelfUpdater.RetryDeferredSideFiles(defApp);
                    Assert(File.ReadAllText(Path.Combine(defApp, "快速开始.txt")) == $"new-quick-{tag}" &&
                        !File.Exists(Path.Combine(defApp, SelfUpdater.UpdateDeferredManifestName)) &&
                        !Directory.Exists(defStage),
                        $"RetryDeferredSideFiles ({tag} ZIP layout) did not complete copy and clean staging");
                }

                // (4) Blocker 1: Swap script precheck MUST abort before mutating appDir or writing receipt if staged payload misses any required file.
                foreach (var missingSide in new[] { "PROJECT-LICENSE.txt", "Gateway-THIRD-PARTY-NOTICES.txt" })
                {
                    var missApp = Path.Combine(stageRoot, $"miss-req-{missingSide}");
                    var missStage = Path.Combine(stageRoot, $"claudome-stage-miss-{Guid.NewGuid():N}");
                    var missPayload = Path.Combine(missStage, "payload");
                    Directory.CreateDirectory(missApp);
                    Directory.CreateDirectory(missPayload);
                    File.WriteAllText(Path.Combine(missApp, "Claudome.exe"), "old-exe");
                    File.WriteAllText(Path.Combine(missApp, "PROJECT-LICENSE.txt"), "old-lic");
                    File.WriteAllText(Path.Combine(missApp, "Gateway-THIRD-PARTY-NOTICES.txt"), "old-notices");
                    File.WriteAllText(Path.Combine(missPayload, "Claudome.exe"), "new-exe");
                    File.WriteAllText(Path.Combine(missPayload, "PROJECT-LICENSE.txt"), "new-lic");
                    File.WriteAllText(Path.Combine(missPayload, "Gateway-THIRD-PARTY-NOTICES.txt"), "new-notices");
                    File.Delete(Path.Combine(missPayload, missingSide));

                    var txId = $"tx-miss-{missingSide}";
                    var cmdPath = Path.Combine(stageRoot, $"run-miss-{Guid.NewGuid():N}.cmd");
                    var scriptText = SelfUpdater.BuildSwapScript(missApp, missPayload, missStage, "Claudome.exe", "Claudome.exe.999994.bak", 999994, relaunch: false, transactionId: txId);
                    File.WriteAllText(cmdPath, scriptText, new System.Text.UTF8Encoding(false));
                    using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", SelfUpdater.BuildCmdArguments(cmdPath))
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = Path.GetTempPath()
                    })!;
                    Assert(proc.WaitForExit(15000), "Missing-sidecar swap script timed out");
                    if (File.Exists(cmdPath)) File.Delete(cmdPath);

                    var notice = SelfUpdater.ReadPendingUpdateNotice(missApp);
                    Assert(proc.ExitCode != 0 &&
                        File.ReadAllText(Path.Combine(missApp, "Claudome.exe")) == "old-exe" &&
                        File.ReadAllText(Path.Combine(missApp, "PROJECT-LICENSE.txt")) == "old-lic" &&
                        File.ReadAllText(Path.Combine(missApp, "Gateway-THIRD-PARTY-NOTICES.txt")) == "old-notices" &&
                        !File.Exists(Path.Combine(missApp, SelfUpdater.UpdateCompletedReceiptName)) &&
                        !string.IsNullOrEmpty(notice.ErrorReason) &&
                        notice.ErrorReason.Contains(missingSide, StringComparison.Ordinal),
                        $"Missing required sidecar {missingSide} did not abort swap cleanly");
                }
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { }
            }
        });
        await Check("product-profile-isolates-directories-and-rejects-cross-edition-packages", async () =>
        {
            var expectedFolder = ProductProfile.IsHyperVStandalone ? "ClaudomeHyperVSetup" : "ClaudeEnvironmentSetup";
            var expectedWorkspace = ProductProfile.IsHyperVStandalone ? "Claudome" : "ClaudeWorkspace";
            var expectedProduct = ProductProfile.IsHyperVStandalone ? "Claudome Hyper-V" : "Claudome";
            Assert(ProductProfile.AppDataFolderName == expectedFolder &&
                   ProductProfile.DefaultWorkspaceFolderName == expectedWorkspace &&
                   ProductProfile.ProductName == expectedProduct &&
                   Appearance.DefaultPath.Contains(expectedFolder, StringComparison.OrdinalIgnoreCase) &&
                   CleanupSettings.DefaultPath.Contains(expectedFolder, StringComparison.OrdinalIgnoreCase) &&
                   StorageCleanupContext.DefaultRegistryPath.Contains(expectedFolder, StringComparison.OrdinalIgnoreCase) &&
                   new SetupOptions().Root.EndsWith(expectedWorkspace, StringComparison.OrdinalIgnoreCase),
                "ProductProfile paths did not match active edition");

            var currentExe = Environment.ProcessPath;
            Assert(!string.IsNullOrWhiteSpace(currentExe) && File.Exists(currentExe), "Missing host process path");
            var actualInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(currentExe!);
            Assert(string.Equals(actualInfo.ProductName?.Trim(), ProductProfile.ProductName, StringComparison.Ordinal),
                $"EXE ProductName '{actualInfo.ProductName}' did not match ProductProfile '{ProductProfile.ProductName}'");

            var stageRoot = Path.Combine(root, "cross-edition-fixture");
            var srcDir = Path.Combine(stageRoot, "pkg", $"{ProductProfile.PackagePrefix}_99.0.0_win-x64");
            Directory.CreateDirectory(srcDir);
            File.Copy(currentExe!, Path.Combine(srcDir, "Claudome.exe"), overwrite: true);
            File.WriteAllText(Path.Combine(srcDir, "PROJECT-LICENSE.txt"), "lic");
            File.WriteAllText(Path.Combine(srcDir, "Gateway-THIRD-PARTY-NOTICES.txt"), "not");
            var pkgZip = Path.Combine(stageRoot, $"{ProductProfile.PackagePrefix}_99.0.0_win-x64.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(Path.GetDirectoryName(srcDir)!, pkgZip);

            var oppositeProduct = ProductProfile.IsHyperVStandalone ? "Claudome" : "Claudome Hyper-V";
            var rejectedCross = false;
            try
            {
                await SelfUpdater.ExtractAndVerifyPackageAsync(
                    pkgZip, Path.Combine(stageRoot, "extract-opposite"), new Version(0, 1, 0), null, null,
                    allowSameVersion: false, CancellationToken.None, expectedProductName: oppositeProduct);
            }
            catch (SetupException ex) when (ex.Message.Contains("产品类型不匹配", StringComparison.Ordinal))
            {
                rejectedCross = true;
            }
            Assert(rejectedCross, "Opposite edition verifier accepted cross-edition ZIP");

            var sameAccepted = await SelfUpdater.ExtractAndVerifyPackageAsync(
                pkgZip, Path.Combine(stageRoot, "extract-same"), new Version(0, 1, 0), null, null,
                allowSameVersion: true, CancellationToken.None);
            Assert(File.Exists(sameAccepted.ExePath), "Same edition package failed verification");

            var stdManifest = JsonSerializer.Serialize(new
            {
                version = "9.9.9", tag = "v9.9.9", zipName = "Claudome_9.9.9_win-x64.zip",
                zipSha256 = new string('a', 64), exeSha256 = new string('b', 64), channel = "standard"
            });
            var hvManifest = JsonSerializer.Serialize(new
            {
                version = "9.9.9", tag = "hyperv-preview-9.9.9", zipName = "Claudome-HyperV_9.9.9_win-x64.zip",
                zipSha256 = new string('a', 64), exeSha256 = new string('b', 64), channel = "hyperv"
            });
            Assert(SelfUpdater.ParseAndValidateManifest(stdManifest, "standard").Channel == "standard", "Standard manifest failed");
            Assert(SelfUpdater.ParseAndValidateManifest(hvManifest, "hyperv").Channel == "hyperv", "Hyper-V manifest failed");
            var hvReleaseTagManifest = JsonSerializer.Serialize(new
            {
                version = "0.5.1", tag = "hyperv-v0.5.1", zipName = "Claudome-HyperV_0.5.1_win-x64.zip",
                zipSha256 = new string('c', 64), exeSha256 = new string('d', 64), channel = "hyperv"
            });
            var parsedHvRelease = SelfUpdater.ParseAndValidateManifest(hvReleaseTagManifest, "hyperv");
            Assert(parsedHvRelease.Channel == "hyperv" && parsedHvRelease.Tag == "hyperv-v0.5.1" &&
                   SelfUpdater.BuildDownloadUrl(parsedHvRelease).EndsWith("/hyperv-v0.5.1/Claudome-HyperV_0.5.1_win-x64.zip", StringComparison.Ordinal),
                "Hyper-V dedicated release tag manifest failed");
            await RejectAsync(() => Task.FromResult(SelfUpdater.ParseAndValidateManifest(stdManifest, "hyperv")), "Hyper-V accepted standard manifest");
            await RejectAsync(() => Task.FromResult(SelfUpdater.ParseAndValidateManifest(hvManifest, "standard")), "Standard accepted Hyper-V manifest");

            if (ProductProfile.IsHyperVStandalone)
            {
                Assert(ProductProfile.OnlineUpdatesEnabled &&
                       ProductProfile.DefaultManifestUrl.Equals(SelfUpdater.HyperVDefaultManifestUrl, StringComparison.Ordinal) &&
                       !ProductProfile.DefaultManifestUrl.Contains("/releases/latest/download/latest.json", StringComparison.OrdinalIgnoreCase),
                    "Hyper-V standalone must use its dedicated manifest URL separate from legacy latest.json");
            }
            else
            {
                Assert(ProductProfile.OnlineUpdatesEnabled &&
                       ProductProfile.DefaultManifestUrl.Equals(SelfUpdater.DefaultManifestUrl, StringComparison.Ordinal),
                    "Standard build must keep legacy latest.json manifest URL");
            }
        });
        await Check("legacy-to-hyperv-migration-preflight-backup-continuity-abort-and-rollback", async () =>
        {
            var migRoot = Path.Combine(root, "legacy-migration-suite");
            var legacyAppData = Path.Combine(migRoot, "legacy-appdata");
            var hyperVAppData = Path.Combine(migRoot, "hyperv-appdata");
            Directory.CreateDirectory(legacyAppData);

            // 1. Host eligibility preflight: Pro/Enterprise/Education pass; Home/Win10/NoVirt fail before any disk change.
            var homeCheck = LegacyMigration.EvaluateHostEligibility(true, 26100, "CoreCountrySpecific", "11 家庭中文版", true, true);
            Assert(!homeCheck.IsEligible && (homeCheck.BlockReason?.Contains("家庭中文版") == true), "Home edition must be blocked");
            var win10Check = LegacyMigration.EvaluateHostEligibility(true, 19045, "Professional", "10 专业版", true, true);
            Assert(!win10Check.IsEligible && (win10Check.BlockReason?.Contains("Windows 11") == true), "Win10 must be blocked");
            var noVirtCheck = LegacyMigration.EvaluateHostEligibility(true, 26100, "Professional", "11 专业版", true, false);
            Assert(!noVirtCheck.IsEligible && (noVirtCheck.BlockReason?.Contains("虚拟化") == true), "Disabled virtualization must be blocked");
            var proCheck = LegacyMigration.EvaluateHostEligibility(true, 26100, "Professional", "11 专业版", true, true);
            var eduCheck = LegacyMigration.EvaluateHostEligibility(true, 26100, "Education", "11 教育版", true, true);
            Assert(proCheck.IsEligible && eduCheck.IsEligible, "Win11 Pro and Education with virtualization must be eligible");

            // 2. Prepare realistic legacy install dir (never-run copy), Hyper-V task, VirtualBox task, VMware task, and Hyper-V payload dir.
            string MakeLegacyDir(string name)
            {
                var d = Path.Combine(migRoot, name);
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "Claudome.exe"), "LEGACY-MULTI-ROUTE-0.4.10-BYTES");
                File.WriteAllText(Path.Combine(d, "PROJECT-LICENSE.txt"), "legacy-license");
                File.WriteAllText(Path.Combine(d, "Gateway-THIRD-PARTY-NOTICES.txt"), "legacy-notices");
                File.WriteAllText(Path.Combine(d, "快速开始.txt"), "legacy-quickstart");
                return d;
            }
            var payloadSrcDir = Path.Combine(migRoot, "hyperv-payload");
            Directory.CreateDirectory(payloadSrcDir);
            File.WriteAllText(Path.Combine(payloadSrcDir, "Claudome.exe"), "HYPERV-STANDALONE-0.5.0-BYTES");
            File.WriteAllText(Path.Combine(payloadSrcDir, "PROJECT-LICENSE.txt"), "hyperv-license");
            File.WriteAllText(Path.Combine(payloadSrcDir, "Gateway-THIRD-PARTY-NOTICES.txt"), "hyperv-notices");
            File.WriteAllText(Path.Combine(payloadSrcDir, "快速开始-HyperV.txt"), "hyperv-quickstart");

            (string ProductName, string Version) MockIdentity(string path)
            {
                var txt = File.ReadAllText(path);
                if (txt.Contains("HYPERV-STANDALONE", StringComparison.Ordinal)) return ("Claudome Hyper-V", "0.5.0");
                if (txt.Contains("LEGACY-MULTI-ROUTE", StringComparison.Ordinal)) return ("Claudome", "0.4.10");
                return ("Unknown", "0.0.0");
            }

            var hvTaskDir = Path.Combine(migRoot, "task-hv");
            var vbTaskDir = Path.Combine(migRoot, "task-vbox");
            var vmwTaskDir = Path.Combine(migRoot, "task-vmware");
            foreach (var td in new[] { hvTaskDir, vbTaskDir, vmwTaskDir }) Paths.EnsureWorkspace(td);

            var hvWsId = Guid.NewGuid().ToString("N");
            var hvVmId = Guid.NewGuid().ToString();
            JsonFile.Write(Path.Combine(hvTaskDir, ".claude-setup-workspace.json"), new { WorkspaceId = hvWsId });
            var hvState = new SessionState { VmId = hvVmId, SetupFinished = true, Status = "设置已完成", Options = new() { Root = hvTaskDir, VmName = "Claude-HV", WorkspaceId = hvWsId, PlatformId = "hyperv" } };
            hvState.Save();

            var vbWsId = Guid.NewGuid().ToString("N");
            JsonFile.Write(Path.Combine(vbTaskDir, ".claude-setup-workspace.json"), new { WorkspaceId = vbWsId });
            var vbState = new SessionState { VmId = Guid.NewGuid().ToString(), SetupFinished = true, Status = "设置已完成", Options = new() { Root = vbTaskDir, VmName = "Claude-VBox", WorkspaceId = vbWsId, PlatformId = "virtualbox" } };
            vbState.Save();
            Directory.CreateDirectory(vbState.Options.VmDirectory);
            var vbDiskSentinel = Path.Combine(vbState.Options.VmDirectory, "Windows11.vdi");
            File.WriteAllText(vbDiskSentinel, "VBOX-DISK-UNTOUCHED");

            var vmwWsId = Guid.NewGuid().ToString("N");
            JsonFile.Write(Path.Combine(vmwTaskDir, ".claude-setup-workspace.json"), new { WorkspaceId = vmwWsId });
            var vmwState = new SessionState { VmId = Guid.NewGuid().ToString(), SetupFinished = true, Status = "设置已完成", Options = new() { Root = vmwTaskDir, VmName = "Claude-VMware", WorkspaceId = vmwWsId, PlatformId = "workstation" } };
            vmwState.Save();

            var legacyPrefPath = Path.Combine(legacyAppData, "preferences.json");
            JsonFile.Write(legacyPrefPath, new { StatePath = vbState.Options.StatePath });
            var legacyPrefBefore = File.ReadAllText(legacyPrefPath);

            var discovered = LegacyMigration.DiscoverLegacyTasks(legacyAppData, [hvTaskDir, vbTaskDir, vmwTaskDir]);
            Assert(discovered.Count == 3 &&
                   discovered.Count(t => t.IsHyperV) == 1 &&
                   discovered.Count(t => t.IsLegacyThirdPartyVm) == 2,
                $"Unexpected task discovery result: count={discovered.Count}");

            using var stagedPayload = await LegacyMigration.StageHyperVPayloadFromDirectoryAsync(payloadSrcDir, CancellationToken.None, MockIdentity);

            // 3. Home edition must block with ZERO file replacement or backup creation.
            var homeLegacyDir = MakeLegacyDir("legacy-home");
            var homeLegacyInfo = LegacyMigration.InspectLegacyDirectory(homeLegacyDir, Path.Combine(migRoot, "never-run-appdata"), MockIdentity);
            Assert(!homeLegacyInfo.HasEverRun && homeLegacyInfo.Version == "0.4.10", "Never-run legacy copy should be inspectable");
            var homePlan = LegacyMigration.BuildPlan(homeCheck, homeLegacyInfo, stagedPayload, discovered, Path.Combine(homeLegacyDir, "bak-home"));
            await RejectAsync(() => LegacyMigration.ExecuteMigrationAsync(homePlan, stagedPayload, hyperVAppData, binaryIdentityReader: MockIdentity),
                "Home host must block migration before replacing files");
            Assert(!Directory.Exists(homePlan.BackupDirectory) &&
                   File.ReadAllText(Path.Combine(homeLegacyDir, "Claudome.exe")) == "LEGACY-MULTI-ROUTE-0.4.10-BYTES",
                "Home block mutated target legacy directory");

            // 4. Failure mid-replacement must trigger complete automatic rollback with identical SHA-256.
            var failLegacyDir = MakeLegacyDir("legacy-fail");
            var failLegacyInfo = LegacyMigration.InspectLegacyDirectory(failLegacyDir, legacyAppData, MockIdentity);
            var failPlan = LegacyMigration.BuildPlan(proCheck, failLegacyInfo, stagedPayload, discovered, Path.Combine(failLegacyDir, "bak-fail"));
            await RejectAsync(() => LegacyMigration.ExecuteMigrationAsync(
                failPlan, stagedPayload, hyperVAppData,
                faultInjectionBeforeFileCommit: file => file == "Gateway-THIRD-PARTY-NOTICES.txt"
                    ? throw new IOException("Simulated disk write failure mid-swap")
                    : Task.CompletedTask,
                binaryIdentityReader: MockIdentity),
                "Simulated mid-swap failure should abort and roll back");
            Assert(File.ReadAllText(Path.Combine(failLegacyDir, "Claudome.exe")) == "LEGACY-MULTI-ROUTE-0.4.10-BYTES" &&
                   File.ReadAllText(Path.Combine(failLegacyDir, "PROJECT-LICENSE.txt")) == "legacy-license" &&
                   File.ReadAllText(Path.Combine(failLegacyDir, "快速开始.txt")) == "legacy-quickstart" &&
                   !File.Exists(Path.Combine(failLegacyDir, "快速开始-HyperV.txt")) &&
                   !File.Exists(Path.Combine(failLegacyDir, LegacyMigration.MigrationTransactionFileName)),
                "Rollback did not cleanly restore original legacy files");

            // 5. Eligible host full migration succeeds: legacy backup is runnable, VBox/VMware preserved, Hyper-V task verified & bound.
            var okLegacyDir = MakeLegacyDir("legacy-ok");
            var okLegacyInfo = LegacyMigration.InspectLegacyDirectory(okLegacyDir, legacyAppData, MockIdentity);
            var okPlan = LegacyMigration.BuildPlan(proCheck, okLegacyInfo, stagedPayload, discovered, Path.Combine(okLegacyDir, "bak-ok"));
            Assert(okPlan.FormatSummary().Contains("legacy-ok") && okPlan.FormatSummary().Contains("Claude-VBox") && okPlan.FormatSummary().Contains("Claude-HV"),
                "Pre-migration summary missing key task/backup details");
            var result = await LegacyMigration.ExecuteMigrationAsync(
                okPlan, stagedPayload, hyperVAppData,
                liveVmVerifier: t => (t.VmId == hvVmId, "模拟宿主机 VM UUID 与绑定核对通过"),
                binaryIdentityReader: MockIdentity);
            Assert(result.Succeeded && !result.RolledBack &&
                   File.ReadAllText(Path.Combine(okLegacyDir, "Claudome.exe")) == "HYPERV-STANDALONE-0.5.0-BYTES" &&
                   File.Exists(Path.Combine(okLegacyDir, "快速开始-HyperV.txt")) &&
                   !File.Exists(Path.Combine(okLegacyDir, "快速开始.txt")) &&
                   File.ReadAllText(result.LegacyLauncherExePath) == "LEGACY-MULTI-ROUTE-0.4.10-BYTES" &&
                   File.Exists(result.LegacyLauncherCmdPath) &&
                   File.ReadAllText(vbDiskSentinel) == "VBOX-DISK-UNTOUCHED" &&
                   File.ReadAllText(legacyPrefPath) == legacyPrefBefore &&
                   result.VerifiedHyperVTasks.Count == 1 && result.VerifiedHyperVTasks[0].Passed &&
                   result.PreservedLegacyVmTasks.Count == 2 &&
                   File.Exists(Path.Combine(hyperVAppData, "preferences.json")) &&
                   File.ReadAllText(Path.Combine(hyperVAppData, "preferences.json")).Contains("task-hv", StringComparison.OrdinalIgnoreCase),
                "Eligible legacy-to-Hyper-V migration failed one or more post-upgrade invariants");
        });
        await StorageCleanupTests.Run(Check, output);
        await Check("overview-host-view-aligns-home-pending-reboot-missing-feature-and-ready", () => Sync(() =>
        {
            var homeHost = new HostInfo("CoreCountrySpecific", 16L << 30, 8L << 30, 16, true, 26100, null);
            var homeFacts = new PlatformFacts("Windows", "x64", "CoreCountrySpecific", true, true, 16, false, false, Build: 26100);
            var homePreflight = new Machine.HyperVHostPreflight(false, "系统受限", true, "硬件虚拟化：已就绪", "missing", "Hyper-V 功能：尚未启用", false, false, false, "");
            var homeReason = ProductProfile.IsHyperVStandalone
                ? Machine.HyperVStandaloneIneligibilityReason(homeHost, homeFacts)
                : $"当前电脑系统为 Windows {homeHost.EditionName}，不符合 Hyper-V 独立版支持范围，请升级至 Win11 专业版。";
            var homeView = SetupWindow.BuildOverviewHostView(homeHost, homePreflight, homeReason, hasVm: false, setupFinished: false, stageText: "", isHyperVStandalone: true);
            Assert(homeView.PillText == "受限" && homeView.VirtualizationValue.Contains("不支持") && homeView.TrackStatusText.Contains("专业版") && !homeView.TrackStatusText.Contains("本机条件已核对"),
                "Home edition overview stayed falsely ready");

            var proHost = new HostInfo("Professional", 16L << 30, 8L << 30, 16, true, 26100, null);
            var rebootPreflight = new Machine.HyperVHostPreflight(true, "系统符合", true, "硬件虚拟化：已就绪", "stopped", "Hyper-V 等待重启生效", RebootPending: true, AllReady: false, CanOfferEnableHyperV: false, "");
            var rebootView = SetupWindow.BuildOverviewHostView(proHost, rebootPreflight, null, false, false, "", true);
            Assert(rebootView.PillText == "待重启" && rebootView.TrackStatusText.Contains("重启"), "Pending reboot state mismatch");

            var missingPreflight = new Machine.HyperVHostPreflight(true, "系统符合", true, "硬件虚拟化：已就绪", "missing", "Hyper-V 功能：尚未启用", false, false, true, "");
            var missingView = SetupWindow.BuildOverviewHostView(proHost, missingPreflight, null, false, false, "", true);
            Assert(missingView.PillText == "待启用" && missingView.VirtualizationValue.Contains("尚未启用") && missingView.TrackStatusText.Contains("电脑检查"), "Unenabled Hyper-V state mismatch");

            var readyPreflight = new Machine.HyperVHostPreflight(true, "系统符合", true, "硬件虚拟化：已就绪", "running", "Hyper-V vmms 服务：运行中", false, true, false, "");
            var readyView = SetupWindow.BuildOverviewHostView(proHost, readyPreflight, null, false, false, "", true);
            Assert(readyView.PillText == "已就绪" && readyView.VirtualizationValue.Contains("已就绪") && readyView.TrackStatusText.Contains("开启构建") &&
                !readyView.OpenHostCheck && missingView.OpenHostCheck, "Ready and missing Hyper-V states must route to different actions");
            var existingVm = SetupWindow.BuildOverviewHostView(proHost, missingPreflight, null, true, true, "旧任务", true);
            Assert(existingVm.OpenHostCheck && existingVm.PrimaryActionText.Contains("开启 Hyper-V"),
                "An old task bypassed the missing Hyper-V preflight action");
        }));
        await Check("hyperv-clipboard-readback-requires-host-hvsocket-and-guest-ready", () => Sync(() =>
        {
            var fullOk = HyperV.ParseClipboardHostStatus("""{"hostEnhanced":true,"hvSocket":true}""");
            var hostOnly = HyperV.ParseClipboardHostStatus("""{"hostEnhanced":true,"hvSocket":false}""");
            var malformed = HyperV.ParseClipboardHostStatus("enabled");
            var disabled = HyperV.ParseClipboardHostStatus("""{"hostEnhanced":false,"hvSocket":true}""");
            var missingKey = HyperV.ParseClipboardHostStatus("""{"hvSocket":true}""");
            Assert(fullOk.Valid && fullOk.HostEnhanced && fullOk.HvSocket && hostOnly.Valid && hostOnly.HostEnhanced &&
                !hostOnly.HvSocket && disabled.Valid && !disabled.HostEnhanced && !malformed.Valid && !missingKey.Valid &&
                !HyperV.ParseClipboardHostStatus("[]").Valid, "Hyper-V clipboard host JSON parser failed");
            Assert(SetupWindow.AreHyperVClipboardSettingsVerified(true, fullOk.HostEnhanced, fullOk.HvSocket, true),
                "Verified Hyper-V clipboard configuration unexpectedly rejected");
            Assert(!SetupWindow.AreHyperVClipboardSettingsVerified(false, fullOk.HostEnhanced, fullOk.HvSocket, true) &&
                   !SetupWindow.AreHyperVClipboardSettingsVerified(true, hostOnly.HostEnhanced, hostOnly.HvSocket, true) &&
                   !SetupWindow.AreHyperVClipboardSettingsVerified(true, fullOk.HostEnhanced, fullOk.HvSocket, false),
                "Unverified Hyper-V clipboard configuration falsely reported verified");
        }));
        await Check("hyperv-windows-install-stage-guards-empty-running-and-recovery-tasks", async () =>
        {
            var ws = Path.Combine(root, "hv-install-guards");
            Paths.EnsureWorkspace(ws);
            var fakeIso = Path.Combine(ws, "fake-win11.iso");
            await File.WriteAllBytesAsync(fakeIso, new byte[4096]);
            SetupOptions ValidGateOpts() => new()
            {
                Root = ws,
                PlatformId = "hyperv",
                IsoPath = fakeIso,
                IsoSha256 = new string('a', 64),
                WindowsImageIndex = 4,
                AcceptChanges = true,
                AcceptWindowsLicense = true
            };

            var st1 = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = ValidGateOpts() };
            var installed = 0; var opened = 0; var gateChecks = 0;
            await Deployment.ExecuteHyperVWindowsStageAsync(st1,
                () => Task.FromResult(HyperVWindowsInstallState.Empty),
                () => Task.FromResult(false),
                () => { installed++; return Task.CompletedTask; },
                () => { opened++; return Task.CompletedTask; },
                () => { gateChecks++; return Task.CompletedTask; },
                installGateVerifiedUpFront: false);
            Assert(installed == 1 && opened == 0 && gateChecks == 1 && st1.Completed.Contains("windows-started"),
                "Empty off VM must pass gate, install, and record windows-started");

            var st2 = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = ValidGateOpts() };
            var uefiBlocked = false;
            try
            {
                await Deployment.ExecuteHyperVWindowsStageAsync(st2,
                    () => Task.FromResult(HyperVWindowsInstallState.Empty),
                    () => Task.FromResult(true),
                    () => { installed++; return Task.CompletedTask; },
                    () => { opened++; return Task.CompletedTask; },
                    () => { gateChecks++; return Task.CompletedTask; });
            }
            catch (HandoffException hex) { uefiBlocked = hex.Action.Id == "vm-stop-before-install"; }
            Assert(uefiBlocked && installed == 1 && !st2.Completed.Contains("windows-started"),
                "Running empty UEFI VM must stop before install without recording windows-started");

            // Ready system disk reuses existing disk even without running ISO/license gate
            var st3 = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = new() { Root = ws, PlatformId = "hyperv", AcceptChanges = true, AcceptWindowsLicense = false } };
            var readyGateCalls = 0;
            await Deployment.ExecuteHyperVWindowsStageAsync(st3,
                () => Task.FromResult(HyperVWindowsInstallState.Ready),
                () => Task.FromResult(false),
                () => throw new Exception("Must not re-apply image when Ready checkpoint exists"),
                () => { opened++; return Task.CompletedTask; },
                () => { readyGateCalls++; return Task.CompletedTask; });
            Assert(opened == 1 && readyGateCalls == 0 && st3.Completed.Contains("windows-started"),
                "Ready checkpoint must reuse VM without re-applying or gating ISO");

            // Case 1: False windows-started + Empty VM + unconfirmed license -> gate rejects with 0 disk writes
            var noLicenseOpts = ValidGateOpts();
            noLicenseOpts.AcceptWindowsLicense = false;
            var stNoLicense = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Completed = ["windows-started"], Options = noLicenseOpts };
            var writesOnBadLicense = 0; var rejectedNoLicense = false;
            try
            {
                await Deployment.ExecuteHyperVWindowsStageAsync(stNoLicense,
                    () => Task.FromResult(HyperVWindowsInstallState.Empty),
                    () => Task.FromResult(false),
                    () => { writesOnBadLicense++; return Task.CompletedTask; },
                    () => Task.CompletedTask,
                    () => Deployment.EnsureWindowsInstallGateAsync(stNoLicense, CancellationToken.None,
                        (_, _) => Task.FromResult(new string('a', 64)),
                        (_, _) => { },
                        _ => { },
                        opts => opts.Validate(false)));
            }
            catch (SetupException ex) { rejectedNoLicense = ex.Message.Contains("许可与授权"); }
            Assert(rejectedNoLicense && writesOnBadLicense == 0 && !stNoLicense.Completed.Contains("windows-started"),
                "Misrecorded windows-started with unconfirmed license must block write and clear stale checkpoint");

            // Case 2: False windows-started + Empty VM + ISO hash mismatch -> gate rejects with 0 disk writes
            var mismatchOpts = ValidGateOpts();
            var stBadHash = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Completed = ["windows-started"], Options = mismatchOpts };
            var writesOnBadHash = 0; var rejectedBadHash = false;
            try
            {
                await Deployment.ExecuteHyperVWindowsStageAsync(stBadHash,
                    () => Task.FromResult(HyperVWindowsInstallState.Empty),
                    () => Task.FromResult(false),
                    () => { writesOnBadHash++; return Task.CompletedTask; },
                    () => Task.CompletedTask,
                    () => Deployment.EnsureWindowsInstallGateAsync(stBadHash, CancellationToken.None,
                        (_, _) => Task.FromResult(new string('b', 64)),
                        (_, _) => { },
                        _ => { },
                        opts => opts.Validate(false)));
            }
            catch (SetupException ex) { rejectedBadHash = ex.Message.Contains("校验不匹配"); }
            Assert(rejectedBadHash && writesOnBadHash == 0 && !stBadHash.Completed.Contains("windows-started"),
                "Misrecorded windows-started with mismatched ISO hash must block write and clear stale checkpoint");

            // Case 3: After fixing license & ISO hash, resumed task installs cleanly
            var st4 = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Completed = ["windows-started"], Options = ValidGateOpts() };
            await Deployment.ExecuteHyperVWindowsStageAsync(st4,
                () => Task.FromResult(HyperVWindowsInstallState.Empty),
                () => Task.FromResult(false),
                () => { installed++; return Task.CompletedTask; },
                () => Task.CompletedTask,
                () => Deployment.EnsureWindowsInstallGateAsync(st4, CancellationToken.None,
                    (_, _) => Task.FromResult(new string('a', 64)),
                    (_, _) => { },
                    _ => { },
                    opts => opts.Validate(false)));
            Assert(installed == 2 && st4.Completed.Contains("windows-started"),
                "Legitimate resumed task must pass gate, install, and record windows-started");

            // Desktop entry guard: misrecorded windows-started without guest-ready checks probe and clears empty marker
            var legacyEmpty = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Completed = ["windows-started"], Options = new() { Root = ws, PlatformId = "hyperv" } };
            Assert(!await Deployment.VerifyHyperVDiskBeforeDesktopEntryAsync(legacyEmpty, () => Task.FromResult(HyperVWindowsInstallState.Empty)) &&
                   !legacyEmpty.Completed.Contains("windows-started"),
                "Desktop entry must redirect legacy empty VM and clear false windows-started");
            var legacyRecovery = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Completed = ["windows-started"], Options = new() { Root = ws, PlatformId = "hyperv" } };
            Assert(!await Deployment.VerifyHyperVDiskBeforeDesktopEntryAsync(legacyRecovery, () => Task.FromResult(HyperVWindowsInstallState.NeedsRecovery)),
                "Desktop entry must redirect unverified recovery disk to install recovery");
            var legacyReady = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Completed = ["windows-started"], Options = new() { Root = ws, PlatformId = "hyperv" } };
            Assert(await Deployment.VerifyHyperVDiskBeforeDesktopEntryAsync(legacyReady, () => Task.FromResult(HyperVWindowsInstallState.Ready)),
                "Desktop entry should allow confirmed ready system disk");
        });
        await Check("hyperv-diagnostics-context-aware-and-handoff-includes-steps", () => Sync(() =>
        {
            using var doc = JsonDocument.Parse("""{"errorSubstage":"enable-feature","errorCategory":"InvalidOperation","errorHResult":-2146498548}""");
            var diag = HyperV.FormatSafeHyperVDiagnostic(doc.RootElement);
            Assert(diag.Contains("启用 Hyper-V 可选功能") && diag.Contains("InvalidOperation") && diag.Contains("0x800F080C"),
                "Hyper-V diagnostic formatter missing substage/HRESULT");
            var prepareFallback = CommandFailure.HyperV("prepare", "HYPERV_STEP_FAILED", HyperV.FallbackOperationDetail("prepare") + diag);
            Assert(!prepareFallback.Contains("虚拟机中的许可") && prepareFallback.Contains("宿主机") && prepareFallback.Contains("0x800F080C"),
                "Prepare fallback must not show misleading guest license message");
            var hex = new HandoffException(new("请保存工作", ["步骤甲", "步骤乙"], "test-handoff"));
            Assert(hex.Message.Contains("1. 步骤甲") && hex.Message.Contains("2. 步骤乙") && !hex.Message.Contains("右侧"),
                "HandoffException must show full action steps without directional wording");
        }));
        await Check("media-resolve-preferred-image-picks-professional-first-and-preserves-explicit", () => Sync(() =>
        {
            var media = new WindowsMediaIdentity(@"D:\Claudome\downloads\win11.iso", new string('a', 64), 5_000_000_000L, [
                new(1, "Windows 11 家庭版", "x64", "10.0.26300.9457", "Client", "Core"),
                new(2, "Windows 11 家庭中文版", "x64", "10.0.26300.9457", "Client", "CoreCountrySpecific"),
                new(4, "Windows 11 专业版", "x64", "10.0.26300.9457", "Client", "Professional")
            ]);
            Assert(SetupWindow.ResolvePreferredImageIndex(media, 1, preserveExplicitSelection: false) == 4,
                "First read of multi-edition ISO should select Professional by Edition");
            Assert(SetupWindow.ResolvePreferredImageIndex(media, 1, preserveExplicitSelection: true) == 1,
                "Re-reading same ISO or saved task should preserve valid explicit Core index");
            Assert(SetupWindow.ResolvePreferredImageIndex(media, 2, preserveExplicitSelection: true) == (ProductProfile.IsHyperVStandalone ? 4 : 2),
                "CoreCountrySpecific preservation should follow edition IsHomeChinaBlocked rule");
        }));
        await Check("hyperv-pipe-no-reply-late-reply-and-concurrent-dispose", async () =>
        {
            var ws = Path.Combine(root, "hv-pipe-fixtures");
            Paths.EnsureWorkspace(ws);
            var opts = new SetupOptions { Root = ws, PlatformId = "hyperv", VmName = "PipeFixtureVm" };
            var st = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = opts };

            // Fixture 1: Caller pause interrupts hung read immediately, poisons pipe, and ignores late reply on pipe 1
            var serverCount = 0;
            var op1Received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateWriteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstServerHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverTasks = new List<Task>();
            await using var hv1 = new HyperV(async (_, ct) =>
            {
                var idx = ++serverCount;
                var pipeName = "ClaudePipeTest-" + Guid.NewGuid().ToString("N");
                var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                    System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                var task = Task.Run(async () =>
                {
                    using (server)
                    {
                        await server.WaitForConnectionAsync(CancellationToken.None);
                        using var r = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                        var w = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                        try
                        {
                            var initLine = await r.ReadLineAsync();
                            if (initLine is not null) await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                            var opLine = await r.ReadLineAsync();
                            if (idx == 1)
                            {
                                if (opLine is not null) op1Received.TrySetResult();
                                // Wait until client cancels, then try emitting a late response onto dead pipe 1
                                await firstServerHold.Task;
                                try { await w.WriteLineAsync("{\"ok\":true,\"value\":\"False\",\"code\":\"OK\"}"); } catch { }
                                lateWriteObserved.TrySetResult();
                            }
                            else
                            {
                                await w.WriteLineAsync("{\"ok\":true,\"value\":\"True\",\"code\":\"OK\"}");
                                try { await r.ReadLineAsync(); } catch { }
                            }
                        }
                        finally
                        {
                            try { w.Dispose(); } catch { }
                        }
                    }
                });
                serverTasks.Add(task);
                var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                    System.IO.Pipes.PipeOptions.Asynchronous);
                await client.ConnectAsync(5000, ct);
                return client;
            });

            using var pauseCts = new CancellationTokenSource();
            var pauseCancelledFast = false;
            var swPause = System.Diagnostics.Stopwatch.StartNew();
            var call1 = hv1.IsRunning(st, pauseCts.Token);
            await op1Received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            swPause.Restart();
            pauseCts.Cancel();
            try { await call1; }
            catch (OperationCanceledException) { pauseCancelledFast = swPause.ElapsedMilliseconds < 2500; }
            firstServerHold.TrySetResult();
            await lateWriteObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // Next call must connect on fresh pipe 2 and get "True" (never reading pipe 1's late "False")
            var secondResult = await hv1.IsRunning(st, CancellationToken.None);
            Assert(pauseCancelledFast && hv1.ConnectionSequence == 2 && secondResult,
                "Cancelled pipe read must abort fast, discard pipe 1 late reply, and use fresh pipe 2");
            await hv1.DisposeAsync();
            await Task.WhenAll(serverTasks).WaitAsync(TimeSpan.FromSeconds(3));

            // Fixture 2: Concurrent DisposeAsync while a Call is blocked in ReadLineAsync must complete promptly (< 1s) without deadlocking
            var readyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var server2Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? server2Task = null;
            var hv2 = new HyperV(async (_, ct) =>
            {
                var pipeName = "ClaudePipeDispose-" + Guid.NewGuid().ToString("N");
                var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                    System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                server2Task = Task.Run(async () =>
                {
                    using (server)
                    {
                        await server.WaitForConnectionAsync(CancellationToken.None);
                        using var r = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                        var w = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                        try
                        {
                            if (await r.ReadLineAsync() is not null) await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                            if (await r.ReadLineAsync() is not null) readyEntered.TrySetResult();
                            await server2Hold.Task;
                        }
                        finally
                        {
                            try { w.Dispose(); } catch { }
                        }
                    }
                });
                var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                    System.IO.Pipes.PipeOptions.Asynchronous);
                await client.ConnectAsync(5000, ct);
                return client;
            });
            var pendingRead = hv2.ProbeWindowsInstallState(st, CancellationToken.None);
            await readyEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var disposeSw = System.Diagnostics.Stopwatch.StartNew();
            await hv2.DisposeAsync();
            disposeSw.Stop();
            var pendingReadAborted = false;
            try { await pendingRead.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { pendingReadAborted = true; }
            catch (SetupException) { pendingReadAborted = true; }
            server2Hold.TrySetResult();
            if (server2Task is not null) await server2Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(disposeSw.ElapsedMilliseconds < 1500 && pendingReadAborted && hv2.DisposeTrace.Count > 0,
                "Concurrent DisposeAsync must abort pipe cleanly without waiting on serial or stream lock");

            // Fixture 3: Checkpoint-chain diagnosis triggers clear HandoffException without calling install, and Ready enforces checkpoint policy
            var cpSt = new SessionState { VmId = "11111111-1111-1111-1111-111111111111", Options = opts };
            var cpInstallCalls = 0; var cpHandoffMatched = false;
            try
            {
                await Deployment.ExecuteHyperVWindowsStageAsync(cpSt,
                    () => Task.FromResult(HyperVWindowsInstallState.NeedsRecovery),
                    () => Task.FromResult(false),
                    () => { cpInstallCalls++; return Task.CompletedTask; },
                    () => Task.CompletedTask,
                    diagnoseInstallStateAsync: () => Task.FromResult(new HyperVWindowsInstallDiagnosis(
                        HyperVWindowsInstallState.NeedsRecovery, "checkpoint-chain-matched", 1, true, @"D:\VMs\Windows11.vhdx")));
            }
            catch (HandoffException hex) { cpHandoffMatched = hex.Action.Id == "hyperv-disk-recovery" && hex.Message.Contains(".avhdx"); }
            Assert(cpHandoffMatched && cpInstallCalls == 0,
                "Active .avhdx checkpoint chain must pause safely with recovery guidance and zero installs");

            var readyCpPolicies = 0;
            await Deployment.ExecuteHyperVWindowsStageAsync(cpSt,
                () => Task.FromResult(HyperVWindowsInstallState.Ready),
                () => Task.FromResult(false),
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                ensureCheckpointPolicyAsync: () => { readyCpPolicies++; return Task.CompletedTask; });
            Assert(readyCpPolicies == 1, "Resumed Ready disk must invoke EnsureCheckpointPolicy before start");
        });
        await Check("hyperv-zoom-stepdown-and-segmented-node-probe-diagnostics", () => Sync(() => {
            Assert(HyperVConsoleZoom.StepDownZoomLevels(6).SequenceEqual([6, 3, 4, 5]) &&
                   HyperVConsoleZoom.StepDownZoomLevels(3).SequenceEqual([3, 4, 5]) &&
                   HyperVConsoleZoom.StepDownZoomLevels(4).SequenceEqual([4, 5]) &&
                   HyperVConsoleZoom.MatchesMenu("100%", 6) &&
                   HyperVConsoleZoom.MatchesMenu("25%", 5) &&
                   HyperVConsoleZoom.ZoomLevelForScale(1.0) == 6 &&
                   HyperVConsoleZoom.ZoomLevelForScale(0.75) == 3,
                "Zoom levels must include 100% and descend to 25% without implicit Auto fallback");
            var viewport = new ConsolePixelSize(1000, 500);
            var partialRight = NativeConsoleHost.EvaluateEdgeToEdgeFill(new System.Windows.Rect(0, 0, 900, 500), viewport);
            var partialChrome = NativeConsoleHost.EvaluateEdgeToEdgeFill(new System.Windows.Rect(0, 48, 1000, 428), viewport);
            var clippedSurface = NativeConsoleHost.EvaluateEdgeToEdgeFill(new System.Windows.Rect(-20, 0, 1020, 500), viewport);
            var unverified = NativeConsoleHost.EvaluateEdgeToEdgeFill(null, viewport);
            var exactFull = NativeConsoleHost.EvaluateEdgeToEdgeFill(new System.Windows.Rect(0, 0, 1000, 500), viewport);
            var roundedFull = NativeConsoleHost.EvaluateEdgeToEdgeFill(new System.Windows.Rect(2, 2, 996, 496), viewport);
            Assert(partialRight.State == NativeConsoleHost.DisplayFillState.MarginsRemaining &&
                   partialRight.Detail.Contains("右100") &&
                   partialChrome.State == NativeConsoleHost.DisplayFillState.MarginsRemaining &&
                   clippedSurface.State == NativeConsoleHost.DisplayFillState.MarginsRemaining &&
                   unverified.State == NativeConsoleHost.DisplayFillState.Unverified &&
                   exactFull.State == NativeConsoleHost.DisplayFillState.FullFill &&
                   roundedFull.State == NativeConsoleHost.DisplayFillState.FullFill,
                "Edge-to-edge fill check must reject 100px margin, reject clipping, report Unverified when surface is absent, and pass only within pixel tolerance on all 4 edges");
            var sample = new NodeProbeResult("1.1.1.1", "KR", "Asia/Seoul", "Korea Standard Time", 120, true,
                "物理网卡 WLAN", "采用 宿主机系统 DNS（1 个公网 IPv4）", "物理网卡 WLAN · TCP 25 ms", "api.ip.sb · 120 ms", "未检测到宿主 TUN");
            Assert(sample.ResolutionSummary.Contains("宿主机系统 DNS") && sample.HandshakeSummary.Contains("TCP 25 ms") &&
                   sample.TargetSummary.Contains("api.ip.sb") && sample.HostNetworkSummary.Contains("TUN"),
                "NodeProbeResult segmented diagnostics fields missing");
        }));
        await Check("hyperv-display-sync-timeout-and-pause-isolate-main-management-pipe", async () => {
            var opts = new SetupOptions { PlatformId = "hyperv", VmName = "DisplayIsoVm", Root = Path.Combine(root, "hv-display-iso") };
            var st = new SessionState { VmId = "22222222-2222-2222-2222-222222222222", Options = opts };
            var sec = new Secrets { VmPassword = "Password!234" };
            var mainServerHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var displaySyncEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var displayServerHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var displayInitSawDisplayOnly = false;
            var displayInitSawVerificationOnly = true;
            var mainRunningReplies = 0;
            Task? mainServerTask = null;
            Task? displayServerTask = null;

            await using var hv = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeMainPipe-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    mainServerTask = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\"")) await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"running\""))
                                    {
                                        Interlocked.Increment(ref mainRunningReplies);
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"True\",\"code\":\"OK\"}");
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } mainServerHold.TrySetResult(); }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeDisplayPipe-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    displayServerTask = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                var initLine = await r.ReadLineAsync();
                                if (initLine is not null)
                                {
                                    displayInitSawDisplayOnly = initLine.Contains("\"displayOnly\":true");
                                    displayInitSawVerificationOnly = initLine.Contains("\"verificationOnly\":true");
                                    await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                }
                                var syncLine = await r.ReadLineAsync();
                                if (syncLine is not null && syncLine.Contains("\"sync-display\""))
                                    displaySyncEntered.TrySetResult();
                                await displayServerHold.Task; // Simulate hung guest display sync
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });

            Assert(await hv.IsRunning(st, CancellationToken.None) && hv.HasManagementConnection && hv.ConnectionSequence == 1,
                "Main Hyper-V management pipe failed initial connect");

            using var displayCts = new CancellationTokenSource();
            var syncTask = hv.SyncGuestDisplayMode(st, sec, 1280, 720, displayCts.Token);
            await displaySyncEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // While isolated sync-display is hung, main management pipe must remain responsive and unbroken.
            var concurrentRunning = await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert(concurrentRunning && hv.HasManagementConnection && hv.ConnectionSequence == 1,
                "Hung display sync blocked or disrupted the main management pipe");

            var cancelSw = System.Diagnostics.Stopwatch.StartNew();
            displayCts.Cancel();
            var syncCancelled = false;
            try { await syncTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { syncCancelled = true; }
            catch (SetupException) { syncCancelled = true; }
            cancelSw.Stop();
            displayServerHold.TrySetResult();
            if (displayServerTask is not null) await displayServerTask.WaitAsync(TimeSpan.FromSeconds(3));

            var postCancelRunning = await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert(syncCancelled && cancelSw.ElapsedMilliseconds < 1500 &&
                   displayInitSawDisplayOnly && !displayInitSawVerificationOnly &&
                   hv.HasManagementConnection && hv.ConnectionSequence == 1 &&
                   postCancelRunning && mainRunningReplies == 3,
                "Display sync timeout/cancel must leave main management connection untouched on sequence 1");
            await hv.DisposeAsync();
            if (mainServerTask is not null) await mainServerTask.WaitAsync(TimeSpan.FromSeconds(3));
        });
        await Check("hyperv-display-fit-cancel-clears-busy-and-preserves-generation-isolation", () => Task.Run(() => {
            var tracker = new HyperVDisplayFitTracker();
            var vp1 = new ConsolePixelSize(1280, 720);
            var vp2 = new ConsolePixelSize(1440, 900);
            var vp3 = new ConsolePixelSize(1600, 900);

            // 1. Start fit G1 -> busy
            Assert(tracker.TryBegin(vp1, CancellationToken.None, TimeSpan.FromSeconds(20), out var g1) &&
                   tracker.IsBusy && tracker.IsCurrent(g1.Generation),
                "Initial display fit did not become busy");

            // 2. Pause while G1 is still running -> IsBusy MUST clear immediately so resize timer is not stuck
            tracker.Cancel(resetViewport: true);
            Assert(!tracker.IsBusy && !tracker.IsCurrent(g1.Generation) && g1.Token.IsCancellationRequested && tracker.LastSyncedViewport is null,
                "CancelPendingHyperVDisplayFit left fittingHyperVDisplay stuck true");

            // 3. Resume & resize window -> G2 starts cleanly
            Assert(tracker.TryBegin(vp2, CancellationToken.None, TimeSpan.FromSeconds(20), out var g2) &&
                   tracker.IsBusy && tracker.IsCurrent(g2.Generation) && g2.Generation > g1.Generation,
                "Post-pause resize could not start a new display fit");

            // 4. Late finally/completion of G1 MUST NOT clear G2's busy state or overwrite viewport
            tracker.RecordSyncedViewport(g1.Generation, vp1);
            var g1Cleared = tracker.Complete(g1);
            Assert(!g1Cleared && tracker.IsBusy && tracker.IsCurrent(g2.Generation) && tracker.LastSyncedViewport is null,
                "Late completion of superseded fit request cleared or corrupted active request G2");

            // 5. G2 records viewport and completes cleanly
            tracker.RecordSyncedViewport(g2.Generation, vp2);
            var g2Cleared = tracker.Complete(g2);
            Assert(g2Cleared && !tracker.IsBusy && tracker.LastSyncedViewport == vp2,
                "Active fit request G2 did not clear busy state on completion");

            // 6. Switch to standalone window & return, and task switch: cancel clears busy and resets viewport for re-fit
            Assert(tracker.TryBegin(vp3, CancellationToken.None, TimeSpan.FromSeconds(20), out var g3) && tracker.IsBusy,
                "Standalone/task-switch pre-fit failed to start");
            tracker.Cancel(resetViewport: true);
            Assert(!tracker.IsBusy && tracker.LastSyncedViewport is null,
                "Standalone/task-switch cancel did not clear busy state");
            Assert(tracker.TryBegin(vp3, CancellationToken.None, TimeSpan.FromSeconds(20), out var g4) && tracker.IsBusy,
                "Returning from standalone or switching task failed to re-fit");
            Assert(!tracker.Complete(g3) && tracker.IsBusy, "Late g3 completion cleared g4");
            Assert(tracker.Complete(g4) && !tracker.IsBusy, "g4 completion failed to clear busy");
        }));
        await Check("hyperv-display-cold-start-launch-verifier-cancel-and-no-reply-timeout", async () => {
            var coldRoot = Path.Combine(root, "hv-cold-start"); Directory.CreateDirectory(coldRoot);
            var st = new SessionState { VmId = Guid.NewGuid().ToString("D"), Options = new() { Root = coldRoot, PlatformId = "hyperv", VmName = "HV-ColdStart" } };
            var sec = new Secrets { VmPassword = "ValidPassword!123" };

            // Subcase A: Caller cancels during slow launch-verifier cold start on isolated displaySpawner ->
            // display returns immediately, main pipe NEVER receives launch-verifier and stays on ConnectionSequence == 1.
            var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLaunchReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var mainRunningReplies = 0;
            var mainSawLaunchVerifierA = false;
            Task? mainServerA = null;
            Task? spawnerServerA = null;
            var hvA = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeColdCancelMain-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    mainServerA = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"running\""))
                                    {
                                        Interlocked.Increment(ref mainRunningReplies);
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"True\",\"code\":\"OK\"}");
                                    }
                                    else if (line.Contains("\"launch-verifier\""))
                                        mainSawLaunchVerifierA = true;
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: (_, _) => Task.FromException<Stream>(new InvalidOperationException("Cancelled cold start should not connect display pipe")),
                displayColdStartViaLauncher: true,
                spawnerConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeColdCancelSpawner-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    spawnerServerA = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"launch-verifier\""))
                                    {
                                        launchEntered.TrySetResult();
                                        await releaseLaunchReply.Task;
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"999999\",\"code\":\"OK\"}");
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });
            hvA.LaunchVerifierTimeout = TimeSpan.FromSeconds(4);

            Assert(await hvA.IsRunning(st, CancellationToken.None) && hvA.HasManagementConnection && hvA.ConnectionSequence == 1,
                "Cold-start subcase A failed initial connect");
            using var cancelCts = new CancellationTokenSource();
            var coldSyncTask = hvA.SyncGuestDisplayMode(st, sec, 1280, 720, cancelCts.Token);
            await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var swCancel = System.Diagnostics.Stopwatch.StartNew();
            cancelCts.Cancel();
            var cancelledFast = false;
            try { await coldSyncTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { cancelledFast = true; }
            swCancel.Stop();
            releaseLaunchReply.TrySetResult();
            var mainAfterCancel = await hvA.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert(cancelledFast && swCancel.ElapsedMilliseconds < 1000 && !mainSawLaunchVerifierA &&
                   mainAfterCancel && hvA.HasManagementConnection && hvA.ConnectionSequence == 1 &&
                   hvA.ManagementWorkerLaunchCount == 1 && hvA.ElevatedPromptCount == 0 && mainRunningReplies == 2,
                "Cancelling display cold-start touched, aborted, or replaced healthy main management pipe");
            await hvA.DisposeAsync();
            if (mainServerA is not null) await mainServerA.WaitAsync(TimeSpan.FromSeconds(3));
            if (spawnerServerA is not null) await spawnerServerA.WaitAsync(TimeSpan.FromSeconds(3));

            // Subcase B: Isolated displaySpawner launch-verifier hangs with NO reply ->
            // 1) Main management pipe stays completely unblocked WHILE spawner is hung;
            // 2) Timeout disposes ONLY displaySpawner, NEVER aborts/reconnects main pipe, NEVER swaps management worker,
            //    and NEVER triggers another elevation prompt (ConnectionSequence == 1, ManagementWorkerLaunchCount == 1).
            var hungEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var mainRunningRepliesB = 0;
            var mainSawLaunchVerifierB = false;
            var spawnerSawSpawnerOnly = false;
            Task? mainServerB = null;
            Task? spawnerServerB = null;
            var hvB = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeColdHangMain-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    mainServerB = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"running\""))
                                    {
                                        Interlocked.Increment(ref mainRunningRepliesB);
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"True\",\"code\":\"OK\"}");
                                    }
                                    else if (line.Contains("\"launch-verifier\""))
                                        mainSawLaunchVerifierB = true;
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: (_, _) => Task.FromException<Stream>(new InvalidOperationException("Hung launch-verifier should not reach display pipe")),
                displayColdStartViaLauncher: true,
                spawnerConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeColdHangSpawner-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    spawnerServerB = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"init\""))
                                    {
                                        spawnerSawSpawnerOnly = line.Contains("\"spawnerOnly\":true");
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    }
                                    else if (line.Contains("\"launch-verifier\""))
                                    {
                                        hungEntered.TrySetResult();
                                        await hungRelease.Task; // Never replies during timeout window
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });
            hvB.LaunchVerifierTimeout = TimeSpan.FromMilliseconds(450);

            Assert(await hvB.IsRunning(st, CancellationToken.None) && hvB.ConnectionSequence == 1 && hvB.ManagementWorkerLaunchCount == 1,
                "Cold-start subcase B failed initial connect");
            var swHang = System.Diagnostics.Stopwatch.StartNew();
            var hangSyncTask = hvB.SyncGuestDisplayMode(st, sec, 1280, 720, CancellationToken.None);
            await hungEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // While displaySpawner is completely hung, main management pipe MUST stay immediately responsive on sequence 1!
            var duringHangRunning = await hvB.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert(duringHangRunning && hvB.HasManagementConnection && hvB.ConnectionSequence == 1,
                "Hung display cold-start blocked main management pipe");

            var timedOut = false;
            try { await hangSyncTask.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (SetupException ex) when (ex.Message.Contains("超时")) { timedOut = true; }
            swHang.Stop();
            var afterHangRunning = await hvB.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            hungRelease.TrySetResult();
            Assert(timedOut && swHang.ElapsedMilliseconds < 2500 &&
                   spawnerSawSpawnerOnly && !mainSawLaunchVerifierB &&
                   afterHangRunning && hvB.HasManagementConnection &&
                   hvB.ConnectionSequence == 1 && hvB.ManagementWorkerLaunchCount == 1 &&
                   hvB.ElevatedPromptCount == 0 && mainRunningRepliesB == 3,
                "Hung display cold-start aborted main pipe, replaced management worker, or triggered re-elevation");
            await hvB.DisposeAsync();
            if (mainServerB is not null) await mainServerB.WaitAsync(TimeSpan.FromSeconds(3));
            if (spawnerServerB is not null) await spawnerServerB.WaitAsync(TimeSpan.FromSeconds(3));
        });
        await Check("hyperv-display-spawner-recovers-after-no-reply-outer-timeout-and-init-unavailable-without-re-elevation", async () => {
            var recRoot = Path.Combine(root, "hv-spawner-recover"); Directory.CreateDirectory(recRoot);
            var st = new SessionState { VmId = Guid.NewGuid().ToString("D"), Options = new() { Root = recRoot, PlatformId = "hyperv", VmName = "HV-Recover" } };
            var sec = new Secrets { VmPassword = "ValidPassword!123" };

            // Scenario 1: Round 1 spawner hangs with NO reply AND outer wait (150ms) expires BEFORE inner RPC timeout (5s) ->
            // spawner #1 is retired immediately, main stays alive on seq 1, and Round 2 resize rebuilds spawner #2
            // via the live main worker (launch-verifier spawnerOnly:true) and succeeds guest resolution sync with zero UAC!
            var spawnerConnSeq = 0;
            var mainSpawnerLaunches = 0;
            var mainRunningCount = 0;
            var hungEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverTasks = new List<Task>();

            var hv = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeRecMain-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    serverTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"running\""))
                                    {
                                        Interlocked.Increment(ref mainRunningCount);
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"True\",\"code\":\"OK\"}");
                                    }
                                    else if (line.Contains("\"launch-verifier\"") && line.Contains("\"spawnerOnly\":true"))
                                    {
                                        Interlocked.Increment(ref mainSpawnerLaunches);
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"888888\",\"code\":\"OK\"}");
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeRecDisp-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    serverTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"sync-display\""))
                                    {
                                        var payload = JsonSerializer.Serialize(new { before = "1024x768", after = "1440x900", applied = "1440x900", selectedZoom = 1.0, modes = new[] { "1440x900" } });
                                        var env = JsonSerializer.Serialize(new { ok = true, value = payload, code = "OK" });
                                        await w.WriteLineAsync(env);
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayColdStartViaLauncher: true,
                spawnerConnectFixture: async (_, ct) => {
                    var seq = Interlocked.Increment(ref spawnerConnSeq);
                    var pipeName = "ClaudomeRecSpawner-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    serverTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"launch-verifier\""))
                                    {
                                        if (seq == 1)
                                        {
                                            hungEntered.TrySetResult();
                                            await hungRelease.Task; // Hung first spawner
                                        }
                                        else
                                        {
                                            await w.WriteLineAsync("{\"ok\":true,\"value\":\"777777\",\"code\":\"OK\"}");
                                        }
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });
            // Force outer wait (150ms) to expire well BEFORE inner RPC read timeout (5s)
            hv.LaunchVerifierTimeout = TimeSpan.FromSeconds(5);
            hv.OuterLaunchWaitOverride = TimeSpan.FromMilliseconds(150);

            Assert(await hv.IsRunning(st, CancellationToken.None) && hv.ConnectionSequence == 1, "Recover test initial connect failed");

            // Round 1: spawner #1 hangs, outer wait fires first -> fails cleanly without disrupting main pipe
            var r1TimedOut = false;
            try { await hv.SyncGuestDisplayMode(st, sec, 1280, 720, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (SetupException ex) when (ex.Message.Contains("超时")) { r1TimedOut = true; }
            Assert(r1TimedOut && await hv.IsRunning(st, CancellationToken.None) &&
                   hv.HasManagementConnection && hv.ConnectionSequence == 1 && hv.ManagementWorkerLaunchCount == 1,
                "Round 1 outer-timeout did not fail cleanly or disrupted main management pipe");

            // Round 2 (resize to 1440x900): recovers fresh spawner #2 via existing main worker and syncs resolution!
            hv.OuterLaunchWaitOverride = TimeSpan.FromSeconds(4);
            var r2 = await hv.SyncGuestDisplayMode(st, sec, 1440, 900, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            hungRelease.TrySetResult();
            Assert(r2 is not null && r2.After == "1440x900" &&
                   hv.HasManagementConnection && hv.ConnectionSequence == 1 &&
                   hv.ManagementWorkerLaunchCount == 1 && hv.ElevatedPromptCount == 0 &&
                   hv.SpawnerRecoveryCount == 1 && mainSpawnerLaunches == 1 && spawnerConnSeq == 2 && mainRunningCount == 2,
                "Round 2 display sync did not recover spawner without replacing main worker or prompting UAC");
            await hv.DisposeAsync();
            await Task.WhenAll(serverTasks).WaitAsync(TimeSpan.FromSeconds(3));

            // Scenario 2: Spawner unavailable at init (skipInitialSpawnerAttach=true) -> first resize recovers seamlessly
            var initTasks = new List<Task>();
            var initMainSpawnerLaunches = 0;
            var hvInitMiss = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeInitMissMain-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    initTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"running\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"True\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"launch-verifier\"") && line.Contains("\"spawnerOnly\":true"))
                                    {
                                        Interlocked.Increment(ref initMainSpawnerLaunches);
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"666666\",\"code\":\"OK\"}");
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeInitMissDisp-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    initTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"sync-display\""))
                                    {
                                        var payload = JsonSerializer.Serialize(new { before = "1024x768", after = "1280x720", applied = "1280x720", selectedZoom = 1.0, modes = new[] { "1280x720" } });
                                        var env = JsonSerializer.Serialize(new { ok = true, value = payload, code = "OK" });
                                        await w.WriteLineAsync(env);
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayColdStartViaLauncher: true,
                spawnerConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeInitMissSp-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    initTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"initialized\",\"code\":\"OK\"}");
                                    else if (line.Contains("\"launch-verifier\""))
                                        await w.WriteLineAsync("{\"ok\":true,\"value\":\"555555\",\"code\":\"OK\"}");
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                skipInitialSpawnerAttach: true);
            Assert(await hvInitMiss.IsRunning(st, CancellationToken.None) && hvInitMiss.ConnectionSequence == 1,
                "Init-miss subcase initial connect failed");
            var firstSync = await hvInitMiss.SyncGuestDisplayMode(st, sec, 1280, 720, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert(firstSync is not null && firstSync.After == "1280x720" &&
                   hvInitMiss.HasManagementConnection && hvInitMiss.ConnectionSequence == 1 &&
                   hvInitMiss.ManagementWorkerLaunchCount == 1 && hvInitMiss.ElevatedPromptCount == 0 &&
                   hvInitMiss.SpawnerRecoveryCount == 1 && initMainSpawnerLaunches == 1,
                "Init-unavailable spawner did not recover cleanly via live main worker without re-elevation");
            await hvInitMiss.DisposeAsync();
            await Task.WhenAll(initTasks).WaitAsync(TimeSpan.FromSeconds(3));
        });
        await Check("hyperv-spawner-init-hang-rejection-and-recovery-channel-no-reply-late-reply-and-dispose-cleanup", async () => {
            var matRoot = Path.Combine(root, "hv-recovery-matrix"); Directory.CreateDirectory(matRoot);
            var st = new SessionState { VmId = Guid.NewGuid().ToString("D"), Options = new() { Root = matRoot, PlatformId = "hyperv", VmName = "HV-Matrix" } };
            var sec = new Secrets { VmPassword = "ValidPassword!123" };

            static string? ExtractId(string jsonLine)
            {
                try
                {
                    using var doc = JsonDocument.Parse(jsonLine);
                    return doc.RootElement.TryGetProperty("id", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                }
                catch { return null; }
            }

            // Matrix Test A:
            // 1) Initial spawner connects but hangs on `init` -> bounded by SpawnerAttachTimeout (220ms) & temp disposed, main stays alive on seq 1.
            // 2) Rebuild #1: isolated recoveryChannel gets NO reply -> bounded timeout, main pipe NEVER closed & NEVER receives launch-verifier.
            // 3) Rebuild #2: recoveryChannel sends stale mismatched-id reply BEFORE real reply -> stale discarded; replacement spawner #1 hangs on `init` -> bounded timeout & temp disposed.
            // 4) Rebuild #3: recoveryChannel succeeds + replacement spawner #2 initializes -> SyncGuestDisplayMode returns 1600x900 on SAME main worker (seq 1, 0 UAC).
            var mainSawLaunchVerifier = false;
            var mainRunningReplies = 0;
            var spawnerAttempt = 0;
            var recoveryAttempt = 0;
            var hangReleases = new List<TaskCompletionSource>();
            var tasks = new List<Task>();

            var hv = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeMatMain-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    tasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractId(line);
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    else if (line.Contains("\"running\""))
                                    {
                                        Interlocked.Increment(ref mainRunningReplies);
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "True", code = "OK" }));
                                    }
                                    else if (line.Contains("\"launch-verifier\""))
                                        mainSawLaunchVerifier = true;
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeMatDisp-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    tasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractId(line);
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    else if (line.Contains("\"sync-display\""))
                                    {
                                        var payload = JsonSerializer.Serialize(new { before = "1280x720", after = "1600x900", applied = "1600x900", selectedZoom = 1.0, modes = new[] { "1600x900" } });
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = payload, code = "OK" }));
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayColdStartViaLauncher: true,
                spawnerConnectFixture: async (_, ct) => {
                    var seq = Interlocked.Increment(ref spawnerAttempt);
                    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (hangReleases) hangReleases.Add(hold);
                    var pipeName = "ClaudomeMatSp-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    tasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractId(line);
                                    if (line.Contains("\"init\""))
                                    {
                                        if (seq == 1) await hold.Task; // Initial spawner hangs on init
                                        else if (seq == 2) await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = false, value = "", code = "VM_SCOPE" })); // Replacement spawner rejects init
                                        else if (seq == 3) await hold.Task; // Replacement spawner hangs on init
                                        else await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    }
                                    else if (line.Contains("\"launch-verifier\""))
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "999991", code = "OK" }));
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                recoveryConnectFixture: async (_, ct) => {
                    var seq = Interlocked.Increment(ref recoveryAttempt);
                    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (hangReleases) hangReleases.Add(hold);
                    var pipeName = "ClaudomeMatRec-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    tasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractId(line);
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    else if (line.Contains("\"launch-verifier\""))
                                    {
                                        if (seq == 1)
                                            await hold.Task; // Recovery channel #1 hangs with NO reply
                                        else
                                        {
                                            // Inject a stale late reply with mismatched id BEFORE the real reply
                                            await w.WriteLineAsync(JsonSerializer.Serialize(new { id = "stale-late-reply-id", ok = true, value = "999992", code = "OK" }));
                                            await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "999993", code = "OK" }));
                                        }
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });
            hv.LaunchVerifierTimeout = TimeSpan.FromMilliseconds(240);
            hv.SpawnerAttachTimeout = TimeSpan.FromMilliseconds(240);

            // Step 1: Initial connect finishes promptly despite spawner #1 hanging on init; temp spawner is disposed; main stays healthy!
            var swInit = System.Diagnostics.Stopwatch.StartNew();
            Assert(await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)) &&
                   swInit.ElapsedMilliseconds < 2000 &&
                   hv.HasManagementConnection && hv.ConnectionSequence == 1 && hv.DisposedTempSpawnerCount == 1,
                "Initial connect hung on spawner init or leaked temp spawner");

            // Step 2: Rebuild #1 -> recovery channel #1 hangs with NO reply -> times out cleanly; main pipe stays untouched on seq 1!
            var rec1Failed = false;
            try { await hv.SyncGuestDisplayMode(st, sec, 1600, 900, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (SetupException) { rec1Failed = true; }
            Assert(rec1Failed && await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)) &&
                   hv.HasManagementConnection && hv.ConnectionSequence == 1 && !mainSawLaunchVerifier,
                "Recovery no-reply closed or disrupted main management pipe");

            // Step 3: Rebuild #2 -> recovery #2 injects stale id reply (discarded!) + replacement spawner #2 rejects init -> temp disposed; main stays on seq 1!
            var rec2Rejected = false;
            try { await hv.SyncGuestDisplayMode(st, sec, 1600, 900, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (SetupException) { rec2Rejected = true; }
            Assert(rec2Rejected && hv.DisposedTempSpawnerCount == 2 && hv.StaleReplyDiscardedCount >= 1 &&
                   await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)) &&
                   hv.ConnectionSequence == 1,
                "Rejected replacement spawner init was not disposed or stale reply was not discarded");

            // Step 4: Rebuild #3 -> replacement spawner #3 connects & hangs on init -> bounded timeout & temp disposed; main stays on seq 1!
            var rec3InitHung = false;
            try { await hv.SyncGuestDisplayMode(st, sec, 1600, 900, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (SetupException) { rec3InitHung = true; }
            Assert(rec3InitHung && hv.DisposedTempSpawnerCount == 3 &&
                   await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)) &&
                   hv.ConnectionSequence == 1,
                "Hung replacement spawner init was not bounded or leaked temp spawner");

            // Step 5: Rebuild #4 -> replacement spawner #4 initializes -> display sync succeeds on SAME main worker with ZERO UAC!
            var syncedOk = await hv.SyncGuestDisplayMode(st, sec, 1600, 900, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert(syncedOk is not null && syncedOk.After == "1600x900" &&
                   !mainSawLaunchVerifier && hv.HasManagementConnection && hv.ConnectionSequence == 1 &&
                   hv.ManagementWorkerLaunchCount == 1 && hv.ElevatedPromptCount == 0 &&
                   hv.SpawnerRecoveryCount == 1 && mainRunningReplies == 4,
                "Final retry after recovery failures did not succeed cleanly on same main worker");

            foreach (var h in hangReleases) h.TrySetResult();
            await hv.DisposeAsync();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3));

            // Matrix Test B: DisposeAsync during an in-flight spawner rebuild aborts immediately and cleans up temp spawner!
            var inFlightInitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlightHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposeTasks = new List<Task>();
            var hvDisp = new HyperV(
                connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeDispMain-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    disposeTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractId(line);
                                    if (line.Contains("\"init\"")) await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    else if (line.Contains("\"running\"")) await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "True", code = "OK" }));
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                displayConnectFixture: (_, _) => Task.FromException<Stream>(new InvalidOperationException("Should abort before display connect")),
                displayColdStartViaLauncher: true,
                spawnerConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeDispSp-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    disposeTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"init\""))
                                    {
                                        inFlightInitEntered.TrySetResult();
                                        await inFlightHold.Task;
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                },
                skipInitialSpawnerAttach: true,
                recoveryConnectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeDispRec-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    disposeTasks.Add(Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractId(line);
                                    if (line.Contains("\"init\"")) await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    else if (line.Contains("\"launch-verifier\"")) await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "999994", code = "OK" }));
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    }));
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });
            hvDisp.SpawnerAttachTimeout = TimeSpan.FromSeconds(10);
            Assert(await hvDisp.IsRunning(st, CancellationToken.None), "Dispose matrix test initial connect failed");
            var inFlightSync = hvDisp.SyncGuestDisplayMode(st, sec, 1280, 720, CancellationToken.None);
            await inFlightInitEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var swDisp = System.Diagnostics.Stopwatch.StartNew();
            await hvDisp.DisposeAsync();
            var abortedOnDispose = false;
            try { await inFlightSync.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { abortedOnDispose = true; }
            catch (ObjectDisposedException) { abortedOnDispose = true; }
            swDisp.Stop();
            inFlightHold.TrySetResult();
            Assert(abortedOnDispose && swDisp.ElapsedMilliseconds < 1500 && hvDisp.DisposedTempSpawnerCount == 1,
                "DisposeAsync during in-flight rebuild failed to abort promptly or leaked temp spawner");
            await Task.WhenAll(disposeTasks).WaitAsync(TimeSpan.FromSeconds(3));
        });
        await Check("hyperv-stale-reply-preserves-unrelated-process-and-only-reclaims-verified-owned-child", async () => {
            var ownRoot = Path.Combine(root, "hv-stale-pid"); Directory.CreateDirectory(ownRoot);
            var st = new SessionState { VmId = Guid.NewGuid().ToString("D"), Options = new() { Root = ownRoot, PlatformId = "hyperv", VmName = "HV-StalePid" } };

            static string? ExtractReqId(string jsonLine)
            {
                try
                {
                    using var doc = JsonDocument.Parse(jsonLine);
                    return doc.RootElement.TryGetProperty("id", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                }
                catch { return null; }
            }

            // 1. Start a genuinely unrelated process (not a Claudome worker) and inject its PID as a mismatched stale reply
            //    during a normal `running` status query -> stale reply MUST be discarded, query MUST succeed, and
            //    the unrelated process MUST stay alive!
            using var unrelated = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            System.Diagnostics.Process? ownedLatePwsh = null;
            try
            {
                Assert(!unrelated.HasExited, "Unrelated fixture process exited prematurely");
                Task? mainSrv = null;
                var hv = new HyperV(connectFixture: async (_, ct) => {
                    var pipeName = "ClaudomeStaleUnrel-" + Guid.NewGuid().ToString("N");
                    var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    mainSrv = Task.Run(async () => {
                        using (server)
                        {
                            await server.WaitForConnectionAsync();
                            using var r = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                            var w = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                            try
                            {
                                while (await r.ReadLineAsync() is { } line)
                                {
                                    if (line.Contains("\"exit\"")) break;
                                    var id = ExtractReqId(line);
                                    if (line.Contains("\"init\""))
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "initialized", code = "OK" }));
                                    else if (line.Contains("\"running\""))
                                    {
                                        // Mismatched numeric reply citing an unrelated live PID
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id = "unregistered-stale-id", ok = true, value = unrelated.Id.ToString(), code = "OK" }));
                                        await w.WriteLineAsync(JsonSerializer.Serialize(new { id, ok = true, value = "True", code = "OK" }));
                                    }
                                }
                            }
                            catch { }
                            finally { try { w.Dispose(); } catch { } }
                        }
                    });
                    var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous);
                    await client.ConnectAsync(5000, ct);
                    return client;
                });

                var running = await hv.IsRunning(st, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
                unrelated.Refresh();
                Assert(running && hv.StaleReplyDiscardedCount == 1 && hv.VerifiedOrphanChildKilledCount == 0 && !unrelated.HasExited,
                    "Discarding a mismatched numeric reply killed an unrelated process or broke status query");
                await hv.DisposeAsync();
                if (mainSrv is not null) await mainSrv.WaitAsync(TimeSpan.FromSeconds(3));

                // 2. Verify TryKillVerifiedOwnedPwshChild refuses non-pwsh process even with valid timestamp,
                //    AND DOES reclaim a genuinely owned pwsh child started within the launch window.
                var nowUtc = DateTime.UtcNow;
                Assert(!HyperV.TryKillVerifiedOwnedPwshChild(unrelated.Id, nowUtc) && !unrelated.HasExited,
                    "TryKillVerifiedOwnedPwshChild killed a non-pwsh process");

                var pwshPath = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
                    .Select(dir => Path.Combine(dir.Trim(), "pwsh.exe")).FirstOrDefault(File.Exists);
                if (pwshPath is not null)
                {
                    var launchUtc = DateTime.UtcNow;
                    ownedLatePwsh = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(pwshPath, "-NoLogo -NoProfile -Command Start-Sleep -Seconds 30")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    Assert(ownedLatePwsh is not null && !ownedLatePwsh.HasExited, "Owned pwsh fixture failed to start");
                    // A stale timestamp far in the past (simulating PID reuse / pre-existing unrelated pwsh) must NOT kill it
                    Assert(!HyperV.TryKillVerifiedOwnedPwshChild(ownedLatePwsh!.Id, launchUtc.AddMinutes(5)) && !ownedLatePwsh.HasExited,
                        "TryKillVerifiedOwnedPwshChild killed a pwsh started outside the launch time window");
                    // Matching launch timestamp cleanly reclaims the owned pwsh child
                    Assert(HyperV.TryKillVerifiedOwnedPwshChild(ownedLatePwsh.Id, launchUtc) && ownedLatePwsh.WaitForExit(3000),
                        "TryKillVerifiedOwnedPwshChild failed to reclaim verified owned late pwsh child");
                }
            }
            finally
            {
                try { if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true); } catch { }
                try { if (ownedLatePwsh is not null && !ownedLatePwsh.HasExited) ownedLatePwsh.Kill(entireProcessTree: true); ownedLatePwsh?.Dispose(); } catch { }
            }
        });
        var report = new { dateUtc = DateTime.UtcNow, type = "isolated local fixtures; no VM installation, real subscription or host network changes", passed = rows.Count - failed, failed, tests = rows };
        JsonFile.Write(Path.Combine(output, "installer-tests.json"), report);
        Console.WriteLine(JsonSerializer.Serialize(new { passed = rows.Count - failed, failed }));
        return failed == 0 ? 0 : 1;
    }
    private static HttpResponseMessage Reply(HttpRequestMessage request, byte[] bytes, HttpStatusCode status = HttpStatusCode.OK) => new(status) { RequestMessage = request, Content = new ByteArrayContent(bytes) };
    private sealed class ProgressSink<T>(List<T> rows) : IProgress<T> { public void Report(T value) => rows.Add(value); }
    private sealed class FakeConsole : IVmConsole
    {
        public int Calls, Attaches;
        public bool TryShow(string machineId) { Calls++; return true; }
        public void Attach(string virtualBoxDirectory, string machineId) { Attaches++; }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(callback(request));
    }
    private sealed class FakeRunner(Func<string[], string> callback) : ICommandRunner
    {
        public List<string[]> Commands { get; } = [];
        public Task<string> Run(string exe, IEnumerable<string> args, CancellationToken token, int seconds = 120)
        {
            var command = args.ToArray(); Commands.Add(command); return Task.FromResult(callback(command));
        }
    }
}
