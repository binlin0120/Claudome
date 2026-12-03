using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ClaudeSetup;

public sealed partial class SetupWindow
{
    private bool changingGpuSharing;

    private Secrets? GpuCredentialsFor(SessionState target)
    {
        if (!ReferenceEquals(state, target)) return null;
        var credentials = new Secrets { VmPassword = CurrentGuestPassword() };
        if (target.Options.HasUsableGuestPassword(credentials.VmPassword)) return credentials;
        if (target.Options.Remember && SecretStore.Load(target) is { } saved &&
            target.Options.HasUsableGuestPassword(saved.VmPassword))
            return new Secrets { VmPassword = saved.VmPassword };
        return null;
    }

    private async Task<string> RecoverGpuLoginDisplayAsync(SessionState target, HyperV? backend, CancellationToken token, bool quiet = false)
    {
        try
        {
            var vmDirectory = target.Options.VmDirectory;
            if (!File.Exists(Path.Combine(vmDirectory, ".claudome-gpu.json")) &&
                !File.Exists(Path.Combine(vmDirectory, target.Options.VmName, ".claudome-gpu.json")))
                return "not-applicable";
            if (GpuCredentialsFor(target) is not { } credentials) return "unavailable";
            if (!quiet) SetDesktopConnectionStatus("正在核对共享 GPU 驱动权限…");
            return backend is null
                ? await HyperV.RepairGpuLoginDisplayWithCurrentToken(target, credentials, token)
                : await backend.RepairGpuLoginDisplay(target, credentials, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Debug.WriteLine("Hyper-V GPU login display: " + Redaction.SafeError(error));
            return "unavailable";
        }
    }

    internal static string FormatGpuSharingStatus(HyperV.GpuSharingStatus status)
    {
        var device = string.IsNullOrWhiteSpace(status.Model) ? "" : status.Model + " · ";
        return device + (status.Mode switch
        {
            "enabled" when status.ProblemCode == 0 => "已挂载，虚拟机内设备状态正常。",
            "enabled" when status.ProblemCode == 43 => "已挂载，但 Windows 已停用显卡（代码 43）。可尝试修复并重启。",
            "enabled" when status.ProblemCode is int code => $"已挂载，但虚拟机内显卡不可用（设备错误代码 {code}）。可以撤销共享 GPU。",
            "enabled" => status.Running ? "已挂载，尚未确认虚拟机内的设备状态。登录 Windows 后可刷新。" : "已挂载，等待虚拟机启动。",
            "restore" => "此前的 GPU 设置尚未完全恢复。可以点击撤销。",
            "external" => "检测到由其他工具配置的 GPU。请通过原工具管理。",
            "off" when !status.Supported => !string.IsNullOrWhiteSpace(status.ReasonDetail)
                ? status.ReasonDetail
                : status.ReasonCode switch
                {
                    "GPU_VM_NOT_GEN2" => "当前虚拟机不是第二代（Gen2）Hyper-V 虚拟机，不支持共享 GPU。",
                    "GPU_VM_HAS_NIC" => "当前虚拟机仍存在普通虚拟网卡，共享 GPU 仅支持无普通虚拟网卡的受控 Hyper-V 虚拟机。",
                    "GPU_COMMAND_UNAVAILABLE" => "宿主机缺少 Hyper-V GPU 分区管理命令，请检查系统版本与 Hyper-V 模块。",
                    "GPU_NO_PARTITIONABLE" => "宿主机未枚举到可由 Hyper-V 分区的显卡。请确认宿主机显卡与驱动支持 GPU-P。",
                    "GPU_NO_NVIDIA" => "宿主机未发现已签名的 NVIDIA 独立显卡。当前版本仅支持 NVIDIA 显卡。",
                    "GPU_MULTIPLE_CANDIDATES" => "检测到多张可分区的 NVIDIA 显卡，当前版本仅支持单张目标 NVIDIA 显卡。",
                    "GPU_DRIVER_PATH" => "检测到 NVIDIA 显卡，但宿主机 nvlddmkm 驱动路径未通过 DriverStore 核验，请重新安装官方 NVIDIA 驱动后重试。",
                    _ => "未找到满足共享 GPU 启用条件的单张 NVIDIA 显卡。"
                },
            "off" when !status.Running => "可以启用。请先启动虚拟机并进入 Windows，再刷新状态。",
            "off" => "可以启用，当前未挂载。",
            _ => "无法识别当前共享 GPU 状态。"
        });
    }

    private void OpenGpuSharingDialog()
    {
        if (!ProductProfile.IsHyperVStandalone || state.Options.PlatformId != "hyperv" || !Guid.TryParse(state.VmId, out _))
        {
            Notice("请先载入已创建的 Hyper-V 任务。");
            return;
        }
        if (ActivateToolWindow(ToolWindowKind.GpuSharing)) return;
        if (busy || enteringWorkspace || shuttingDownVm || recoveringDisplay || SharingOperationActive)
        {
            Notice("请等待当前操作完成，再打开共享 GPU。");
            return;
        }

        var target = state;
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Title = "Claudome 共享 GPU", Name = "GpuSharingDialog",
            Width = 560, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.CanMinimize,
            Background = ModalSurface, Foreground = Ink, FontFamily = FontFamily, Content = panel
        };
        var vmName = Text("当前虚拟机 · " + target.Options.VmName, 16);
        vmName.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(vmName);
        var description = Text("当前支持可由 Hyper-V 分区的 NVIDIA 显卡。首次开启会从本机复制驱动，可能需要几分钟。", 12);
        description.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(description);
        var statusText = Text("正在检查显卡和虚拟机状态…", 13);
        statusText.Name = "GpuSharingStatus";
        statusText.TextWrapping = TextWrapping.Wrap;
        statusText.Margin = new Thickness(0, 12, 0, 12);
        panel.Children.Add(statusText);
        HyperV.GpuSharingStatus? status = null;
        var reads = new CancellationTokenSource();
        var readToken = reads.Token;
        bool reading = false;
        var refresh = Action("刷新状态", (_, _) => { });
        var enable = Action("启用共享 GPU", (_, _) => { }, true);
        var repair = Action("修复代码 43", (_, _) => { }, true);
        var disable = Action("撤销共享 GPU", (_, _) => { });
        var close = Action("关闭", (_, _) => dialog.Close());
        enable.Name = "EnableGpuSharingButton";
        repair.Name = "RepairGpuSharingButton";
        disable.Name = "DisableGpuSharingButton";
        panel.Children.Add(new WrapPanel { Children = { enable, repair, disable, refresh, close } });
        void UpdateButtons()
        {
            var ready = !reading && !changingGpuSharing;
            refresh.IsEnabled = ready;
            enable.IsEnabled = ready && status is { Supported: true, Running: true, Mode: "off" };
            var canRepair = status is { Mode: "enabled", Running: true };
            repair.Content = status?.ProblemCode == 43 ? "修复代码 43" : "修复登录黑屏";
            repair.Visibility = canRepair ? Visibility.Visible : Visibility.Collapsed;
            repair.IsEnabled = ready && canRepair;
            disable.IsEnabled = ready && status is { Mode: "enabled" or "restore" };
            close.IsEnabled = !changingGpuSharing;
        }
        void ShowStatus()
        {
            if (status is null) return;
            statusText.Text = FormatGpuSharingStatus(status);
        }
        Secrets? ReadGpuCredentials() => GpuCredentialsFor(target);
        async Task RefreshStatus()
        {
            reading = true;
            status = null;
            UpdateButtons();
            statusText.Text = "正在检查显卡和虚拟机状态…";
            try
            {
                await using var backend = new HyperV();
                Secrets? credentials = null;
                try { credentials = ReadGpuCredentials(); } catch (SetupException) { }
                status = await backend.ReadGpuSharingStatus(target, credentials, readToken);
                ShowStatus();
            }
            catch (OperationCanceledException) when (readToken.IsCancellationRequested) { }
            catch (Exception ex) { statusText.Text = Redaction.SafeError(ex); }
            finally { reading = false; UpdateButtons(); }
        }
        async Task ChangeSharing(bool turnOn, bool repairGpu = false)
        {
            if (!ReferenceEquals(state, target) || section != 7 || busy || enteringWorkspace || shuttingDownVm ||
                recoveringDisplay || connectingConsole || SharingOperationActive)
            {
                statusText.Text = "桌面正在处理其他操作，请稍后重试。";
                return;
            }
            Secrets? credentials = null;
            if (turnOn || repairGpu)
            {
                try { credentials = ReadGpuCredentials(); }
                catch (Exception ex) { statusText.Text = Redaction.SafeError(ex); return; }
                if (credentials is null)
                {
                    statusText.Text = "请先通过「更多 → 同步虚拟机账号密码」同步当前 Windows 密码。";
                    return;
                }
            }
            var operationName = repairGpu ? "修复共享 GPU" : turnOn ? "启用共享 GPU" : "撤销共享 GPU";
            var confirmation = repairGpu
                ? "请先在虚拟机内保存工作。Claudome 将修复共享 GPU 的驱动配置并重启这台虚拟机。确定继续？"
                : status?.Running == true
                ? "请先在虚拟机内保存工作。此操作会正常关机并重新启动当前虚拟机。确定继续？"
                : "确定撤销当前虚拟机的共享 GPU？";
            if (MessageBox.Show(dialog, confirmation, operationName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            if (connectingConsole || shuttingDownVm || busy || SharingOperationActive || !ReferenceEquals(state, target))
            {
                statusText.Text = "桌面正在重新连接，请稍后重试。";
                return;
            }

            changingGpuSharing = true;
            UpdateSharingOperationUi();
            UpdateButtons();
            status = null;
            statusText.Text = repairGpu ? "正在修复显卡驱动并重启虚拟机…"
                : turnOn ? "正在准备驱动并重启虚拟机，请保持 Claudome 打开…"
                : "正在撤销 GPU 挂载并恢复虚拟机设置…";
            var wasConnected = consoleHost?.IsAttached == true || hyperVRdpHost?.IsConnected == true || standaloneRdpWindow?.IsVisible == true;
            var resumeDesktop = autoConnectDesktop || wasConnected;
            try
            {
                ReleaseDesktopWindow();
                await desktopHandoffGate.WaitAsync();
                desktopHandoffGate.Release();
                await using var backend = new HyperV();
                status = repairGpu
                    ? await backend.RepairGpuSharing(target, credentials!)
                    : await backend.ChangeGpuSharing(target, turnOn, credentials);
                SetDesktopConnectionStatus("共享 GPU 配置已更新。", clearSticky: true);
                standaloneRdpWindow?.SetStatusNotice("共享 GPU 配置已更新。", clearSticky: true);
                ShowStatus();
            }
            catch (Exception ex)
            {
                statusText.Text = operationName + "未能确认完成。" + Redaction.SafeError(ex) + " 请刷新状态。";
            }
            finally
            {
                changingGpuSharing = false;
                UpdateSharingOperationUi();
                UpdateButtons();
                if (resumeDesktop && status?.Running != false && !desktopConnectionPolicy.Suspended && ReferenceEquals(state, target))
                {
                    autoConnectDesktop = true;
                    await ConnectDesktop();
                }
            }
        }
        refresh.Click += async (_, _) => await RefreshStatus();
        enable.Click += async (_, _) => await ChangeSharing(true);
        disable.Click += async (_, _) => await ChangeSharing(false);
        repair.Click += async (_, _) => await ChangeSharing(false, repairGpu: true);
        UpdateButtons();
        dialog.Loaded += async (_, _) => await RefreshStatus();
        dialog.Closing += (_, e) => e.Cancel = changingGpuSharing;
        dialog.Closed += (_, _) => { reads.Cancel(); reads.Dispose(); };
        ShowToolWindow(ToolWindowKind.GpuSharing, dialog);
    }
}
