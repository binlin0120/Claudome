using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ClaudeSetup;

internal sealed class HyperVDisplayFitTracker
{
    internal sealed class Request
    {
        public long Generation { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token => Cts.Token;
        public Request(long generation, CancellationTokenSource cts) { Generation = generation; Cts = cts; }
    }

    private readonly object gate = new();
    private long nextGeneration;
    private long activeGeneration;
    private CancellationTokenSource? activeCts;
    private ConsolePixelSize? lastSyncedViewport;

    public bool IsBusy => Volatile.Read(ref activeGeneration) != 0;
    public long ActiveGeneration => Volatile.Read(ref activeGeneration);
    public ConsolePixelSize? LastSyncedViewport
    {
        get { lock (gate) return lastSyncedViewport; }
    }

    public bool IsCurrent(long generation) => generation != 0 && Volatile.Read(ref activeGeneration) == generation;

    public bool TryBegin(ConsolePixelSize viewport, CancellationToken lifetime, TimeSpan timeout, out Request request)
    {
        CancellationTokenSource? previousCts;
        lock (gate)
        {
            if (activeGeneration != 0 && lastSyncedViewport == viewport)
            {
                request = null!;
                return false;
            }
            var generation = ++nextGeneration;
            previousCts = activeCts;
            var localCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            localCts.CancelAfter(timeout);
            activeCts = localCts;
            Volatile.Write(ref activeGeneration, generation);
            request = new Request(generation, localCts);
        }
        try { previousCts?.Cancel(); } catch { }
        return true;
    }

    public void RecordSyncedViewport(long generation, ConsolePixelSize viewport)
    {
        lock (gate)
        {
            if (activeGeneration == generation)
                lastSyncedViewport = viewport;
        }
    }

    public void Cancel(bool resetViewport = false)
    {
        CancellationTokenSource? previousCts;
        lock (gate)
        {
            nextGeneration++;
            Volatile.Write(ref activeGeneration, 0);
            previousCts = activeCts;
            activeCts = null;
            if (resetViewport) lastSyncedViewport = null;
        }
        try { previousCts?.Cancel(); } catch { }
    }

    public bool Complete(Request request)
    {
        var clearedActive = false;
        lock (gate)
        {
            if (activeGeneration == request.Generation)
            {
                Volatile.Write(ref activeGeneration, 0);
                if (ReferenceEquals(activeCts, request.Cts)) activeCts = null;
                clearedActive = true;
            }
        }
        try { request.Cts.Dispose(); } catch { }
        return clearedActive;
    }
}

public sealed partial class SetupWindow
{
    private Grid? desktopView;
    private Grid? shellBody;
    private ScrollViewer? shellContentScroll;
    private Border? desktopTopBar;
    private Button? desktopReconnectMenuItem, desktopNetworkConnectMenuItem, desktopPauseMenuItem;
    private string? lastCompletedDesktopStatus;
    private StackPanel? desktopDetailDrawer;
    private WrapPanel? desktopActionCluster;
    private Button? desktopTopBarToggle, desktopFullscreenButton;
    private bool desktopTopBarCollapsed, desktopFullscreen;
    private readonly FullscreenResolutionRequest desktopFullscreenResolution = new();
    private WindowStyle savedWindowStyle = WindowStyle.SingleBorderWindow;
    private WindowState savedWindowState = WindowState.Normal;
    private ResizeMode savedResizeMode = ResizeMode.CanResize;
    private Border? desktopResumeNetworkBanner;
    private TextBlock? desktopResumeNetworkText;
    private Button? desktopRetryNetworkBtn, desktopReconfigureNetworkBtn;
    private StackPanel? desktopGuidePanel, consoleIdleOverlay;
    private System.Windows.Controls.Primitives.Popup? desktopMaintenancePopup;
    private Expander? desktopMaintenanceExpander, desktopStepGuideExpander;
    private Button? idleWizardButton;
    private TextBlock? consolePlaceholder,softwareChecklist,guideStepText;
    private ComboBox? guideStepChoice;
    private string guidePhase="";
    private Button? desktopContinue, desktopSyncAuth, desktopRecoverDisplay, desktopForceRepair, desktopRecoverDisplayMenuItem, desktopForceRepairMenuItem, desktopManualAdsPower;
    private Border? desktopForceRepairBanner, desktopOobeBanner;
    private TextBlock? desktopManualAdsGuide, desktopFinishHint;
    private Button? desktopConfirmAdsExit, desktopFinish;
    private bool recoveringDisplay;
    private string framebufferConflictVm = "";
    private Border? consoleFrame;
    private TextBlock? desktopActivity;
    private ProgressBar? desktopActivityProgress;
    private string latestTaskActivity="",latestTaskDownload="";
    private bool taskFaulted, installationNetworkFailed;
    private NativeConsoleHost? consoleHost;
    private HyperVRdpConsoleHost? hyperVRdpHost;
    private HyperVStandaloneRdpWindow? standaloneRdpWindow;
    private HyperVDesktopMode hyperVDesktopMode = HyperVDesktopMode.None;
    private bool explicitHyperVFallbackToA;
    private string autoSwitchedToRouteBVmId = "";
    private bool autoSwitchingToRouteB;
    private Button? desktopClipboardBadge, desktopAudioButton, desktopMicButton;
    private bool changingAudioRedirection;
    private bool handlingEnhancedDrop;
    private readonly StickyDesktopNoticeState stickyDesktopNotice = new();
    private TextBlock? desktopResolutionBadge;
    private readonly SemaphoreSlim desktopHandoffGate = new(1, 1);

    internal static bool ShouldAutoHandoverFromAToB(
        string platformId,
        bool guestReady,
        bool explicitFallbackToA,
        bool isAttachedA,
        bool isRouteBConnected,
        string currentVmId,
        string alreadySwitchedVmId,
        bool busyClosingOrShuttingDown) =>
        platformId == "hyperv" &&
        guestReady &&
        !explicitFallbackToA &&
        isAttachedA &&
        !isRouteBConnected &&
        !string.IsNullOrEmpty(currentVmId) &&
        !string.Equals(currentVmId, alreadySwitchedVmId, StringComparison.OrdinalIgnoreCase) &&
        !busyClosingOrShuttingDown;
    private Button? desktopRestartAdminBtn;
    private Button? fallbackVmConnectMenuItem;
    private bool fittingVBoxDisplay;
    private readonly HyperVDisplayFitTracker hyperVDisplayFit = new();
    private bool fittingHyperVDisplay => hyperVDisplayFit.IsBusy;
    private Button? openStandaloneHyperV, topStandaloneHyperV;
    private bool waitingForGuestFrame;
    private DateTime? waitingForGuestFrameSinceUtc;
    private bool notifiedMultiCoreBlankTimeout;
    private VBoxDisplayLayout? lastVBoxLayout;
    private readonly DispatcherTimer consoleResizeTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };

    internal static Rect ComputeCentered16By9Frame(double availableWidth, double availableHeight)
    {
        if (availableWidth <= 0 || availableHeight <= 0 ||
            double.IsNaN(availableWidth) || double.IsNaN(availableHeight) ||
            double.IsInfinity(availableWidth) || double.IsInfinity(availableHeight))
            return new Rect(0, 0, 0, 0);

        const double targetRatio = 16.0 / 9.0;
        var widthFromHeight = availableHeight * targetRatio;
        double width;
        double height;
        if (widthFromHeight <= availableWidth)
        {
            width = Math.Floor(widthFromHeight);
            height = Math.Floor(availableHeight);
        }
        else
        {
            width = Math.Floor(availableWidth);
            height = Math.Floor(availableWidth / targetRatio);
        }
        width = Math.Max(1, Math.Min(width, availableWidth));
        height = Math.Max(1, Math.Min(height, availableHeight));
        var x = Math.Max(0, Math.Floor((availableWidth - width) / 2.0));
        var y = Math.Max(0, Math.Floor((availableHeight - height) / 2.0));
        return new Rect(x, y, width, height);
    }
    private TextBlock? consoleStatus,consoleGuide;
    private readonly TextBlock creationNote=Text("首次创建前填写的 CPU、内存与磁盘参数会实际传入虚拟机。",11);
    private bool connectingConsole,autoConnectDesktop,desktopTimerHooked,closingDesktop;
    private readonly DesktopConnectionPolicy desktopConnectionPolicy=new();
    private CancellationTokenSource? desktopConnectionCancellation;
    private ConsoleWindow? lastConsoleWindow;
    private sealed record PendingConsole(string VmId, string Executable, string? Name, string? Config);
    private PendingConsole? pendingConsole;

    private IReadOnlyList<NodeImportIssue> lastImportIssues=[];
    private void ShowImportIssues()=>Notice(lastImportIssues.Count==0?"没有单条导入错误记录。":string.Join("\n",lastImportIssues.Take(12).Select(x=>$"第 {x.Index} 项：{x.Reason}")));
    private readonly DispatcherTimer desktopTimer=new(){Interval=TimeSpan.FromSeconds(2)};
    private void RefreshCreationFields()
    {
        var created=!string.IsNullOrEmpty(state.VmId);
        foreach (var field in new[] { vmName, memory, cpu, disk, user, root })
        {
            field.IsReadOnly = created;
            if (created)
            {
                field.Background = Pale;
                field.ToolTip = "原虚拟机的参数已锁定。可在「虚拟机」页新建独立环境。";
            }
            else
            {
                field.ClearValue(Control.BackgroundProperty);
                field.ClearValue(FrameworkElement.ToolTipProperty);
            }
        }
        useCustomVmConfig.IsEnabled=!created;
        UpdateInitialVideoLimitVisibility();
        localGuestPasswordControls.Visibility = state.Options.UsesMicrosoftGuestAccount ? Visibility.Collapsed : Visibility.Visible;
        microsoftGuestPasswordHint.Visibility = state.Options.UsesMicrosoftGuestAccount ? Visibility.Visible : Visibility.Collapsed;
        creationNote.Text=created?"原虚拟机已创建，这些新建参数已锁定。CPU 和内存请在正常关机后通过“虚拟机桌面”的资源调整入口修改；磁盘不会被自动缩小或覆盖。":"首次创建前填写的 CPU、内存与磁盘参数会实际传入虚拟机。";
        UpdateCreationCpuNemWarning();
    }
    private void DrawDesktop()
    {
        title.Text="专属桌面";subtitle.Text="";
        if(desktopView is null) {
            desktopView=new Grid{MinHeight=340,Margin=new Thickness(0,0,0,4)};
            desktopView.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
            desktopView.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});

            var guide=new StackPanel();desktopGuidePanel=guide;
            consoleStatus=Text("待连接虚拟机",12,false);consoleStatus.Margin=new Thickness(0,0,10,0);consoleStatus.VerticalAlignment=VerticalAlignment.Center;
            consoleGuide=Text("",11.5);consoleGuide.Margin=new Thickness(0,0,0,6);
            softwareChecklist=Text("",11);softwareChecklist.Margin=new Thickness(0);desktopActivity=Text("",11.5);desktopActivity.Margin=new Thickness(0,4,0,0);
            var safetyBadgeBox=new Border{Background=Pale,BorderBrush=Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),Padding=new Thickness(10,8,10,8),Margin=new Thickness(0,4,0,8),Child=new StackPanel{Children={consoleGuide,softwareChecklist}}};
            desktopActivityProgress=new ProgressBar{Height=4,Margin=new Thickness(0,6,0,2),Foreground=Accent,Visibility=Visibility.Collapsed};
            desktopContinue=Action("连接到虚拟机",async(_,_)=>await ResumeDesktopTask(),true);
            desktopRestartAdminBtn = Action("以管理员身份重启", (_, _) => RestartAsAdministrator(), true);
            desktopRestartAdminBtn.Name = "DesktopRestartAdminButton";
            desktopRestartAdminBtn.Visibility = ProductProfile.IsHyperVStandalone && !Machine.HasHyperVConsoleAccess ? Visibility.Visible : Visibility.Collapsed;
            desktopSyncAuth=Action("同步虚拟机密码",async(_,_)=>await SyncGuestCredentialsDialog());
            desktopManualAdsPower = Action("手动使用 AdsPower", (_, _) => SelectManualAdsPower());
            desktopManualAdsGuide = Text("", 11.5);
            desktopConfirmAdsExit = Action("确认 AdsPower 出口", (_, _) => ConfirmBrowserExit());
            desktopFinish = Action("完成设置", (_, _) => { if (IsProtectionReadyForFinish()) FinishWorkspace(); else Navigate(5); }, true);
            desktopFinishHint = Text("", 11);
            openStandaloneHyperV = Action("在独立窗口查看 Hyper-V 桌面", async (_, _) => await ShowStandaloneHyperVAsync());
            topStandaloneHyperV = Action("独立窗口查看", async (_, _) => await ShowStandaloneHyperVAsync());
            fallbackVmConnectMenuItem = Action("回退原生控制台 (VMConnect)", async (_, _) => { if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false; await FallbackToNativeVmConnectAsync(); });
            desktopRecoverDisplay = Action("保存状态并恢复显示", async (_, _) => await RecoverVirtualBoxDisplay(), true);
            desktopRecoverDisplay.Visibility = Visibility.Collapsed;
            desktopForceRepair = Action("强制关闭并恢复 1 核", async (_, _) => await ForceRepairVirtualBoxDialog(), true);
            desktopRecoverDisplayMenuItem = Action("保存状态并恢复显示", async (_, _) => await RecoverVirtualBoxDisplay());
            desktopForceRepairMenuItem = Action("强制关闭无响应虚拟机并修复", async (_, _) => await ForceRepairVirtualBoxDialog());
            if (ProductProfile.IsHyperVStandalone)
            {
                desktopRecoverDisplayMenuItem.Visibility = Visibility.Collapsed;
                desktopForceRepairMenuItem.Visibility = Visibility.Collapsed;
            }
            var forceRepairText = Text("检测到多核虚拟机持续无画面（0×0），可能触发了 NEM 跨核死锁。建议强制关闭并自动恢复为 1 核（保留原磁盘与进度）。", 11, false);
            forceRepairText.Margin = new Thickness(0, 0, 0, 6);
            desktopForceRepairBanner = new Border
            {
                Background = Pale, BorderBrush = Accent, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 6, 0, 2), Visibility = Visibility.Collapsed,
                Child = new StackPanel { Children = { forceRepairText, desktopForceRepair } }
            };

            guideStepChoice=Choice([]);guideStepChoice.Template=source.Template;guideStepChoice.DisplayMemberPath="Title";
            guideStepText=Text("",11.5);
            guideStepChoice.SelectionChanged+=(_,_)=>{if(guideStepText is not null)guideStepText.Text=(guideStepChoice.SelectedItem as CustomerGuideStep)?.Instructions??"";};

            var maintenanceBtn = Action("更多 ▾", (_, _) => { if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = !desktopMaintenancePopup.IsOpen; });
            maintenanceBtn.Name = "DesktopMoreMenuButton";
            maintenanceBtn.ToolTip = "桌面工具、剪贴板、操作指引与诊断";
            var clipboardExpander = new Expander
            {
                Header = "剪贴板（直贴纯文本 / 手动回退）", IsExpanded = false, Foreground = Ink, Background = ModalSurface, Margin = new Thickness(0, 6, 0, 0),
                Content = CreateClipboardControls()
            };
            desktopStepGuideExpander = new Expander
            {
                Header = "操作指引与检测网址", Foreground = Ink, Background = ModalSurface, Margin = new Thickness(0, 6, 0, 0),
                Content = new StackPanel { Children = { guideStepChoice, new ScrollViewer { Content = guideStepText, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Row(Action("复制检测网址", (_, _) => { Clipboard.SetText("https://ip.net.coffee/claude"); Notice("已复制检测页网址到主机剪贴板。可直接 Ctrl+V 粘贴或使用手动传送纯文本。"); })) } }
            };
            desktopReconnectMenuItem = Action("重新连接桌面", async (_, _) =>
            {
                if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
                stickyDesktopNotice.Clear();
                explicitHyperVFallbackToA = false;
                desktopConnectionPolicy.ResumeExplicitly();
                autoConnectDesktop = true;
                await ConnectDesktop(requested: true, renewHyperVRdp: true);
            }, true);
            desktopReconnectMenuItem.Name = "DesktopReconnectMenuItem";
            desktopNetworkConnectMenuItem = Action("一键连接网络", async (_, _) =>
            {
                if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
                stickyDesktopNotice.Clear();
                await EnterOriginalWorkspace(networkOnly: true);
            });
            desktopNetworkConnectMenuItem.Name = "DesktopNetworkConnectMenuItem";
            desktopPauseMenuItem = Action("保存并暂停", (_, _) =>
            {
                if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
                stickyDesktopNotice.Clear();
                PauseCurrentTask();
            });
            desktopMaintenanceExpander = new Expander
            {
                Header = "桌面与排障工具", IsExpanded = true, Foreground = Ink, Background = ModalSurface,
                Content = new StackPanel
                {
                    Children =
                    {
                        safetyBadgeBox,
                        desktopReconnectMenuItem,
                        desktopNetworkConnectMenuItem,
                        desktopPauseMenuItem,
                        openStandaloneHyperV,
                        Action("开始验真（安全验真页）", (_, _) => { if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false; Navigate(5); }),
                        clipboardExpander,
                        desktopStepGuideExpander,
                        Action("黑屏与启动诊断", async (_, _) => await ReadVmDiagnostic()),
                        Action("同步虚拟机账号密码", async (_, _) => await SyncGuestCredentialsDialog()),
                        fallbackVmConnectMenuItem,
                        Action("重新配置本任务网络", async (_, _) => { if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false; await ReconfigureGuestNetworkWithConfirmation(); }),
                        Action("备用线路", async (_, _) => await PickSavedRoute()),
                        Action("检查 Clash / AdsPower", async (_, _) => await RunValidation(false, false)),
                        Action("适配显示区域", async (_, _) => await FitDisplayFromMenuAsync()),
                        desktopRecoverDisplayMenuItem,
                        desktopForceRepairMenuItem,
                        Action("关机后设置分辨率上限", (_, _) => ShowPoweredOffVideoLimitDialog()),
                        Action(ProductProfile.IsHyperVStandalone ? "资源调整" : "关机后调整 CPU / 内存", (_, _) => ResourceDialog()),
                        Action("打开网络配置", (_, _) => { if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false; Navigate(3); })
                    }
                }
            };
            if (ProductProfile.IsHyperVStandalone && desktopMaintenanceExpander.Content is StackPanel maintenanceItems)
            {
                var gpuButton = Action("共享 GPU", (_, _) =>
                {
                    if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
                    OpenGpuSharingDialog();
                });
                gpuButton.Name = "DesktopGpuSharingButton";
                maintenanceItems.Children.Insert(5, gpuButton);
            }
            desktopMaintenancePopup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = maintenanceBtn,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                AllowsTransparency = true, StaysOpen = false, VerticalOffset = 6,
                Child = new Border { Background = ModalSurface, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(14), Width = 350, MaxHeight = 540, Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = desktopMaintenanceExpander } }
            };

            desktopTopBarToggle = Action("▲ 收起", (_, _) => ToggleDesktopTopBar());
            desktopTopBarToggle.Name = "DesktopTopBarToggle";
            desktopTopBarToggle.ToolTip = "收起或展开专属桌面顶部工具栏";
            desktopFullscreenButton = Action("⛶ 全屏", (_, _) => ToggleDesktopFullscreen());
            desktopFullscreenButton.Name = "DesktopFullscreenButton";
            desktopFullscreenButton.ToolTip = "切换 Claudome 内嵌桌面全屏（按 Esc 退出）";
            desktopClipboardBadge = Action("剪贴板：待连接", (_, _) =>
            {
                if (state.Options.DirectClipboardDisabled)
                {
                    if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = true;
                    return;
                }
                StartHyperVDirectClipboardSync(state.VmId);
            });
            desktopClipboardBadge.Name = "DesktopClipboardBadge";
            desktopClipboardBadge.FontSize = 11;
            desktopClipboardBadge.Padding = new Thickness(9, 4, 9, 4);
            desktopClipboardBadge.Margin = new Thickness(0, 0, 6, 0);
            desktopClipboardBadge.ToolTip = "B 路线纯文本直贴剪贴板独立状态（不代表文件或设备共享；点击可重连或查看详情）";

            desktopAudioButton = Action("🔇 声音关", async (_, _) => await ToggleHyperVAudioRedirectionAsync(togglePlayback: true));
            desktopAudioButton.Name = "DesktopAudioPlaybackButton";
            desktopAudioButton.FontSize = 11;
            desktopAudioButton.Padding = new Thickness(9, 4, 9, 4);
            desktopAudioButton.Margin = new Thickness(0, 0, 6, 0);
            desktopAudioButton.ToolTip = "独立开关虚拟机声音外放（开启时会重连桌面进入增强音频会话，基础会话为默认与回退路径）";

            desktopMicButton = Action("🎙 麦关", async (_, _) => await ToggleHyperVAudioRedirectionAsync(togglePlayback: false));
            desktopMicButton.Name = "DesktopMicrophoneButton";
            desktopMicButton.FontSize = 11;
            desktopMicButton.Padding = new Thickness(9, 4, 9, 4);
            desktopMicButton.Margin = new Thickness(0, 0, 6, 0);
            desktopMicButton.ToolTip = "独立开关虚拟机麦克风语音输入（默认关闭；关闭后立即撤回麦克风重定向并重连生效）";

            var persistentCluster = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            desktopResolutionBadge = Text("", 11);
            desktopResolutionBadge.Margin = new Thickness(0, 0, 8, 0);
            desktopResolutionBadge.VerticalAlignment = VerticalAlignment.Center;
            desktopResolutionBadge.Visibility = Visibility.Collapsed;
            persistentCluster.Children.Add(desktopResolutionBadge);
            persistentCluster.Children.Add(desktopClipboardBadge);
            persistentCluster.Children.Add(desktopAudioButton);
            persistentCluster.Children.Add(desktopMicButton);
            if(ProductProfile.IsHyperVStandalone)persistentCluster.Children.Add(Action("共享磁盘",(_,_)=>OpenSharedDriveDialog()));
            persistentCluster.Children.Add(BuildDesktopUpdateNotice());
            persistentCluster.Children.Add(desktopFullscreenButton);
            persistentCluster.Children.Add(desktopTopBarToggle);
            persistentCluster.Children.Add(maintenanceBtn);

            var topBarRow = new DockPanel { LastChildFill = true };
            var actionCluster = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            desktopActionCluster = actionCluster;
            foreach (var item in new UIElement[] { desktopRestartAdminBtn, desktopContinue, desktopRecoverDisplay, desktopSyncAuth, desktopManualAdsPower, desktopConfirmAdsExit, desktopFinish })
                actionCluster.Children.Add(item);
            DockPanel.SetDock(persistentCluster, Dock.Right);
            DockPanel.SetDock(actionCluster, Dock.Right);
            topBarRow.Children.Add(persistentCluster);
            topBarRow.Children.Add(actionCluster);
            topBarRow.Children.Add(consoleStatus);

            desktopOobeBanner = new Border
            {
                Background = Pale,
                BorderBrush = Accent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 4, 0, 2),
                Visibility = Visibility.Collapsed,
                Child = Text("首次 Windows 初始化暂用原生安装窗口；请按屏幕完成系统许可等首次设置，进入桌面并准备就绪后会自动切换为专属桌面。当前标题栏与临时缩放属正常现象，配置可能需要数分钟，请勿强行关闭。", 11.5, false)
            };

            desktopResumeNetworkText = Text("", 11.5, false);
            desktopResumeNetworkText.Margin = new Thickness(0, 0, 0, 6);
            desktopRetryNetworkBtn = Action("重试检查原网络", async (_, _) => await StartInstall(checkSavedNetwork: true));
            desktopRetryNetworkBtn.Name = "DesktopRetryNetworkButton";
            desktopReconfigureNetworkBtn = Action("重新配置本任务网络", async (_, _) => await ReconfigureGuestNetworkWithConfirmation(), true);
            desktopReconfigureNetworkBtn.Name = "DesktopReconfigureNetworkButton";
            desktopResumeNetworkBanner = new Border
            {
                Name = "DesktopResumeNetworkBanner",
                Background = Pale,
                BorderBrush = Accent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 4, 0, 2),
                Visibility = Visibility.Collapsed,
                Child = new StackPanel
                {
                    Children =
                    {
                        desktopResumeNetworkText,
                        Row(desktopRetryNetworkBtn, desktopReconfigureNetworkBtn)
                    }
                }
            };

            desktopDetailDrawer = new StackPanel
            {
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed,
                Children =
                {
                    desktopOobeBanner,
                    desktopResumeNetworkBanner,
                    desktopForceRepairBanner,
                    desktopActivity,
                    desktopActivityProgress,
                    desktopManualAdsGuide,
                    desktopFinishHint
                }
            };

            guide.Children.Add(topBarRow);
            guide.Children.Add(desktopDetailDrawer);
            desktopTopBar = new Border
            {
                Name = "DesktopTopBar",
                Background = Surface,
                BorderBrush = Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 0, 6),
                Child = guide
            };
            desktopTopBar.SizeChanged += (_, _) => UpdateDesktopFrameGeometry();
            desktopView.Children.Add(desktopTopBar);

            consoleHost=new NativeConsoleHost{Focusable=true,MinHeight=120,Visibility=Visibility.Collapsed};
            consoleHost.SizeChanged += (_, _) => {
                if (state.Options.PlatformId is not ("virtualbox" or "hyperv") || consoleHost?.IsAttached != true) return;
                consoleResizeTimer.Stop();
                consoleResizeTimer.Start();
            };
            hyperVRdpHost = new HyperVRdpConsoleHost();
            hyperVRdpHost.View.Visibility = Visibility.Collapsed;
            hyperVRdpHost.SourceSizeChanged += (sw, sh) =>
            {
                if (hyperVDesktopMode != HyperVDesktopMode.EmbeddedRdp || section != 7) return;
                var avail = GetDesktopFrameAvailableArea();
                var layout = HyperVRdpDisplayGeometry.ComputeForSource(avail.Width, avail.Height, sw, sh);
                SetDesktopConnectionStatus(state.SetupFinished ? DesktopConnectedStatus() : layout.StatusText);
                UpdateDesktopFrameGeometry();
            };
            hyperVRdpHost.Connected += _ =>
            {
                if (hyperVDesktopMode != HyperVDesktopMode.EmbeddedRdp || section != 7) return;
                var avail = GetDesktopFrameAvailableArea();
                var layout = HyperVRdpDisplayGeometry.ComputeForSource(avail.Width, avail.Height, hyperVRdpHost.SourceWidth, hyperVRdpHost.SourceHeight);
                SetDesktopConnectionStatus(state.SetupFinished ? DesktopConnectedStatus() : layout.StatusText);
                UpdateDesktopFrameGeometry();
                UpdateDesktopActivity();
                UpdateNativeClipboardControl();
            };
            hyperVRdpHost.Disconnected += (expected, code, desc) =>
            {
                if (expected || closingDesktop || shuttingDownVm || changingAudioRedirection) return;
                if (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp)
                {
                    var droppedEnhanced = hyperVRdpHost.LastDisconnectedWasEnhanced;
                    StopHyperVDirectClipboardSync();
                    CancelPendingHyperVDisplayFit(resetViewport: true);
                    hyperVDesktopMode = HyperVDesktopMode.None;
                    hyperVRdpHost.View.Visibility = Visibility.Collapsed;
                    if (consoleFrame is not null) consoleFrame.Background = Surface;
                    if (diskExpansionActive)
                    {
                        var progressNote = string.IsNullOrWhiteSpace(diskExpansionProgressText)
                            ? "系统盘扩容进行中，虚拟机已按计划暂时关机，完成后将自动重连桌面…"
                            : diskExpansionProgressText + "（虚拟机已按计划暂时关机，完成后将自动重连桌面）";
                        SetDesktopConnectionStatus(progressNote);
                        UpdateDesktopActivity();
                        return;
                    }
                    if (droppedEnhanced && !handlingEnhancedDrop && !changingAudioRedirection)
                    {
                        _ = HandleUnexpectedEnhancedAudioDropAsync(code, desc);
                        return;
                    }
                    var detail = string.IsNullOrWhiteSpace(desc) ? $"连接码 {code}" : desc;
                    SetDesktopConnectionStatus($"B 路线桌面连接已断开（{detail}）。可点击「重新连接桌面」或「回退原生控制台 (VMConnect)」。");
                    UpdateDesktopActivity();
                }
            };
            consolePlaceholder=new TextBlock{Text="当前还没有运行中的虚拟机",MaxWidth=640,TextAlignment=TextAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,Foreground=Ink,FontSize=16,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8)};
            idleWizardButton = Action("前往安装向导  →", (_, _) => Navigate(1), true);
            idleWizardButton.HorizontalAlignment = HorizontalAlignment.Center;
            consoleIdleOverlay = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Children = { consolePlaceholder, idleWizardButton } };
            var surface=new Grid();surface.Children.Add(consoleIdleOverlay);surface.Children.Add(consoleHost);surface.Children.Add(hyperVRdpHost.View);
            consoleFrame=new Border{Name="DesktopConsoleFrame",Background=Surface,BorderBrush=Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(14),ClipToBounds=true,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Child=surface};
            Grid.SetRow(consoleFrame, 1);
            desktopView.Children.Add(consoleFrame);
            desktopView.SizeChanged += (_, _) => UpdateDesktopFrameGeometry();
            desktopView.Loaded+=async(_,_)=>{autoConnectDesktop=!desktopConnectionPolicy.Suspended;desktopTimer.Start();UpdateDesktopGuide();UpdateDesktopFrameGeometry();if(autoConnectDesktop)await ConnectDesktop();};
            desktopView.Unloaded += (_, _) => {
                desktopTimer.Stop();
                consoleResizeTimer.Stop();
                desktopConnectionCancellation?.Cancel();
                ReleaseDesktopWindow();
                lastVBoxLayout = null;
            };
            if (!desktopTimerHooked)
            {
                Deactivated += (_, _) => consoleHost?.CancelPendingGuestFocus();
                PreviewMouseDown += (_, e) =>
                {
                    if (consoleHost?.IsAttached == true && e.OriginalSource is DependencyObject sourceObj && !IsDescendantOfHost(sourceObj))
                        consoleHost.CancelPendingGuestFocus();
                };
                consoleResizeTimer.Tick += async (_, _) => {
                    consoleResizeTimer.Stop();
                    if (connectingConsole || fittingVBoxDisplay || fittingHyperVDisplay || shuttingDownVm)
                    {
                        consoleResizeTimer.Start();
                        return;
                    }
                    await FitConnectedConsole(requested: state.Options.PlatformId == "hyperv");
                };
                desktopTimer.Tick += async (_, _) => {
                    UpdateDesktopGuide();
                    if (shuttingDownVm || changingGpuSharing || diskExpansionActive || changingAudioRedirection || handlingEnhancedDrop) return;
                    if (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp && hyperVRdpHost?.IsConnected == true)
                        return;
                    if (hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp && standaloneRdpWindow?.IsVisible == true)
                        return;
                    if(lastConsoleWindow is not null && !ConsoleWindowLocator.IsAlive(lastConsoleWindow, state.Options.VmName))
                    {
                        ReleaseDesktopWindow();
                        lastConsoleWindow = null;
                        lastVBoxLayout = null;
                        desktopConnectionPolicy.Suspend();
                        autoConnectDesktop = false;
                        SetDesktopConnectionStatus("原控制台已关闭，已停止自动连接。需要时请选择“重新连接桌面”。");
                    }
                    if (consoleHost?.IsAttached == true)
                    {
                        if (state.Options.PlatformId == "virtualbox")
                        {
                            if (lastVBoxLayout is null || (state.Completed.Contains("guest-ready") &&
                                lastVBoxLayout?.LastCheckedAspect is null && VirtualBoxDisplayFit.CanAdaptViewport(consoleHost.ViewportPixels)))
                                await FitConnectedConsole();
                            await RefreshDefaultNativeClipboard();
                        }
                        else if (state.Options.PlatformId == "hyperv")
                        {
                            // 4.1: Once guest-ready is persisted for the first time, perform a single serial A -> B handover
                            // unless the user explicitly requested Route A fallback or the window/VM is shutting down.
                            if (ShouldAutoHandoverFromAToB(
                                state.Options.PlatformId,
                                state.Completed.Contains("guest-ready"),
                                explicitHyperVFallbackToA,
                                consoleHost.IsAttached,
                                hyperVRdpHost?.IsConnected == true,
                                state.VmId,
                                autoSwitchedToRouteBVmId,
                                closingDesktop || shuttingDownVm || connectingConsole || autoSwitchingToRouteB || section != 7))
                            {
                                var targetState = state;
                                var targetVmId = state.VmId;
                                autoSwitchedToRouteBVmId = targetVmId;
                                autoSwitchingToRouteB = true;
                                try
                                {
                                    SetDesktopConnectionStatus("来宾桌面已就绪，正在自动切换为 16:9 专属桌面…");
                                    if (ReferenceEquals(state, targetState) &&
                                        string.Equals(state.VmId, targetVmId, StringComparison.OrdinalIgnoreCase) &&
                                        !explicitHyperVFallbackToA && !closingDesktop && !shuttingDownVm && section == 7)
                                    {
                                        await ConnectDesktop(requested: true);
                                    }
                                }
                                finally
                                {
                                    autoSwitchingToRouteB = false;
                                }
                                return;
                            }
                            // VMConnect can resize its outer HWND or restore its titlebar after interrupts/mode changes.
                            if (!fittingHyperVDisplay && lastConsoleWindow is not null &&
                                ConsoleWindowLocator.IsAlive(lastConsoleWindow, state.Options.VmName))
                            {
                                consoleHost.Fit();
                                consoleHost.ClipToLiveHyperVSurface();
                            }
                            await RefreshHyperVClipboardSettings();
                        }
                    }
                    else if (autoConnectDesktop && !desktopConnectionPolicy.Suspended && !connectingConsole)
                        await ConnectDesktop();
                };
                desktopTimerHooked = true;
            }
        }
        SetDesktopSidebar(true);
        main.Children.Add(desktopView);
        UpdateDesktopGuide();
        if (!enteringWorkspace && !connectingConsole)
            SetDesktopConnectionStatus(HasConnectedDesktop ? DesktopConnectedStatus() : DesktopWaitingText());
        FitDesktopViewport();
        UpdateNativeClipboardControl(nativeClipboardReady ? "双向剪贴板已开启，可直接复制粘贴。" : null);
        UpdateHyperVAudioControls();
    }
    private void UpdateDesktopGuide()
    {
        UpdateDesktopActivity();
        if(consoleGuide is null)return;
        consoleGuide.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        consoleGuide.Text = string.IsNullOrEmpty(state.VmId) ? "先通过安装向导创建或载入一个任务。" :
            state.SetupFinished ? "设置已完成" : state.Stage == state.Status ? state.Status : state.Stage + "\n" + state.Status;
        var softwarePhase = state.Completed.Contains("guest-ready");
        var phase = softwarePhase ? (state.Options.ManualAdsPower ? "software-manual" : "software") : "windows";
        if(guideStepChoice is not null&&guidePhase!=phase) {
            guidePhase=phase;guideStepChoice.ItemsSource=softwarePhase?CustomerGuide.Software(state.Options):CustomerGuide.Windows(state.Options);guideStepChoice.SelectedIndex=0;
        }
        if(desktopSyncAuth is not null)
        {
            var needsAuthSync = state.PendingActions.Any(a => a.Id == "guest-auth-sync");
            desktopSyncAuth.Visibility = (!string.IsNullOrEmpty(state.VmId) && (!state.Completed.Contains("guest-ready") || needsAuthSync))
                ? Visibility.Visible
                : Visibility.Collapsed;
            desktopSyncAuth.BorderBrush = needsAuthSync ? Accent : Line;
        }
        if(softwareChecklist is not null)
        {
            var outerStatus = BoundaryRuntime.IsWindowsSignInNetworkActive(state)
                ? "外层门禁：安装网络暂时保留（最长 10 分钟）。进入桌面后可同步账号。"
                : BoundaryRuntime.HasInstallationNetworkFor(state)
                    ? "外层门禁：安装网络通道已连通（仅经所选节点）"
                : BoundaryRuntime.HasActiveGateway(state)
                    ? BoundaryRuntime.BackendFor(state) is not null && state.NetworkPassed
                        ? "外层门禁：已锁定受控出站保护（无直连回退）"
                        : "外层门禁：受控通道已启动，来宾出口待核验"
                    : enteringWorkspace && busy && Deployment.HasConfiguredWorkspaceNetwork(state)
                        ? "外层门禁：正在建立受控连接"
                        : "外层门禁：未激活（默认阻断外网）";
            var networkVerified = BoundaryRuntime.HasActiveGateway(state) && state.NetworkPassed;
            var innerStatus = networkVerified && state.Options.ManualAdsPower ? "内层环境：来宾网络已核验，请按需检查 AdsPower"
                : networkVerified && state.BrowserRuntimePassed
                ? "内层环境：Clash 与专用浏览器参数已核验"
                : networkVerified
                    ? "内层环境：来宾网络已核验，浏览器待检查"
                : state.Completed.Contains("guest-ready")
                    ? "内层环境：待执行 Clash / AdsPower 回读核验"
                    : "内层环境：等待 Windows 与来宾工具就绪";
            var cpuMode = string.IsNullOrEmpty(state.VmId)
                ? "资源策略：待创建虚拟机"
                : state.Options.ManualCpuConfirmed
                    ? $"资源策略：{state.Options.CpuCount} 个虚拟 CPU（自定义）"
                    : $"资源策略：{state.Options.CpuCount} 个虚拟 CPU（默认配置）";
            softwareChecklist.Text = outerStatus + "\n" + innerStatus + "\n" + cpuMode;
        }
    }
    private void SetDesktopSidebar(bool enabled)
    {
        UpdateDesktopSidebarLayout(enabled);
        if(desktopGuidePanel is not null)desktopGuidePanel.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
        if(shellBody is not null && !IsCenteredConfigSection(section))
            shellBody.Margin = enabled
                ? (desktopFullscreen ? new Thickness(6, 4, 6, 4) : new Thickness(20, 10, 20, 10))
                : new Thickness(34, 18, 34, 16);
        if(shellContentScroll is not null)shellContentScroll.VerticalScrollBarVisibility=enabled?ScrollBarVisibility.Disabled:ScrollBarVisibility.Auto;
    }
    private void FitDesktopViewport()
    {
        if (section == 7 && desktopView is not null && shellContentScroll is not null && shellContentScroll.ActualHeight > 0)
            desktopView.Height = Math.Max(220, shellContentScroll.ActualHeight - (desktopFullscreen ? 2 : 6));
        UpdateDesktopFrameGeometry();
    }

    private Size GetDesktopFrameAvailableArea()
    {
        if (desktopView is null) return new Size(0, 0);
        var availW = desktopView.ActualWidth;
        if (availW <= 0 && shellContentScroll is not null) availW = shellContentScroll.ActualWidth;
        var totalH = desktopView.ActualHeight;
        if (totalH <= 0 && !double.IsNaN(desktopView.Height)) totalH = desktopView.Height;
        var topBarH = desktopTopBar is not null && desktopTopBar.Visibility == Visibility.Visible
            ? desktopTopBar.ActualHeight + desktopTopBar.Margin.Top + desktopTopBar.Margin.Bottom
            : 0;
        var availH = Math.Max(0, totalH - topBarH);
        return new Size(Math.Max(0, availW), availH);
    }

    private void UpdateDesktopFrameGeometry()
    {
        if (section != 7 || desktopView is null || consoleFrame is null) return;
        var avail = GetDesktopFrameAvailableArea();
        if (avail.Width <= 0 || avail.Height <= 0) return;

        Rect rect;
        if (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp && hyperVRdpHost is not null)
            rect = HyperVRdpDisplayGeometry.ComputeForSource(avail.Width, avail.Height, hyperVRdpHost.SourceWidth, hyperVRdpHost.SourceHeight).Bounds;
        else
            rect = ComputeCentered16By9Frame(avail.Width, avail.Height);

        if (rect.Width <= 0 || rect.Height <= 0) return;

        if (Math.Abs(consoleFrame.Width - rect.Width) >= 0.5 || double.IsNaN(consoleFrame.Width))
            consoleFrame.Width = rect.Width;
        if (Math.Abs(consoleFrame.Height - rect.Height) >= 0.5 || double.IsNaN(consoleFrame.Height))
            consoleFrame.Height = rect.Height;

        var fullscreenRdp = desktopFullscreen && hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp &&
            hyperVRdpHost?.IsConnected == true;
        if (desktopResolutionBadge is not null)
        {
            desktopResolutionBadge.Visibility = fullscreenRdp ? Visibility.Visible : Visibility.Collapsed;
            desktopResolutionBadge.Text = fullscreenRdp && hyperVRdpHost!.SourceWidth > 0
                ? $"来宾画面 {hyperVRdpHost.SourceWidth}×{hyperVRdpHost.SourceHeight}"
                : desktopFullscreenResolution.GuestModeReadback is { } guestMode
                    ? $"来宾系统 {guestMode.Replace('x', '×')}"
                    : "来宾分辨率待回读";
        }
        if (fullscreenRdp && !enteringWorkspace) _ = AdaptEmbeddedFullscreenAsync();

        if (consoleHost?.IsAttached == true && state.Options.PlatformId == "hyperv" && !fittingHyperVDisplay)
        {
            consoleHost.Fit();
            if (consoleHost.HasLiveGuestClip)
                consoleHost.ClipToLiveHyperVSurface();
        }
    }

    private void ToggleDesktopTopBar()
    {
        desktopTopBarCollapsed = !desktopTopBarCollapsed;
        ApplyDesktopTopBarState();
    }

    private void ApplyDesktopTopBarState()
    {
        if (desktopTopBarToggle is not null)
            desktopTopBarToggle.Content = desktopTopBarCollapsed ? "▼ 展开" : "▲ 收起";
        if (desktopActionCluster is not null)
            desktopActionCluster.Visibility = desktopTopBarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        if (desktopTopBar is not null)
        {
            desktopTopBar.Padding = desktopTopBarCollapsed ? new Thickness(10, 3, 10, 3) : new Thickness(12, 6, 12, 6);
            desktopTopBar.Margin = desktopTopBarCollapsed ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 6);
        }
        UpdateDesktopActivity();
        desktopTopBar?.UpdateLayout();
        UpdateDesktopFrameGeometry();
    }

    private void ToggleDesktopFullscreen() => SetDesktopFullscreen(!desktopFullscreen);

    private void SetDesktopFullscreen(bool enabled)
    {
        if (desktopFullscreen == enabled) return;
        desktopFullscreen = enabled;
        if (!enabled) desktopFullscreenResolution.Cancel();
        if (enabled)
        {
            savedWindowStyle = WindowStyle;
            savedWindowState = WindowState;
            savedResizeMode = ResizeMode;
            if (shellTopBar is not null) shellTopBar.Visibility = Visibility.Collapsed;
            if (shellHeading is not null) shellHeading.Visibility = Visibility.Collapsed;
            if (shellBottomBar is not null) shellBottomBar.Visibility = Visibility.Collapsed;
            if (shellBody is not null) shellBody.Margin = new Thickness(6, 4, 6, 4);
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            if (shellTopBar is not null) shellTopBar.Visibility = Visibility.Visible;
            if (shellHeading is not null) shellHeading.Visibility = section == 7 ? Visibility.Collapsed : Visibility.Visible;
            if (shellBottomBar is not null) shellBottomBar.Visibility = Visibility.Visible;
            if (shellBody is not null && !IsCenteredConfigSection(section))
                shellBody.Margin = section == 7 ? new Thickness(20, 8, 20, 8) : new Thickness(34, 18, 34, 16);
            WindowStyle = savedWindowStyle;
            ResizeMode = savedResizeMode;
            WindowState = savedWindowState;
        }
        if (desktopFullscreenButton is not null)
            desktopFullscreenButton.Content = desktopFullscreen ? "✕ 退出全屏" : "⛶ 全屏";
        if (consoleStatus is not null) SetDesktopConnectionStatus(consoleStatus.Text);
        UpdateDesktopActivity();
        UpdateLayout();
        FitDesktopViewport();
    }

    private async Task ReconfigureGuestNetworkWithConfirmation()
    {
        if (busy || recoveringDisplay) { Notice("请等待当前操作完成，或先暂停。"); return; }
        var finishedNote = state.SetupFinished
            ? "\n\n注意：重新写入来宾网络与防火墙规则后，将需要重新完成一次安全验真，再恢复「设置已完成」标记。"
            : "";
        if (MessageBox.Show(this,
            "变更范围：仅针对当前任务虚拟机，重新写入来宾 Clash 配置、清理非本任务出站放行规则并核验生效配置与出口（不会重装 Windows、不修改虚拟磁盘或清空浏览器资料）。" + finishedNote + "\n\n确认立即重新配置本任务网络吗？",
            "重新配置本任务网络", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await StartInstall(reconfigureGuestNetwork: true);
    }
    private void ReleaseDesktopWindow()
    {
        StopHyperVDirectClipboardSync();
        CancelPendingHyperVDisplayFit(resetViewport: true);
        desktopFullscreenResolution.Cancel();
        if (hyperVRdpHost is not null)
            hyperVRdpHost.View.Visibility = Visibility.Collapsed;
        if (hyperVRdpHost is not null || standaloneRdpWindow is not null)
            _ = ReleaseRdpSessionsAsync(hyperVRdpHost, standaloneRdpWindow);
        if (hyperVDesktopMode is HyperVDesktopMode.EmbeddedRdp or HyperVDesktopMode.StandaloneRdp)
            hyperVDesktopMode = HyperVDesktopMode.None;
        // A VMware frontend can switch to a different VM within its existing window.
        var switched = lastConsoleWindow is { } window &&
            !ConsoleWindowLocator.IsAlive(window, state.Options.VmName);
        consoleHost?.Detach(showOriginal: switched);
        SetWaitingForGuestFrame(false);
        nativeClipboardReady = false;
        hyperVClipboardSettingsVerified = false;
        nextNativeClipboardCheck = DateTime.MinValue;
        UpdateNativeClipboardControl();
        if (consoleFrame is not null) consoleFrame.Background = Surface;
    }

    private async Task ReleaseRdpSessionsAsync(HyperVRdpConsoleHost? embedded, HyperVStandaloneRdpWindow? standalone)
    {
        await desktopHandoffGate.WaitAsync();
        try
        {
            if (embedded is not null)
                await embedded.DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
            if (standalone is not null && await standalone.CloseCleanlyAsync() &&
                ReferenceEquals(standaloneRdpWindow, standalone))
                standaloneRdpWindow = null;
        }
        catch (Exception ex) { SetDesktopConnectionStatus(Redaction.SafeError(ex)); }
        finally { desktopHandoffGate.Release(); }
    }

    private async Task FitDisplayFromMenuAsync()
    {
        if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
        if (desktopFullscreen && hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp)
            await AdaptEmbeddedFullscreenAsync(explicitRequest: true);
        else await FitConnectedConsole(true);
    }

    private Task AdaptEmbeddedFullscreenAsync(bool explicitRequest = false)
    {
        if (desktopView is null || hyperVRdpHost is not { IsConnected: true } activeRdp)
            return Task.CompletedTask;
        var area = GetDesktopFrameAvailableArea();
        var task = state;
        return desktopFullscreenResolution.TryAdaptAsync(area.Width, area.Height,
            System.Windows.Media.VisualTreeHelper.GetDpi(desktopView), activeRdp,
            (width, height, token) => AdaptFullscreenGuestDisplayAsync(task, width, height, token, explicitRequest),
            message =>
            {
                if (desktopResolutionBadge is not null)
                {
                    desktopResolutionBadge.ToolTip = message;
                    if (activeRdp.SourceWidth <= 0 && desktopFullscreenResolution.GuestModeReadback is { } mode)
                        desktopResolutionBadge.Text = $"来宾系统 {mode.Replace('x', '×')}";
                }
                if (explicitRequest) SetDesktopConnectionStatus(message);
            }, explicitRequest);
    }

    private async Task<FullscreenAdaptationResult?> AdaptFullscreenGuestDisplayAsync(SessionState task, int width, int height,
        CancellationToken token, bool allowElevation = false)
    {
        if (!ReferenceEquals(task, state) || task.Options.PlatformId != "hyperv") return null;
        var login = AppliedLogin();
        if (!task.Options.HasUsableGuestPassword(login.VmPassword))
            return new("全屏已打开。需要原虚拟机登录资料才能应用更高的来宾分辨率。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        try
        {
            var result = await HyperV.SyncLocalFullscreenDisplayAsync(task, login, width, height, deadline.Token, allowElevation);
            if (result is { PowerOffRequired: true })
                return new($"虚拟机分辨率上限为 {result.MaximumWidth}×{result.MaximumHeight}。请在来宾中正常关机，再选「更多 → 关机后设置分辨率上限」。");
            if (result is { WorkerError: "display-helper-failed" })
                return new("来宾显示助手运行失败，当前画面已保留。");
            if (result is { WorkerError: "no-result" })
                return new(result.TaskResult is long code
                    ? $"来宾显示助手未返回结果（0x{code:X8}），当前画面已保留。"
                    : "来宾显示助手未返回结果，当前画面已保留。");
            var mode = string.IsNullOrEmpty(result?.After) ? null : result.After;
            return mode == $"{width}x{height}"
                ? new($"来宾系统已回读 {width}×{height}，等待会话更新画面。", mode)
                : new($"来宾系统当前为 {mode ?? "未取得"}，期望 {width}×{height}。", mode);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new("来宾分辨率回读未完成，已保留当前画面。");
        }
    }

    private void ShowPoweredOffVideoLimitDialog()
    {
        if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
        if (busy || recoveringDisplay)
        {
            Notice("请等当前操作结束。");
            return;
        }
        var task = state;
        if (task.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(task.VmId))
        {
            Notice("请先载入已有的 Hyper-V 任务。");
            return;
        }
        var tiers = new[] { (Width: 1920, Height: 1080), (Width: 2560, Height: 1440), (Width: 3840, Height: 2160) };
        var choices = Choice(tiers.Select(mode => $"{mode.Width}×{mode.Height}"));
        choices.SelectedIndex = 1;
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Title = "关机后设置分辨率上限", Owner = this, Width = 465,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel,
            Background = ModalSurface, Foreground = Ink, FontFamily = FontFamily
        };
        panel.Children.Add(Text("请保存工作，在虚拟机 Windows 中正常关机后，再应用分辨率档位。2K 屏建议选 2560×1440。", 12));
        panel.Children.Add(Field("来宾分辨率上限", choices));
        panel.Children.Add(Action("应用并核对", async (sender, _) =>
        {
            if (sender is not Button button || !ReferenceEquals(task, state) || choices.SelectedIndex < 0) return;
            var tier = tiers[choices.SelectedIndex];
            button.IsEnabled = false;
            try
            {
                var result = await HyperV.SetLocalVideoLimitAsync(task, tier.Width, tier.Height, CancellationToken.None);
                if (result.Status == "POWER_OFF_REQUIRED")
                {
                    Notice("虚拟机还没有正常关机。请先在来宾 Windows 里关机，再点应用。");
                    return;
                }
                if (result.Status != "APPLIED")
                {
                    Notice($"未能确认设置，Hyper-V 当前回读 {result.Width}×{result.Height}。");
                    return;
                }
                desktopFullscreenResolution.Cancel();
                dialog.Close();
                Notice($"已回读确认 {result.Width}×{result.Height} 上限。现在可以启动原任务并重新测试全屏。");
            }
            catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
            finally { button.IsEnabled = true; }
        }, true));
        ShowDecisionDialog(dialog);
    }

    private bool IsDescendantOfHost(DependencyObject? node)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, consoleHost)) return true;
            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void UpdateDesktopClipboardBadge()
    {
        if (desktopClipboardBadge is null) return;
        if (state.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(state.VmId) || !IsHyperVRouteBActiveOrPreferred())
        {
            desktopClipboardBadge.Visibility = Visibility.Collapsed;
            return;
        }
        desktopClipboardBadge.Visibility = Visibility.Visible;
        var clipboardDesktopReady = HasConnectedDesktop || standaloneRdpWindow?.IsVisible == true;
        var clipboardNetworkReady = !state.SetupFinished || BoundaryRuntime.HasActiveGateway(state);
        var connected = hyperVDirectClipboardConnected && string.Equals(hyperVDirectClipboardVm, state.VmId, StringComparison.OrdinalIgnoreCase);
        var badge = DescribeDirectClipboardBadge(state.Options.DirectClipboardDisabled, clipboardDesktopReady,
            clipboardNetworkReady, connected, hyperVDirectClipboardLaunch is not null,
            hyperVDirectClipboardFailure is not null, enteringWorkspace);
        desktopClipboardBadge.Content = badge.Label;
        desktopClipboardBadge.IsEnabled = badge.CanClick;
        desktopClipboardBadge.BorderBrush = connected && clipboardDesktopReady && !state.Options.DirectClipboardDisabled ? Accent : Line;
    }

    private static (string Label, bool CanClick) DescribeDirectClipboardBadge(bool disabled, bool desktopReady,
        bool networkReady, bool connected, bool launching, bool failed, bool openingDesktop)
    {
        if (disabled) return ("剪贴板：已关闭", true);
        if (!desktopReady) return ("剪贴板：等待桌面连接", false);
        if (connected) return ("纯文本剪贴板已就绪", false);
        if (!networkReady) return ("剪贴板：等待受控网络", false);
        if (launching) return ("剪贴板：正在连接…", false);
        return (failed ? "剪贴板：点击重试" : "连接剪贴板", !openingDesktop);
    }

    private void ResetDesktopForTaskLoad()
    {
        lastCompletedDesktopStatus = null;
        closingDesktop = false;
        autoConnectDesktop = false;
        autoSwitchedToRouteBVmId = "";
        autoSwitchingToRouteB = false;
        desktopConnectionCancellation?.Cancel();
        desktopTimer.Stop();
        consoleResizeTimer.Stop();
        consoleHost?.ReleaseGuestInputCapture();
        ReleaseDesktopWindow();
        ConsoleWindowLocator.Hide(lastConsoleWindow, state.Options.VmName, state.VmId);
    }

    private void CloseDesktopConsole()
    {
        closingDesktop = true;
        autoConnectDesktop = false;
        desktopConnectionPolicy.Suspend();
        desktopConnectionCancellation?.Cancel();
        desktopTimer.Stop();
        consoleResizeTimer.Stop();
        consoleHost?.ReleaseGuestInputCapture();
        ReleaseDesktopWindow();
        ConsoleWindowLocator.Hide(lastConsoleWindow, state.Options.VmName, state.VmId);
    }

    private async Task HidePendingConsole()
    {
        if (pendingConsole is not { } pending) return;
        pendingConsole = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            while (!timeout.IsCancellationRequested)
            {
                var window = await Task.Run(() => ConsoleWindowLocator.Find(pending.VmId, pending.Executable,
                    pending.Name, pending.Config), timeout.Token).WaitAsync(timeout.Token);
                if (window is not null) { ConsoleWindowLocator.Hide(window, pending.Name ?? "", pending.VmId); return; }
                await Task.Delay(350, timeout.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (SetupException) { }
    }

    private async Task ConnectDesktop(bool requested = false, bool renewHyperVRdp = false, bool allowEnhancedAudio = true)
    {
        if(!taskSavingEnabled||closingDesktop||shuttingDownVm||changingGpuSharing||diskExpansionActive||connectingConsole||desktopConnectionPolicy.Suspended||(!requested&&(taskFaulted||enteringWorkspace||changingAudioRedirection||handlingEnhancedDrop))||section!=7)return;
        if(consoleHost is null||string.IsNullOrEmpty(state.VmId))return;
        if (!renewHyperVRdp && hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp && hyperVRdpHost?.IsConnected == true &&
            string.Equals(hyperVRdpHost.ConnectedVmId, state.VmId, StringComparison.OrdinalIgnoreCase))
        {
            desktopConnectionPolicy.ObserveRunning();
            desktopConnectionPolicy.ObserveWindow();
            UpdateDesktopFrameGeometry();
            return;
        }
        connectingConsole=true;
        UpdateDesktopActivity();
        desktopConnectionCancellation?.Dispose();desktopConnectionCancellation=new();
        var token=desktopConnectionCancellation.Token;var connectingVm=state.VmId;
        try {
            SetDesktopConnectionStatus("正在自动连接原虚拟机桌面…");
            var o=state.Options;
            if (o.PlatformId == "hyperv" && !Machine.HasHyperVConsoleAccess)
            {
                if (desktopRestartAdminBtn is not null) desktopRestartAdminBtn.Visibility = Visibility.Visible;
                SetDesktopConnectionStatus("当前以普通权限运行且尚未生效 Hyper-V Administrators 权限，无法内置连接桌面。请点击上方「以管理员身份重启」立即恢复（或重新登录 Windows 后生效）；首次安装阶段可直接在任务栏的独立「虚拟机连接」窗口完成设置。");
                autoConnectDesktop = false;
                return;
            }
            var (executable, vmName, vmConfig) = DesktopConsoleTarget(o);
            var wantHyperVRouteB = o.PlatformId == "hyperv" &&
                HyperVRdpDisplayGeometry.ShouldUseRouteB(o.PlatformId, state.Completed.Contains("guest-ready"), explicitHyperVFallbackToA) &&
                hyperVRdpHost is not null;

            // Reuse an already healthy management backend to avoid spawning an elevated Hyper-V worker on display switches.
            var existingBackend = BoundaryRuntime.BackendFor(state);
            IVmBackend? ownedBackend = null;
            IVmBackend? backend = existingBackend;
            var fallbackFromRouteB = false;
            try
            {
                if (wantHyperVRouteB)
                {
                    // If we already hold a healthy Hyper-V backend, confirm VM is running before connecting B (zero extra UAC).
                    // If no backend is held yet, attempt Route B (localhost:2179, normal privileges, zero UAC) directly first.
                    if (backend is not null && !await backend.IsRunning(state, token))
                    {
                        desktopConnectionPolicy.ObserveStopped();
                        SetDesktopConnectionStatus(DesktopWaitingText()); if (!busy) autoConnectDesktop = false;
                        return;
                    }
                    framebufferConflictVm = "";
                    await desktopHandoffGate.WaitAsync(token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (standaloneRdpWindow is { } activeStandalone)
                        {
                            if (!await activeStandalone.CloseCleanlyAsync())
                            {
                                SetDesktopConnectionStatus("未能确认独立桌面窗口断开，已中止切换以避免会话冲突。请重试。");
                                return;
                            }
                            standaloneRdpWindow = null;
                        }
                        if (consoleHost.IsAttached) consoleHost.Detach(showOriginal: false);
                        consoleHost.Visibility = Visibility.Collapsed;

                        // A -> B: strictly close verified task-scoped VMConnect and confirm exit before connecting B.
                        var existingVmConnect = await Task.Run(() => ConsoleWindowLocator.Find(connectingVm, executable, vmName, vmConfig), token);
                        if (existingVmConnect is not null)
                        {
                            SetDesktopConnectionStatus("正在关闭原 VMConnect 窗口并确认会话释放…");
                            var closed = await ConsoleWindowLocator.CloseAndWaitExitAsync(existingVmConnect, o.VmName, TimeSpan.FromSeconds(4), token);
                            if (!closed)
                            {
                                lastConsoleWindow = existingVmConnect;
                                hyperVDesktopMode = HyperVDesktopMode.FallbackVmConnect;
                                SetDesktopConnectionStatus("未能确认原 VMConnect 窗口退出，已中止切换以避免会话冲突。请关闭原控制台后点击「重新连接桌面」重试。");
                                return;
                            }
                            ConsoleWindowLocator.Forget(connectingVm);
                        }
                        lastConsoleWindow = null;

                        // During initial daily boot (enteringWorkspace) or deliberate RDP mode switches (renewHyperVRdp),
                        // do not block RDP connect behind the ~7-11s GPU driver permission probe.
                        var deferGpuCheck = enteringWorkspace || renewHyperVRdp;
                        var displayRecovery = deferGpuCheck
                            ? "deferred"
                            : await BootTimingLog.MeasureAsync(state.Options, "desktop_gpu_login_check",
                                () => RecoverGpuLoginDisplayAsync(state, backend as HyperV, token), r => r);
                        token.ThrowIfCancellationRequested();
                        if (closingDesktop || section != 7 || state.VmId != connectingVm) return;
                        hyperVRdpHost!.View.Visibility = Visibility.Visible;
                        if (consoleIdleOverlay is not null) consoleIdleOverlay.Visibility = Visibility.Collapsed;
                        if (consoleFrame is not null) consoleFrame.Background = Brush("#0E151C");
                        hyperVDesktopMode = HyperVDesktopMode.EmbeddedRdp;
                        SetDesktopConnectionStatus("正在通过 B 路线（Basic VMRDP + SmartSizing）连接桌面…");
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
                        UpdateDesktopFrameGeometry();

                        bool connectedRdp;
                        string? routeBFailure = null;
                        var useAudioPlayback = allowEnhancedAudio && state.Options.AudioPlaybackEnabled;
                        var useAudioCapture = allowEnhancedAudio && state.Options.MicrophoneEnabled;
                        if (useAudioPlayback || useAudioCapture)
                            SetDesktopConnectionStatus("正在通过增强音频会话（VMRDP + SmartSizing）连接桌面…");
                        try
                        {
                            connectedRdp = await BootTimingLog.MeasureAsync(state.Options, "desktop_rdp_connect",
                                () => hyperVRdpHost.ConnectAsync(connectingVm, token, useAudioPlayback, useAudioCapture),
                                ok => ok ? (hyperVRdpHost.IsEnhancedAudioActive ? "connected-enhanced-audio" : (hyperVRdpHost.EnhancedFallbackOccurred ? $"connected-basic-fallback({hyperVRdpHost.EnhancedFailureDetail})" : "connected-basic")) : $"failed({hyperVRdpHost.LastDisconnectCode}:{hyperVRdpHost.LastDisconnectDesc})");
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested || closingDesktop || section != 7 || state.VmId != connectingVm)
                        {
                            await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
                            hyperVRdpHost.View.Visibility = Visibility.Collapsed;
                            hyperVDesktopMode = HyperVDesktopMode.None;
                            throw;
                        }
                        catch (Exception ex)
                        {
                            connectedRdp = false;
                            routeBFailure = Redaction.SafeError(ex);
                        }

                        if (closingDesktop || section != 7 || state.VmId != connectingVm)
                        {
                            await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
                            hyperVRdpHost.View.Visibility = Visibility.Collapsed;
                            hyperVDesktopMode = HyperVDesktopMode.None;
                            return;
                        }
                        if (connectedRdp)
                        {
                            desktopConnectionPolicy.ObserveRunning();
                            desktopConnectionPolicy.ObserveWindow();
                            var avail = GetDesktopFrameAvailableArea();
                            var layout = HyperVRdpDisplayGeometry.ComputeForSource(avail.Width, avail.Height, hyperVRdpHost.SourceWidth, hyperVRdpHost.SourceHeight);
                            SetDesktopConnectionStatus(displayRecovery switch
                            {
                                "permissions-repaired" => "已修复共享 GPU 驱动权限。若登录画面仍黑，请在「更多 → 共享 GPU」选择「修复登录黑屏」并确认重启。",
                                "missing" or "unavailable" => "桌面连接已打开。若登录画面黑屏，可在「更多 → 共享 GPU」运行修复。",
                                _ => waitingForHyperVLogin ? HyperVLoginStatus
                                    : state.SetupFinished ? DesktopConnectedStatus() : layout.StatusText
                            });
                            UpdateDesktopFrameGeometry();
                            UpdateDesktopActivity();
                            UpdateNativeClipboardControl();
                            UpdateHyperVAudioControls();
                            if (hyperVRdpHost.EnhancedFallbackOccurred)
                            {
                                var fallbackNotice = HyperVRdpConsoleHost.DescribeEnhancedAudioFallback(
                                    hyperVRdpHost.EnhancedDisconnectCode, hyperVRdpHost.EnhancedDisconnectDesc);
                                SetDesktopConnectionStatus(fallbackNotice, isSticky: true);
                                if (!changingAudioRedirection && !handlingEnhancedDrop &&
                                    (state.Options.AudioPlaybackEnabled || state.Options.MicrophoneEnabled))
                                {
                                    _ = HandleUnexpectedEnhancedAudioDropAsync(
                                        hyperVRdpHost.EnhancedDisconnectCode, hyperVRdpHost.EnhancedDisconnectDesc, reconnectBasic: false);
                                }
                            }
                            if (deferGpuCheck)
                            {
                                var targetState = state;
                                var targetVm = connectingVm;
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await Task.Delay(TimeSpan.FromSeconds(4));
                                        if (closingDesktop || shuttingDownVm) return;
                                        var deferredResult = await Dispatcher.InvokeAsync(() =>
                                            section == 7 && state.VmId == targetVm
                                                ? RecoverGpuLoginDisplayAsync(targetState, BoundaryRuntime.BackendFor(targetState) as HyperV, CancellationToken.None, quiet: true)
                                                : Task.FromResult("not-applicable")).Task.Unwrap();
                                        if (deferredResult == "permissions-repaired")
                                            await Dispatcher.InvokeAsync(() =>
                                            {
                                                if (!closingDesktop && section == 7 && state.VmId == targetVm)
                                                    SetDesktopConnectionStatus("已修复共享 GPU 驱动权限。若登录画面仍黑，请在「更多 → 共享 GPU」选择「修复登录黑屏」并确认重启。");
                                            });
                                    }
                                    catch { }
                                });
                            }
                            if (!enteringWorkspace) StartHyperVDirectClipboardSync(connectingVm);
                            return;
                        }

                        // Route B failed -> confirm B session release before falling back to Route A.
                        var released = await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(3));
                        if (!released)
                        {
                            SetDesktopConnectionStatus("B 路线连接未完成且未能确认断开，已保留可恢复状态避免与原生控制台冲突。请点击「重新连接桌面」重试。");
                            return;
                        }
                        hyperVRdpHost.View.Visibility = Visibility.Collapsed;
                        hyperVDesktopMode = HyperVDesktopMode.None;
                        fallbackFromRouteB = true;
                        SetDesktopConnectionStatus(string.IsNullOrWhiteSpace(routeBFailure)
                            ? "B 路线未能连通，正在自动回退至 A 路线原生控制台（VMConnect）…"
                            : $"B 路线未能连通（{routeBFailure}），正在自动回退至 A 路线原生控制台（VMConnect）…");
                    }
                    finally { desktopHandoffGate.Release(); }
                }

                if (backend is null)
                {
                    ownedBackend = Backends.Create(o.PlatformId);
                    backend = ownedBackend;
                    await backend.EnsureMachine(state, token);
                }
                if(!await backend.IsRunning(state,token)) {
                    desktopConnectionPolicy.ObserveStopped();
                    SetDesktopConnectionStatus(DesktopWaitingText());if(!busy)autoConnectDesktop=false;
                    return;
                }
                desktopConnectionPolicy.ObserveRunning();
                if (backend is VirtualBox && consoleHost.IsAttached != true && VirtualBox.HasFramebufferConflict(state))
                {
                    autoConnectDesktop = false;
                    framebufferConflictVm = connectingVm;
                    SetDesktopConnectionStatus("检测到 VirtualBox 显示缓冲冲突。可在顶部操作栏直接恢复画面。");
                    return;
                }
                framebufferConflictVm = "";
                if (backend is VirtualBox preparingDisplay)
                {
                    await VirtualBoxDisplayFit.Prepare(preparingDisplay, connectingVm, token);
                    await VirtualBoxDisplayFit.DisableMouseCapture(preparingDisplay, connectingVm, token);
                }
                var lookup=await Task.Run(()=>{var found=ConsoleWindowLocator.Find(connectingVm,executable,out var exists,vmName,vmConfig);return(Window:found,FrontendExists:exists);},token);
                token.ThrowIfCancellationRequested();
                var launchedFreshFrontend = false;
                if(lookup.Window is null&&!lookup.FrontendExists&&desktopConnectionPolicy.TryLaunchFrontend()) {
                    // One frontend request per explicit task continuation; never loop launches.
                    if(!await backend.IsRunning(state,token)){desktopConnectionPolicy.Suspend();return;}
                    pendingConsole = new(connectingVm, executable, vmName, vmConfig);
                    launchedFreshFrontend = true;
                    if(o.PlatformId=="virtualbox")new VmConsole().Attach(Path.GetDirectoryName(executable)!,connectingVm);
                    else {
                        var start=new ProcessStartInfo(executable){UseShellExecute=true};
                        if(o.PlatformId=="hyperv"){start.ArgumentList.Add("localhost");start.ArgumentList.Add("-G");start.ArgumentList.Add(connectingVm);}
                        else {start.ArgumentList.Add("-n");start.ArgumentList.Add(vmConfig!);}
                        Process.Start(start);
                    }
                }
                var window=lookup.Window;
                for(var i=0;window is null&&i<12;i++) {
                    await Task.Delay(500,token);
                    window=await Task.Run(()=>ConsoleWindowLocator.Find(connectingVm,executable,vmName,vmConfig),token);
                }
                if(window is null){SetDesktopConnectionStatus("正在等待原控制台窗口准备，不会重复打开。请处理虚拟机组件的首次提示。");return;}
                if (launchedFreshFrontend && o.PlatformId == "hyperv") await Task.Delay(450, token);
                if (closingDesktop) { ConsoleWindowLocator.Hide(window, o.VmName, connectingVm); pendingConsole = null; return; }
                token.ThrowIfCancellationRequested();if(section!=7||state.VmId!=connectingVm||desktopConnectionPolicy.Suspended)return;
                pendingConsole = null;
                lastConsoleWindow = window;
                if (o.PlatformId == "hyperv") hyperVDesktopMode = HyperVDesktopMode.FallbackVmConnect;
                var lastVmInfo = "";
                if (backend is VirtualBox vbox)
                {
                    lastVmInfo = await vbox.Run(token, "showvminfo", connectingVm, "--machinereadable");
                    if (!state.Completed.Contains("guest-ready") && VirtualBoxDisplayFit.ReadAdditionsRunLevel(lastVmInfo) < 2)
                        _ = await vbox.EnsureGuestAdditionsMounted(state, lastVmInfo, token);
                }
                if (hyperVRdpHost is not null) hyperVRdpHost.View.Visibility = Visibility.Collapsed;
                consoleHost.Visibility=Visibility.Visible;
                if (consoleFrame is not null) consoleFrame.Background = Brush("#0E151C");
                await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle,token);UpdateLayout();
                lastVBoxLayout = null;
                token.ThrowIfCancellationRequested();
                if (closingDesktop || section != 7 || state.VmId != connectingVm) return;
                consoleHost.ClearHyperVChromeClip();
                consoleHost.SetFittedSize(null);
                consoleHost.Attach(window.Handle);
                consoleHost.Fit(forceRedraw: true);
                desktopConnectionPolicy.ObserveWindow();
                ConsoleWindowLocator.Track(connectingVm, window);
                if (backend is VirtualBox vboxFit)
                {
                    const string framePending = "已接入原虚拟机控制台，正在等待来宾画面。可点击画面唤醒按钮或按 Shift 唤醒。";
                    SetWaitingForGuestFrame(VirtualBoxDisplayFit.ReadGuestSize(lastVmInfo) is null);
                    if (waitingForGuestFrame)
                    {
                        SetDesktopConnectionStatus(framePending);
                        try { await VirtualBoxDisplayFit.WakeBlankGuest(vboxFit, connectingVm, lastVmInfo, token); }
                        catch (SetupException) { /* Keep the attached console available for manual wake-up. */ }
                    }
                    lastVBoxLayout = await FitVirtualBoxDisplay(vboxFit, connectingVm, consoleHost, null, token);
                    if (lastVBoxLayout is { } fitted) await ApplyEmbeddedDisplayFit(consoleHost, fitted, token);
                    SetWaitingForGuestFrame(lastVBoxLayout is null);
                    if (waitingForGuestFrame) SetDesktopConnectionStatus(framePending);
                    consoleHost.Fit(forceRedraw: true);
                }
                if (!waitingForGuestFrame)
                    SetDesktopConnectionStatus(fallbackFromRouteB ? "已自动回退至 A 路线原生控制台（VMConnect）。" : DesktopConnectedStatus());
                if (backend is HyperV) await FitHyperVConsole(consoleHost);
                UpdateDesktopActivity();
                if (backend is VirtualBox) await RefreshDefaultNativeClipboard();
                else if (backend is HyperV hyperV) await RefreshHyperVClipboardSettings(hyperV);
            }
            finally
            {
                if (ownedBackend is not null) await ownedBackend.DisposeAsync();
            }
        }catch(OperationCanceledException){}
        catch(Exception ex){SetDesktopConnectionStatus(Redaction.SafeError(ex));if(consoleHost?.IsAttached!=true&&consoleHost is not null){consoleHost.Visibility=Visibility.Collapsed;if(consoleFrame is not null)consoleFrame.Background=Surface;}}
        finally{connectingConsole=false;UpdateDesktopActivity();}
    }
    private Task<VBoxDisplayLayout?> FitVirtualBoxDisplay(VirtualBox box, string vmId,
        NativeConsoleHost host, VBoxDisplayLayout? previous, CancellationToken token, bool requested = false) =>
        VirtualBoxDisplayFit.Fit(box, vmId, host.ViewportPixels,
            previous is null ? host.VisibleScrollViewport() : null, previous, token,
            adaptRatio: true, force: requested, frameAllowance: host.MeasureVirtualBoxFrameAllowance());

    private static async Task ApplyEmbeddedDisplayFit(NativeConsoleHost host, VBoxDisplayLayout layout, CancellationToken token)
    {
        var console = host.GuestWindow;
        host.SetFittedSize(VirtualBoxDisplayFit.FittedWindowSize(layout));
        await Task.Delay(175, token);
        if (host.IsAttached && host.IsVisible && host.GuestWindow == console)
            host.ClipToGuestFrame(VirtualBoxDisplayFit.ScaledGuestSize(layout));
    }

    private async Task FitConnectedConsole(bool requested = false)
    {
        if (hyperVRdpHost?.IsConnected == true && section == 7)
        {
            UpdateDesktopFrameGeometry();
            if (requested) SetDesktopConnectionStatus("已重新适配当前窗口。要调整来宾分辨率，请先进入全屏。");
            return;
        }
        var host = consoleHost;
        if (host?.IsAttached != true || host.Visibility != Visibility.Visible || section != 7)
        {
            if (requested) SetDesktopConnectionStatus("请先连接原虚拟机桌面，再适配显示区域。");
            return;
        }
        if (connectingConsole || fittingVBoxDisplay || shuttingDownVm) return;
        if (state.Options.PlatformId != "virtualbox")
        {
            host.Fit(forceRedraw: requested);
            if (requested && state.Options.PlatformId == "hyperv")
                await FitHyperVConsole(host);
            return;
        }

        var token = desktopConnectionCancellation?.Token ?? CancellationToken.None;
        var vmId = state.VmId;
        var window = host.GuestWindow;
        fittingVBoxDisplay = true;
        try
        {
            await using var box = new VirtualBox(new CommandRunner());
            if (requested) await VirtualBoxDisplayFit.Prepare(box, vmId, token);
            var previousScale = lastVBoxLayout;
            host.Fit();
            var fit = await FitVirtualBoxDisplay(box, vmId, host, previousScale, token, requested);
            if (fit?.ScaleFactor != previousScale?.ScaleFactor || requested)
                await Task.Delay(125, token); // Let the native GUI process its display-setting notification.
            if (token.IsCancellationRequested || section != 7 || state.VmId != vmId
                || host != consoleHost || host.GuestWindow != window || !host.IsAttached) return;
            lastVBoxLayout = fit;
            if (fit is { } fitted)
            {
                await ApplyEmbeddedDisplayFit(host, fitted, token);
                if (waitingForGuestFrame)
                {
                    SetWaitingForGuestFrame(false);
                    if (!taskFaulted) SetDesktopConnectionStatus(DesktopConnectedStatus());
                    UpdateDesktopActivity();
                }
            }
            host.Fit(forceRedraw: requested);
            if (requested) SetDesktopConnectionStatus(fit.HasValue
                ? $"已适配显示区域。来宾分辨率 {fit.Value.Guest.Width} × {fit.Value.Guest.Height}。"
                : "等待来宾报告画面分辨率，请在桌面显示后重试。");
        }
        catch (OperationCanceledException) { }
        catch (SetupException)
        {
            if (requested) SetDesktopConnectionStatus("VirtualBox 尚未完成画面适配，请稍后重试。");
        }
        finally { fittingVBoxDisplay = false; }
    }
    private void CancelPendingHyperVDisplayFit(bool resetViewport = false)
    {
        hyperVDisplayFit.Cancel(resetViewport);
        UpdateDesktopActivity();
    }

    private async Task FitHyperVConsole(NativeConsoleHost host)
    {
        if (lastConsoleWindow is not { } window || host.GuestWindow != window.Handle) return;
        var contentArea = host.GetVmConnectContentViewport();
        var vmId = state.VmId;
        var lifetime = desktopConnectionCancellation?.Token ?? CancellationToken.None;
        if (!hyperVDisplayFit.TryBegin(contentArea, lifetime, TimeSpan.FromSeconds(20), out var fitRequest)) return;
        var generation = fitRequest.Generation;
        var token = fitRequest.Token;
        UpdateDesktopActivity();
        try
        {
            var isStale = () => token.IsCancellationRequested || lifetime.IsCancellationRequested ||
                !hyperVDisplayFit.IsCurrent(generation) ||
                section != 7 || state.VmId != vmId || host != consoleHost ||
                !host.IsAttached || host.GuestWindow != window.Handle ||
                state.Status.Contains("暂停");

            HyperVDisplaySyncResult? synced = null;
            if (!isStale() && state.Completed.Contains("guest-ready") &&
                hyperVDisplayFit.LastSyncedViewport != contentArea &&
                BoundaryRuntime.BackendFor(state) is HyperV activeHv &&
                activeHv.HasManagementConnection)
            {
                var login = AppliedLogin();
                if (state.Options.HasUsableGuestPassword(login.VmPassword))
                {
                    try
                    {
                        synced = await activeHv.SyncGuestDisplayMode(state, login, contentArea.Width, contentArea.Height, token);
                        if (!isStale() && synced is not null)
                            hyperVDisplayFit.RecordSyncedViewport(generation, contentArea);
                    }
                    catch (OperationCanceledException) when (isStale()) { return; }
                    catch { }
                }
            }
            if (isStale()) return;

            var initialLevel = synced is { SelectedZoom: > 0 }
                ? HyperVConsoleZoom.ZoomLevelForScale(synced.SelectedZoom)
                : HyperVConsoleZoom.ChooseZoomMenuLevel(contentArea.Height);
            var applied = false;
            var chosenLevel = initialLevel;
            var stillOverflow = false;
            foreach (var level in HyperVConsoleZoom.StepDownZoomLevels(initialLevel))
            {
                if (isStale()) return;
                var clicked = await Task.Run(() => HyperVConsoleZoom.TrySelectZoomLevel(window, level, token), token)
                    .WaitAsync(token);
                if (!clicked) continue;
                applied = true;
                chosenLevel = level;
                await Task.Delay(320, token); // VMConnect can animate its own resize after selecting zoom level.
                if (isStale()) return;
                host.Fit(forceRedraw: true);
                stillOverflow = host.HasOverflowScrollbars();
                if (!stillOverflow) break;
            }
            if (!isStale())
            {
                if (!applied) host.Fit(forceRedraw: true);
                var clipped = host.ClipToLiveHyperVSurface();
                stillOverflow = host.HasOverflowScrollbars();
                if (applied && !stillOverflow)
                {
                    var zoomText = HyperVConsoleZoom.ZoomLabel(chosenLevel);
                    var modeLabel = synced is not null && !string.IsNullOrWhiteSpace(synced.After) ? $"{synced.After} @ {zoomText}" : $"缩放 {zoomText}";
                    if (!clipped)
                    {
                        SetDesktopConnectionStatus($"适配待核验（未能可靠定位来宾渲染面，未盲目裁剪，当前 {modeLabel}，可用「独立窗口查看」）。");
                    }
                    else
                    {
                        var actualSurface = host.MeasureActualGuestSurfaceRelativeToContainer();
                        var fill = NativeConsoleHost.EvaluateEdgeToEdgeFill(actualSurface, host.ViewportPixels);
                        var statusText = fill.State switch
                        {
                            NativeConsoleHost.DisplayFillState.FullFill => $"已完成 16:9 桌面铺满适配（{modeLabel}）。",
                            NativeConsoleHost.DisplayFillState.MarginsRemaining => $"已裁剪原生边框并消除滚动条，但四边尚有留边（{fill.Detail}；当前 {modeLabel}，可用「独立窗口查看」）。",
                            _ => $"适配待核验（已消除滚动条，当前 {modeLabel}，未读取到实际来宾画面四边边界，可用「独立窗口查看」）。"
                        };
                        SetDesktopConnectionStatus(statusText);
                    }
                }
                else
                    SetDesktopConnectionStatus(HyperVZoomFallbackMessage(applied));
            }
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested && hyperVDisplayFit.IsCurrent(generation) &&
                section == 7 && state.VmId == vmId && host.IsAttached && host.GuestWindow == window.Handle)
                SetDesktopConnectionStatus(HyperVZoomFallbackMessage(false));
        }
        finally
        {
            if (hyperVDisplayFit.Complete(fitRequest))
                UpdateDesktopActivity();
        }
    }

    private static bool TryParseDisplayMode(string? text, out int width, out int height)
    {
        width = 0; height = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('x', 'X');
        return parts.Length == 2 && int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height) && width > 0 && height > 0;
    }

    private static string HyperVZoomFallbackMessage(bool menuClicked) => menuClicked
        ? "Hyper-V 基本会话当前仍存在画面滚动条，请最大化窗口，或点击「独立窗口查看」。"
        : "未能调整 Hyper-V 控制台缩放。请最大化窗口、在内嵌控制台选「查看 → 缩放级别 → 75%」，或点击「独立窗口查看」。";

    private bool IsProtectionReadyForFinish() =>
        state.Protection.Boundary.Status == CheckStatus.Passed &&
        state.Protection.Exit.Status == CheckStatus.Passed &&
        state.Protection.Dns.Status == CheckStatus.Passed &&
        state.Protection.Browser.Status == CheckStatus.Passed &&
        BoundaryRuntime.BackendFor(state) is not null;

    private Task ShowStandaloneHyperVAsync() => OpenStandaloneHyperVAsync(managedByAudioToggle: false, CancellationToken.None);

    private async Task<AudioReconnectOutcome?> OpenStandaloneHyperVAsync(bool managedByAudioToggle, CancellationToken token)
    {
        if (connectingConsole || shuttingDownVm || state.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(state.VmId)) return null;
        if (!managedByAudioToggle && standaloneRdpWindow is { } currentStandalone && hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp)
        {
            await currentStandalone.ReturnToEmbeddedAsync();
            return null;
        }
        HyperVStandaloneRdpWindow? createdStandalone = null;
        var requestedAudio = state.Options.AudioPlaybackEnabled;
        var requestedMic = state.Options.MicrophoneEnabled;
        var task = state;
        var vmId = state.VmId;
        await desktopHandoffGate.WaitAsync(token);
        try
        {
            // Route B standalone window (Basic VMRDP + SmartSizing, continuous 16:9 & native fullscreen)
            if (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp ||
                (hyperVRdpHost?.IsConnected == true) ||
                HyperVRdpDisplayGeometry.ShouldUseRouteB("hyperv", state.Completed.Contains("guest-ready"), explicitHyperVFallbackToA))
            {
                desktopConnectionPolicy.Suspend();
                autoConnectDesktop = false;
                desktopFullscreenResolution.Cancel();
                CancelPendingHyperVDisplayFit(resetViewport: true);
                desktopConnectionCancellation?.Cancel();
                if (hyperVRdpHost is not null)
                {
                    if (!await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(3)))
                    {
                        SetDesktopConnectionStatus("未能确认当前内嵌桌面断开，已中止切换至独立窗口以避免会话冲突。请重试。", isSticky: true);
                        return new(false, false, 0, "embedded-disconnect-failed", CaptureActive: false);
                    }
                    hyperVRdpHost.View.Visibility = Visibility.Collapsed;
                }
                if (consoleHost?.IsAttached == true)
                {
                    consoleHost.Detach(showOriginal: false);
                    consoleHost.Visibility = Visibility.Collapsed;
                }
                if (standaloneRdpWindow is { } existing)
                {
                    if (!await existing.CloseCleanlyAsync())
                    {
                        SetDesktopConnectionStatus("未能确认旧独立桌面窗口断开，已中止重开以避免会话冲突。请重试。", isSticky: true);
                        return new(false, false, 0, "standalone-close-failed", CaptureActive: false);
                    }
                    standaloneRdpWindow = null;
                }
                if (consoleFrame is not null) consoleFrame.Background = Surface;
                hyperVDesktopMode = HyperVDesktopMode.StandaloneRdp;

                var vmName = state.Options.VmName;
                var standalone = new HyperVStandaloneRdpWindow(vmName, vmId, async () =>
                {
                    standaloneRdpWindow = null;
                    hyperVDesktopMode = HyperVDesktopMode.None;
                    explicitHyperVFallbackToA = false;
                    desktopConnectionPolicy.ResumeExplicitly();
                    autoConnectDesktop = true;
                    await ConnectDesktop(requested: true);
                }, (width, height, ct) => AdaptFullscreenGuestDisplayAsync(task, width, height, ct),
                    audioPlayback: requestedAudio,
                    audioCapture: requestedMic);
                standalone.UnexpectedEnhancedAudioDropped += (code, desc) =>
                {
                    if (closingDesktop || shuttingDownVm || !ReferenceEquals(standaloneRdpWindow, standalone)) return;
                    if (!handlingEnhancedDrop && !changingAudioRedirection)
                        _ = HandleUnexpectedEnhancedAudioDropAsync(code, desc, reconnectBasic: true, fromStandalone: true);
                };
                standalone.Closed += (_, _) =>
                {
                    if (ReferenceEquals(standaloneRdpWindow, standalone))
                    {
                        standaloneRdpWindow = null;
                        if (hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp)
                        {
                            hyperVDesktopMode = HyperVDesktopMode.None;
                            StopHyperVDirectClipboardSync();
                        }
                        SetDesktopConnectionStatus("独立桌面窗口已关闭。点击「重新连接桌面」可恢复内嵌显示。");
                        UpdateDesktopActivity();
                    }
                };
                standaloneRdpWindow = standalone;
                createdStandalone = standalone;
                standalone.Show();
                SetDesktopConnectionStatus("正在独立窗口中连接 Hyper-V 桌面…");
                UpdateDesktopActivity();
            }
            else
            {
                // Route A fallback standalone (VMConnect)
                if (lastConsoleWindow is not { } window || !ConsoleWindowLocator.IsAlive(window)) return null;
                desktopConnectionPolicy.Suspend();
                autoConnectDesktop = false;
                CancelPendingHyperVDisplayFit(resetViewport: true);
                desktopConnectionCancellation?.Cancel();
                consoleHost?.Detach(showOriginal: true);
                if (consoleHost is not null) consoleHost.Visibility = Visibility.Collapsed;
                if (consoleFrame is not null) consoleFrame.Background = Surface;
                ConsoleWindowLocator.RestoreVisible(window, foreground: true);
                SetDesktopConnectionStatus("已在独立窗口显示原 Hyper-V 桌面。选择「重新连接桌面」可返回内嵌显示。");
                UpdateDesktopActivity();
                return null;
            }
        }
        finally { desktopHandoffGate.Release(); }

        if (createdStandalone is null) return null;

        AudioReconnectOutcome connectOutcome;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            waitCts.CancelAfter(TimeSpan.FromSeconds(42));
            connectOutcome = await createdStandalone.WaitForInitialConnectAsync(waitCts.Token);
        }
        catch (OperationCanceledException)
        {
            var reason = token.IsCancellationRequested ? "standalone-connect-cancelled" : "standalone-connect-timeout";
            var released = await createdStandalone.CancelInitialConnectAndReleaseAsync(reason, TimeSpan.FromSeconds(4));
            var desc = released ? reason : $"{reason}-release-unconfirmed";
            connectOutcome = new(false, false, 0, desc, CaptureActive: !released && createdStandalone.IsCaptureActive);
        }
        catch (Exception ex)
        {
            var released = await createdStandalone.CancelInitialConnectAndReleaseAsync("standalone-connect-error", TimeSpan.FromSeconds(3));
            connectOutcome = new(false, false, 0, Redaction.SafeError(ex), CaptureActive: !released && createdStandalone.IsCaptureActive);
        }

        // Ignore any late/stale result if this standalone window was closed or replaced while connecting.
        if (!ReferenceEquals(standaloneRdpWindow, createdStandalone))
        {
            await createdStandalone.CancelInitialConnectAndReleaseAsync("standalone-window-replaced", TimeSpan.FromSeconds(2));
            return new(false, false, 0, "standalone-window-replaced", CaptureActive: false);
        }

        if (connectOutcome.Connected)
            StartHyperVDirectClipboardSync(vmId);

        if (managedByAudioToggle)
            return connectOutcome;

        var credentials = GpuCredentialsFor(task);
        using var policyCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var reconciled = await HyperVAudioToggleCoordinator.ReconcileStandaloneConnectAsync(
            requestedAudio,
            requestedMic,
            connectOutcome,
            (a, m) => ApplyHyperVAudioPolicyCoreAsync(task, credentials, a, m, policyCts.Token));
        if (!ReferenceEquals(standaloneRdpWindow, createdStandalone))
            return new(false, false, 0, "standalone-window-replaced", CaptureActive: false);
        if (requestedAudio || requestedMic || reconciled.PolicyPendingSync ||
            reconciled.FinalAudio != task.Options.AudioPlaybackEnabled ||
            reconciled.FinalMic != task.Options.MicrophoneEnabled)
        {
            PersistHyperVAudioState(task, reconciled.FinalAudio, reconciled.FinalMic, reconciled.PolicyPendingSync);
        }
        SetDesktopConnectionStatus(reconciled.StatusMessage, isSticky: reconciled.IsStickyNotice);
        createdStandalone.SetStatusNotice(reconciled.StatusMessage, isSticky: reconciled.IsStickyNotice, clearSticky: !reconciled.IsStickyNotice);
        UpdateHyperVAudioControls();
        UpdateDesktopActivity();
        return connectOutcome;
    }

    private async Task FallbackToNativeVmConnectAsync()
    {
        if (connectingConsole || shuttingDownVm || state.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(state.VmId)) return;
        await desktopHandoffGate.WaitAsync();
        try
        {
            desktopConnectionPolicy.Suspend();
            autoConnectDesktop = false;
            CancelPendingHyperVDisplayFit(resetViewport: true);
            desktopConnectionCancellation?.Cancel();

            if (standaloneRdpWindow is { } standalone)
            {
                if (!await standalone.CloseCleanlyAsync())
                {
                    SetDesktopConnectionStatus("未能确认独立桌面断开，已中止回退 VMConnect 以避免会话冲突。请稍后重试。");
                    return;
                }
                standaloneRdpWindow = null;
            }
            if (hyperVRdpHost is not null)
            {
                if (!await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(3)))
                {
                    SetDesktopConnectionStatus("未能确认当前内嵌桌面断开，已中止回退 VMConnect 以避免会话冲突。请稍后重试。");
                    return;
                }
                hyperVRdpHost.View.Visibility = Visibility.Collapsed;
            }
            StopHyperVDirectClipboardSync();
            explicitHyperVFallbackToA = true;
            if (consoleHost?.IsAttached == true)
            {
                consoleHost.Detach(showOriginal: true);
                consoleHost.Visibility = Visibility.Collapsed;
            }
            if (consoleFrame is not null) consoleFrame.Background = Surface;

            var (executable, vmName, vmConfig) = DesktopConsoleTarget(state.Options);
            var existing = await Task.Run(() => ConsoleWindowLocator.Find(state.VmId, executable, vmName, vmConfig));
            if (existing is not null)
            {
                ConsoleWindowLocator.RestoreVisible(existing, foreground: true);
                lastConsoleWindow = existing;
            }
            else
            {
                var start = new ProcessStartInfo(executable) { UseShellExecute = true };
                start.ArgumentList.Add("localhost");
                start.ArgumentList.Add("-G");
                start.ArgumentList.Add(state.VmId);
                Process.Start(start);
            }
            hyperVDesktopMode = HyperVDesktopMode.FallbackVmConnect;
            SetDesktopConnectionStatus("已串行切回 A 路线原生控制台（VMConnect）。点击「重新连接桌面」可切回 B 路线连续铺满桌面。");
            UpdateDesktopActivity();
            UpdateNativeClipboardControl();
        }
        catch (Exception ex) { SetDesktopConnectionStatus(Redaction.SafeError(ex)); }
        finally { desktopHandoffGate.Release(); }
    }

    private bool HasConnectedDesktop =>
        consoleHost?.IsAttached == true || hyperVRdpHost?.IsConnected == true ||
        (hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp && standaloneRdpWindow?.IsConnected == true);
    private bool DesktopTaskPaused => state.Status.Contains("暂停");

    internal static (string Status, string? Action) DescribeCompletedDesktop(
        bool connected, bool standalone, bool paused, bool configuredNetwork, bool gatewayActive, bool networkPassed,
        bool previouslyConnected = false)
    {
        if (standalone) return ("桌面已在独立窗口打开。", "返回内嵌桌面");
        if (paused) return (connected ? "桌面已连接 · 任务已暂停" : "任务已暂停，可以继续原任务。", "继续任务");
        if (!connected) return previouslyConnected
            ? ("桌面连接已断开。", "重新连接桌面") : ("虚拟机桌面尚未连接。", "进入桌面");
        if (!configuredNetwork) return ("桌面已连接 · 尚未配置任务网络", null);
        if (!gatewayActive) return ("桌面已连接 · 受控网络待连接", "一键连接网络");
        if (!networkPassed) return ("桌面已连接 · 门禁已激活 · 来宾网络待核验", "一键连接网络");
        return ("桌面已连接 · 门禁已激活 · 来宾网络已核验", null);
    }

    private (string Status, string? Action) CompletedDesktopPresentation() =>
        DescribeCompletedDesktop(HasConnectedDesktop, hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp &&
            standaloneRdpWindow?.IsVisible == true && standaloneRdpWindow.IsConnected, DesktopTaskPaused,
            Deployment.HasConfiguredWorkspaceNetwork(state),
            BoundaryRuntime.HasActiveGateway(state), state.NetworkPassed, desktopConnectionPolicy.WindowSeen);

    private string DesktopConnectedStatus() => waitingForHyperVLogin ? HyperVLoginStatus : state.SetupFinished
        ? CompletedDesktopPresentation().Status
        : !busy && state.Status.Contains("暂停")
            ? "已连接到虚拟机 · 任务已暂停"
            : "已连接到虚拟机";
    private const string VmOffStatus = "虚拟机已关机，可直接重新连接。";
    private string DesktopWaitingText()=>taskFaulted?latestTaskActivity:shuttingDownVm?"正在等待虚拟机正常关机…":busy?
        ((consoleHost?.IsAttached == true || hyperVRdpHost?.IsConnected == true) ? "虚拟机已连接，正在配置运行环境…" : "正在准备虚拟机与安装网络…"):
        string.IsNullOrEmpty(state.VmId) ? "当前还没有运行中的虚拟机" :
        state.Status == VmOffStatus ? VmOffStatus :
        state.Status.Contains("暂停") || desktopConnectionPolicy.Suspended ? "任务已暂停，可以继续原任务。" : "虚拟机桌面尚未连接。";
    private void SetDesktopConnectionStatus(string message, bool isSticky = false, bool clearSticky = false)
    {
        var effective = stickyDesktopNotice.Resolve(message, isSticky, clearSticky);
        if (consoleStatus is not null)
        {
            var singleLineStatus = desktopFullscreen && state.SetupFinished && !stickyDesktopNotice.HasSticky;
            consoleStatus.Text = effective;
            consoleStatus.TextWrapping = singleLineStatus ? TextWrapping.NoWrap : TextWrapping.Wrap;
            consoleStatus.TextTrimming = singleLineStatus ? TextTrimming.CharacterEllipsis : TextTrimming.None;
            consoleStatus.ToolTip = singleLineStatus || stickyDesktopNotice.HasSticky ? effective : null;
        }
        var hasDesktopSurface = consoleHost?.IsAttached == true || hyperVRdpHost?.IsConnected == true;
        if(consolePlaceholder is not null){consolePlaceholder.Text=effective;if(consoleIdleOverlay is not null)consoleIdleOverlay.Visibility=hasDesktopSurface?Visibility.Collapsed:Visibility.Visible;}
        if(idleWizardButton is not null) idleWizardButton.Visibility = string.IsNullOrEmpty(state.VmId) && !busy ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RecordTaskActivity(string message){latestTaskActivity=message;latestTaskDownload="";UpdateDesktopActivity();}
    private void RecordTaskDownload(string message){latestTaskDownload=message;UpdateDesktopActivity();}
    private bool CanPauseForDisplayRecovery => installationFinished is not null &&
        cancellation?.IsCancellationRequested == false && state.AwaitingGuestTools;

    private void UpdateDesktopActivity()
    {
        UpdateShutdownCommand(section == 7);
        if (desktopGuidePanel is not null) desktopGuidePanel.IsEnabled = !shuttingDownVm;
        var inStandaloneB = standaloneRdpWindow is not null && hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp;
        var hyperVActive = (consoleHost?.IsAttached == true || hyperVRdpHost?.IsConnected == true) && !connectingConsole && !shuttingDownVm;
        var hasTask = !string.IsNullOrEmpty(state.VmId);
        var presentation = state.SetupFinished
            ? CompletedDesktopPresentation() : default;
        if (state.SetupFinished && HasConnectedDesktop && !busy && !enteringWorkspace && !connectingConsole && !shuttingDownVm &&
            consoleStatus is not null && consoleStatus.Text == lastCompletedDesktopStatus)
            SetDesktopConnectionStatus(presentation.Status);
        lastCompletedDesktopStatus = state.SetupFinished ? presentation.Status : null;
        if (desktopReconnectMenuItem is not null)
        {
            var offerReconnect = hasTask && (state.Options.PlatformId == "hyperv" ||
                (!inStandaloneB && !HasConnectedDesktop));
            desktopReconnectMenuItem.Visibility = offerReconnect ? Visibility.Visible : Visibility.Collapsed;
            desktopReconnectMenuItem.IsEnabled = (!busy || waitingForHyperVLogin) &&
                !connectingConsole && !shuttingDownVm && !recoveringDisplay && !changingGpuSharing;
        }
        if (desktopNetworkConnectMenuItem is not null)
        {
            var canConnectNetwork = hasTask && Deployment.HasConfiguredWorkspaceNetwork(state);
            var offerNetwork = ProductProfile.IsHyperVStandalone ||
                (canConnectNetwork && !state.SetupFinished && (!BoundaryRuntime.HasActiveGateway(state) || !state.NetworkPassed));
            desktopNetworkConnectMenuItem.Visibility = offerNetwork ? Visibility.Visible : Visibility.Collapsed;
            desktopNetworkConnectMenuItem.IsEnabled = canConnectNetwork && !busy && !enteringWorkspace &&
                !shuttingDownVm && !recoveringDisplay && !changingGpuSharing;
        }
        if (desktopPauseMenuItem is not null)
            desktopPauseMenuItem.Visibility = hasTask && (!DesktopTaskPaused || busy) ? Visibility.Visible : Visibility.Collapsed;
        if (openStandaloneHyperV is not null)
        {
            openStandaloneHyperV.Visibility = state.Options.PlatformId == "hyperv" && (hyperVActive || inStandaloneB)
                ? Visibility.Visible : Visibility.Collapsed;
            openStandaloneHyperV.Content = inStandaloneB ? "返回内嵌桌面" : "在独立窗口查看 Hyper-V 桌面";
            openStandaloneHyperV.IsEnabled = hyperVActive || inStandaloneB;
        }
        if (topStandaloneHyperV is not null)
        {
            topStandaloneHyperV.Visibility = state.Options.PlatformId == "hyperv" ? Visibility.Visible : Visibility.Collapsed;
            topStandaloneHyperV.IsEnabled = hyperVActive;
        }
        if (fallbackVmConnectMenuItem is not null)
        {
            fallbackVmConnectMenuItem.Visibility = state.Options.PlatformId == "hyperv" && hasTask &&
                hyperVDesktopMode != HyperVDesktopMode.FallbackVmConnect ? Visibility.Visible : Visibility.Collapsed;
            fallbackVmConnectMenuItem.IsEnabled = ((!busy && !enteringWorkspace) || waitingForHyperVLogin) &&
                !connectingConsole && !shuttingDownVm && !changingGpuSharing;
        }
        var showOobeBanner = state.Options.PlatformId == "hyperv" && !string.IsNullOrEmpty(state.VmId) &&
            !state.Completed.Contains("guest-ready") && (busy || state.Completed.Contains("windows-started"));
        UpdateHyperVAudioControls();
        if (desktopOobeBanner is not null)
            desktopOobeBanner.Visibility = showOobeBanner ? Visibility.Visible : Visibility.Collapsed;
        if (desktopRecoverDisplay is not null)
        {
            desktopRecoverDisplay.Visibility = !ProductProfile.IsHyperVStandalone && !string.IsNullOrEmpty(framebufferConflictVm) &&
                framebufferConflictVm == state.VmId ? Visibility.Visible : Visibility.Collapsed;
            desktopRecoverDisplay.IsEnabled = !recoveringDisplay && !connectingConsole && (!busy || CanPauseForDisplayRecovery);
        }
        var hideVBoxRecovery = ProductProfile.IsHyperVStandalone;
        if (desktopRecoverDisplayMenuItem is not null)
            desktopRecoverDisplayMenuItem.Visibility = hideVBoxRecovery ? Visibility.Collapsed : Visibility.Visible;
        if (desktopForceRepairMenuItem is not null)
            desktopForceRepairMenuItem.Visibility = hideVBoxRecovery ? Visibility.Collapsed : Visibility.Visible;
        var offerMultiCoreRecovery = !hideVBoxRecovery && ShouldOfferMultiCoreBlankRecovery(
            state.Options.PlatformId, state.Options.CpuCount,
            waitingForGuestFrame && consoleHost?.IsAttached == true && !string.IsNullOrEmpty(state.VmId),
            waitingForGuestFrameSinceUtc is { } since ? DateTime.UtcNow - since : TimeSpan.Zero);
        if (desktopForceRepairBanner is not null)
            desktopForceRepairBanner.Visibility = offerMultiCoreRecovery ? Visibility.Visible : Visibility.Collapsed;
        if (desktopForceRepair is not null)
            desktopForceRepair.IsEnabled = !recoveringDisplay && !connectingConsole;
        if (offerMultiCoreRecovery && !notifiedMultiCoreBlankTimeout)
        {
            notifiedMultiCoreBlankTimeout = true;
            SetDesktopConnectionStatus("多核虚拟机持续无画面（0×0），可能发生 NEM 跨核死锁。请点击「强制关闭并恢复 1 核」。");
        }
        if (desktopManualAdsPower is not null)
        {
            desktopManualAdsPower.Visibility = state.Completed.Contains("software") && !state.Options.ManualAdsPower
                ? Visibility.Visible : Visibility.Collapsed;
            desktopManualAdsPower.IsEnabled = !busy && !recoveringDisplay;
        }
        if (desktopManualAdsGuide is not null)
        {
            desktopManualAdsGuide.Text = ManualAdsPowerReady
                ? "在虚拟机内的 AdsPower 编辑现有 Default Profile，按指引核对 No Proxy 和浏览器设置。"
                : "已选手动使用 AdsPower。请先连接并核验原任务网络，再使用 No Proxy 环境。";
            desktopManualAdsGuide.Visibility = !state.SetupFinished && state.Options.ManualAdsPower ? Visibility.Visible : Visibility.Collapsed;
        }
        var showFinish = state.Completed.Contains("software") && !state.SetupFinished && !string.IsNullOrEmpty(state.VmId);
        if (desktopConfirmAdsExit is not null)
        {
            desktopConfirmAdsExit.Visibility = showFinish && state.Options.ManualAdsPower && state.Protection.Browser.Status != CheckStatus.Passed
                ? Visibility.Visible : Visibility.Collapsed;
            desktopConfirmAdsExit.IsEnabled = !busy && !recoveringDisplay;
        }
        if (desktopFinish is not null)
        {
            desktopFinish.Visibility = showFinish ? Visibility.Visible : Visibility.Collapsed;
            desktopFinish.IsEnabled = !busy && !recoveringDisplay;
            desktopFinish.Content = IsProtectionReadyForFinish() ? "完成设置" : "去安全验真";
        }
        if (desktopFinishHint is not null)
        {
            desktopFinishHint.Visibility = Visibility.Collapsed;
            desktopFinishHint.Text = FormatCompletionHint(state, BoundaryRuntime.BackendFor(state) is not null);
        }
        if (desktopContinue is not null)
        {
            desktopContinue.IsEnabled = !busy && !recoveringDisplay;
            var hideDuplicateCta = !inStandaloneB && showFinish && desktopFinish?.Visibility == Visibility.Visible &&
                HasConnectedDesktop && !busy && !installationNetworkFailed;
            desktopContinue.Visibility = !hasTask ||
                (!busy && (state.SetupFinished ? presentation.Action is null : hideDuplicateCta))
                ? Visibility.Collapsed : Visibility.Visible;
            desktopContinue.Content = busy ? "正在处理…" :
                inStandaloneB ? "返回内嵌桌面" :
                state.SetupFinished ? (state.Status == VmOffStatus ? "启动虚拟机" : presentation.Action ?? "") :
                installationNetworkFailed ? "重连安装网络" :
                ManualAdsPowerReady ? "打开浏览器指引" :
                state.PendingActions.Any(ResumePlan.IsGuestNetworkProbe) ? "重试失败项" :
                state.Status.Contains("暂停") ? "继续进入桌面" :
                state.Options.ManualAdsPower ? "进入桌面" :
                !CanEnterDesktopWorkspace() ? "继续安装" :
                ResumePlan.CanResumeBrowser(state) ? "去安全验真" : "进入桌面";
        }
        var networkReviewAction = state.PendingActions.FirstOrDefault(a => a.Id is "resume-network" or "runtime-validation");
        var showNetworkReview = networkReviewAction is not null && !string.IsNullOrEmpty(state.VmId);
        if (desktopResumeNetworkBanner is not null)
            desktopResumeNetworkBanner.Visibility = showNetworkReview ? Visibility.Visible : Visibility.Collapsed;
        if (desktopResumeNetworkText is not null && networkReviewAction is not null)
        {
            var baseMsg = networkReviewAction.Title + "：" + string.Join(" ", networkReviewAction.Steps);
            var hostNet = NodeEndpointResolver.InspectHostNetworkContext();
            var tunAdv = HostTunAdvisory.Build(hostNet, hasConnectionTimeoutOrFailure: true);
            desktopResumeNetworkText.Text = tunAdv is not null ? baseMsg + "\n" + tunAdv.Message : baseMsg;
        }
        UpdateDesktopClipboardBadge();
        if (desktopRetryNetworkBtn is not null)
            desktopRetryNetworkBtn.IsEnabled = !busy && !recoveringDisplay;
        if (desktopReconfigureNetworkBtn is not null)
            desktopReconfigureNetworkBtn.IsEnabled = !busy && !recoveringDisplay;
        var inlineNetworkProgress = desktopFullscreen && enteringWorkspace && state.SetupFinished && busy;
        if (inlineNetworkProgress && !string.IsNullOrWhiteSpace(latestTaskActivity))
            SetDesktopConnectionStatus(latestTaskActivity);
        var showActivity = (busy && !inlineNetworkProgress) || taskFaulted;
        if(desktopActivity is not null){desktopActivity.Text=latestTaskActivity+(busy&&!string.IsNullOrEmpty(latestTaskDownload)?"\n"+latestTaskDownload:"");desktopActivity.Visibility=showActivity&&!string.IsNullOrWhiteSpace(desktopActivity.Text)?Visibility.Visible:Visibility.Collapsed;}
        if(desktopActivityProgress is not null){desktopActivityProgress.Visibility=busy&&!inlineNetworkProgress?Visibility.Visible:Visibility.Collapsed;desktopActivityProgress.IsIndeterminate=progress.IsIndeterminate;desktopActivityProgress.Value=progress.Value;}
        if (desktopDetailDrawer is not null)
        {
            var hasContext = !desktopTopBarCollapsed &&
                ((desktopOobeBanner?.Visibility == Visibility.Visible) || showNetworkReview || showActivity || offerMultiCoreRecovery);
            desktopDetailDrawer.Visibility = hasContext ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    private bool ManualAdsPowerReady => state.Options.ManualAdsPower && state.NetworkPassed &&
        BoundaryRuntime.BackendFor(state) is not null;

    private void SelectManualAdsPower()
    {
        if (busy || recoveringDisplay || !state.Completed.Contains("software")) return;
        try
        {
            using var workspaceLock = WorkspaceLock.Acquire(state);
            var saved = JsonFile.Read<SessionState>(state.Options.StatePath);
            if (saved.VmId != state.VmId || saved.Options.WorkspaceId != state.Options.WorkspaceId)
                throw new SetupException("原任务记录已变化，请重新载入原任务后再切换 AdsPower 模式。");
            saved.Options.ManualAdsPower = true;
            saved.BrowserRuntimePassed = saved.BrowserReopenPassed = saved.TranslationPassed = false;
            saved.RestartPassed = saved.OutagePassed = false;
            saved.RestartBootBefore = "";
            saved.Protection.Browser = new();
            saved.Protection.Outage = new();
            saved.PendingActions.RemoveAll(ResumePlan.IsBrowserHandoff);
            var activeNetwork = saved.NetworkPassed && BoundaryRuntime.BackendFor(saved) is not null;
            if (saved.NetworkPassed)
            {
                saved.PendingActions.Add(CustomerGuide.ManualAdsPower());
                saved.Stage = activeNetwork ? CustomerGuide.ManualAdsPowerStage : "手动使用 AdsPower：待恢复原任务网络";
            }
            saved.Save();
            state = saved;
            manualAdsPower.IsChecked = true;
            RefreshPending();
            UpdateDesktopGuide();
            RecordTaskActivity(activeNetwork ? CustomerGuide.ManualAdsPowerStage : "已保存手动使用 AdsPower。原任务联网通过后，按「检测出错问题 → 操作指引与检测网址」配置。");
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
    }

    private async Task ResumeDesktopTask()
    {
        if (Machine.HyperVStandaloneIneligibilityReason() is { } ineligibility)
        {
            Notice(ineligibility);
            return;
        }
        if (busy || enteringWorkspace) return;
        if (standaloneRdpWindow is { } activeStandalone && hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp)
        {
            await activeStandalone.ReturnToEmbeddedAsync();
            return;
        }
        if (state.SetupFinished && CanEnterDesktopWorkspace())
        {
            if (CompletedDesktopPresentation().Action is null) return;
            await EnterOriginalWorkspace(networkOnly: Deployment.HasConfiguredWorkspaceNetwork(state) &&
                (!BoundaryRuntime.HasActiveGateway(state) || !state.NetworkPassed));
            return;
        }
        if (ManualAdsPowerReady)
        {
            if (consoleHost?.IsAttached != true)
            {
                desktopConnectionPolicy.ResumeExplicitly();
                autoConnectDesktop = true;
                await ConnectDesktop(requested:true);
            }
            var handoff = CustomerGuide.ManualAdsPower();
            Notice(handoff.Title + "\n\n" + string.Join("\n", handoff.Steps));
            return;
        }
        if(string.IsNullOrEmpty(state.VmId)){Go(1);Notice("请先创建或载入一个任务，再继续连接。");return;}
        if (!CanEnterDesktopWorkspace())
        {
            Go(5);
            Notice("原虚拟机尚未写入或未核验到可启动的 Windows 系统盘。请先在「6 开始安装」点击「开始 / 继续部署」，系统盘就绪后再连接专属桌面。");
            return;
        }
        if(consent.IsChecked!=true)
        {
            if (MessageBox.Show(this,
                "继续原任务将复用当前虚拟机与磁盘、按配置检查启动状态并连接本任务专用网络通道（不会覆盖其他虚拟机）。\n\n确认安装范围并立即继续吗？",
                "继续原任务并连接", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            consent.IsChecked = true;
        }
        await StartInstall();
    }
    private async Task ReadVmDiagnostic()
    {
        if(string.IsNullOrEmpty(state.VmId)){Notice("请先载入原任务。");return;}
        try {
            var result=await VmDiagnostics.Read(state,CancellationToken.None);
            Notice($"当前状态：{result.State}\nCPU：{result.CpuCount}　内存：{result.MemoryMb} MB\n来宾工具：{(result.GuestToolsReady?"已有运行记录":"尚未就绪")}\n\n"+string.Join("\n\n",result.Actions));
        }catch(Exception ex){Notice(Redaction.SafeError(ex));}
    }
    private async Task RecoverVirtualBoxDisplay()
    {
        if (recoveringDisplay) return;
        if (connectingConsole || (busy && !CanPauseForDisplayRecovery))
        {
            Notice("当前步骤正在处理，请等它结束或先保存并暂停任务。");
            return;
        }
        var taskState = state;
        if (taskState.Options.PlatformId != "virtualbox" || string.IsNullOrEmpty(taskState.VmId) ||
            !VirtualBox.HasFramebufferConflict(taskState))
        {
            Notice("未在本任务的当前 VirtualBox 日志中检测到显示缓冲冲突，请先查看黑屏与启动诊断。");
            return;
        }
        var explanation = busy
            ? "会先保存部署进度并暂停当前的来宾工具等待，再保存虚拟机的运行状态并恢复画面。恢复后可在原进度继续部署。"
            : "会短暂暂停本任务的虚拟机，保存运行状态，等 VirtualBox 确认保存后再恢复画面。";
        if (MessageBox.Show(this, explanation + "\n\n是否继续？",
            "保存状态并恢复显示", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (connectingConsole || closingDesktop || closeAfterPause || section != 7 ||
            !ReferenceEquals(state, taskState) || (busy && !CanPauseForDisplayRecovery)) return;

        recoveringDisplay = true;
        UpdateDesktopActivity();
        var recovered = false;
        var recoveryStarted = false;
        try
        {
            if (busy && installationFinished is { } stopping)
            {
                PauseCurrentTask();
                SetDesktopConnectionStatus("正在保存部署进度并结束来宾工具等待…");
                try { await stopping.Task.WaitAsync(TimeSpan.FromSeconds(45)); }
                catch (TimeoutException)
                {
                    SetDesktopConnectionStatus("当前步骤还在收尾。等任务显示已暂停，再点“保存状态并恢复显示”。");
                    return;
                }
            }

            if (busy || closingDesktop || closeAfterPause || section != 7 || !ReferenceEquals(state, taskState)) return;
            busy = true;
            recoveryStarted = true;
            AllowEditing(false);
            desktopConnectionPolicy.Suspend();
            autoConnectDesktop = false;
            desktopConnectionCancellation?.Cancel();
            ReleaseDesktopWindow();
            lastConsoleWindow = null;
            pendingConsole = null;
            consoleHost!.Visibility = Visibility.Collapsed;
            SetDesktopConnectionStatus("正在保存原虚拟机运行状态并准备恢复画面…");
            await using var box = new VirtualBox(new CommandRunner());
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            await box.RecoverFramebufferConflict(taskState, timeout.Token);
            framebufferConflictVm = "";
            recovered = true;
        }
        catch (OperationCanceledException)
        {
            SetDesktopConnectionStatus("显示恢复等待超时。请查看虚拟机当前状态；如果显示已保存，可以继续原任务。");
        }
        catch (Exception error) { SetDesktopConnectionStatus(Redaction.SafeError(error)); }
        finally
        {
            recoveringDisplay = false;
            if (recoveryStarted)
            {
                busy = false;
                AllowEditing(true);
                CompleteCloseAfterPause();
            }
            UpdateDesktopActivity();
        }

        if (recovered && !closeAfterPause)
        {
            desktopConnectionPolicy.ResumeExplicitly();
            autoConnectDesktop = true;
            await ConnectDesktop(requested: true);
        }
    }

    private async Task ForceRepairVirtualBoxDialog()
    {
        if (state.Options.PlatformId != "virtualbox" || string.IsNullOrEmpty(state.VmId))
        {
            Notice("此一键防卡死修复入口当前用于已创建的 VirtualBox 任务虚拟机。");
            return;
        }
        if (MessageBox.Show(this,
            "仅在虚拟机画面定格、白屏/黑屏或单核满载且无法在来宾内正常关机时使用。\n\n将强制关闭本任务虚拟机（虚拟机内未保存的临时内容会丢失，但虚拟磁盘与部署进度完整保留），并自动启用 1 核防死锁兼容配置。\n\n确定立即执行吗？",
            "强制关闭无响应虚拟机并修复", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            if (busy)
            {
                PauseCurrentTask();
                for (var i = 0; busy && i < 30; i++) await Task.Delay(250);
                if (busy) { Notice("当前步骤正在收尾，请稍等几秒后再次点击。"); return; }
            }
            desktopConnectionPolicy.Suspend();
            autoConnectDesktop = false;
            desktopConnectionCancellation?.Cancel();
            ReleaseDesktopWindow();
            ConsoleWindowLocator.Hide(lastConsoleWindow, state.Options.VmName, state.VmId);
            lastConsoleWindow = null;
            await BoundaryRuntime.Replace(null, "");

            busy = true;
            AllowEditing(false);
            SetDesktopConnectionStatus("正在强制关闭无响应虚拟机并写入单核防死锁配置…");
            using var repairLock = WorkspaceLock.Acquire(state);
            var box = new VirtualBox(new CommandRunner());
            await box.ForceStopAndRepair(state, CancellationToken.None, new Progress<string>(msg =>
            {
                log.AppendText(msg + Environment.NewLine);
                banner.Text = msg;
                RecordTaskActivity(msg);
            }));
            updatingCpuRecommendation = true;
            try
            {
                cpu.Text = state.Options.CpuCount.ToString();
                memory.Text = state.Options.MemoryMb.ToString();
                useCustomVmConfig.IsChecked = state.Options.ManualCpuConfirmed;
            }
            finally { updatingCpuRecommendation = false; }
            RefreshCreationFields();
            UpdateDesktopGuide();
            SetDesktopConnectionStatus("已完成强制关机与单核防卡死修复。点击“继续原任务并连接”重新启动。");
            Notice("已安全关闭卡死的虚拟机，并启用 1 核防卡死兼容配置（原磁盘与进度保留）。\n\n现在可直接点击上方“继续原任务并连接”启动。");
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
        finally
        {
            busy = false;
            AllowEditing(true);
            UpdateDesktopActivity();
            CompleteCloseAfterPause();
        }
    }
    internal static bool ShouldOfferMultiCoreBlankRecovery(string platformId, int cpuCount, bool waitingForFrame, TimeSpan elapsed) =>
        platformId == "virtualbox" && cpuCount >= 2 && waitingForFrame && elapsed >= TimeSpan.FromSeconds(25);

    private void SetWaitingForGuestFrame(bool waiting)
    {
        waitingForGuestFrame = waiting;
        if (waiting)
        {
            waitingForGuestFrameSinceUtc ??= DateTime.UtcNow;
            return;
        }
        waitingForGuestFrameSinceUtc = null;
        notifiedMultiCoreBlankTimeout = false;
    }

    private async void ResourceDialog()
    {
        if (ProductProfile.IsHyperVStandalone)
        {
            if (desktopMaintenancePopup is not null) desktopMaintenancePopup.IsOpen = false;
            await ShowHyperVResourcesAsync();
            return;
        }
        if(busy){Notice("请先暂停并等待当前步骤结束，或使用“强制关闭无响应虚拟机并修复”。");return;}
        if(state.Options.PlatformId!="virtualbox"||string.IsNullOrEmpty(state.VmId)){Notice("此关机后调整入口当前用于本任务的 VirtualBox 虚拟机。");return;}
        var dialog = BuildResourceDialog(out _, out _, out _);
        ShowDecisionDialog(dialog);
    }

    internal Window BuildResourceDialog(out TextBox cpuInput, out TextBox memoryInput, out TextBlock nemWarningText,
        bool? hostNemOverride = null, string? hostEditionOverride = null)
    {
        var cpuField = Input(state.Options.CpuCount.ToString());
        var memField = Input(state.Options.MemoryMb.ToString());
        cpuInput = cpuField;
        memoryInput = memField;
        var keepCustom = Check("按我选择的自定义资源运行（后续启动不自动覆盖为单核防卡死配置）");
        keepCustom.IsChecked = true;
        var warningText = Text("", 12, false);
        warningText.Margin = new Thickness(0);
        nemWarningText = warningText;
        var warningBox = new Border
        {
            Name = "ResourceNemWarningBanner",
            Background = Pale, BorderBrush = Accent, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 6, 0, 8), Visibility = Visibility.Collapsed,
            Child = warningText
        };
        void RefreshNemWarning()
        {
            var warning = int.TryParse(cpuField.Text.Trim(), out var parsed)
                ? SetupOptions.MultiCoreNemWarning(state.Options.PlatformId, parsed, hostNemOverride, hostEditionOverride)
                : null;
            warningText.Text = warning ?? "";
            warningBox.Visibility = string.IsNullOrEmpty(warning) ? Visibility.Collapsed : Visibility.Visible;
        }
        cpuField.TextChanged += (_, _) => RefreshNemWarning();
        RefreshNemWarning();

        var panel = new StackPanel { Margin = new Thickness(24, 18, 24, 14) };
        panel.Children.Add(Text("先在来宾中正常关机，再应用资源修改（Hyper-V 兼容模式下推荐 1 核避免多核卡死；若勾选下方自定义选项，程序将严格保留你的配置）。若虚拟机已卡死无法关机，可点下方强制关闭并修复。", 12));
        panel.Children.Add(Field("虚拟 CPU 数量", cpuField));
        panel.Children.Add(Field("内存（MB）", memField));
        panel.Children.Add(keepCustom);
        panel.Children.Add(warningBox);

        var layout = new DockPanel();
        var dialog = new Window
        {
            Title = "调整原虚拟机资源", Owner = this,
            Width = 500, Height = 520, MinWidth = 440, MinHeight = 360,
            MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 40),
            ResizeMode = ResizeMode.CanResizeWithGrip,
            Content = layout, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ModalSurface, Foreground = Ink, FontFamily = FontFamily
        };
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { dialog.Close(); e.Handled = true; } };
        var footer = Row(
            Action("关机后应用并回读", async (_, _) =>
            {
                if (!int.TryParse(cpuField.Text, out var count) || !int.TryParse(memField.Text, out var amount))
                { Notice("请填写整数。"); return; }
                var warning = SetupOptions.MultiCoreNemWarning(state.Options.PlatformId, count, hostNemOverride, hostEditionOverride);
                if (!string.IsNullOrEmpty(warning) && MessageBox.Show(dialog,
                    warning + $"\n\n仍确定按 {count} 核写入并应用吗？",
                    "多核兼容性风险提醒", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                try
                {
                    var box = new VirtualBox(new CommandRunner());
                    await box.ChangePoweredOffResources(state, count, amount, CancellationToken.None, keepCustom.IsChecked == true);
                    updatingCpuRecommendation = true;
                    try { cpu.Text = count.ToString(); memory.Text = amount.ToString(); useCustomVmConfig.IsChecked = state.Options.ManualCpuConfirmed; }
                    finally { updatingCpuRecommendation = false; }
                    RefreshCreationFields();
                    dialog.Close();
                    Notice("已回读确认新的 CPU 和内存，原磁盘保留。回到原任务继续启动和验收。");
                }
                catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
            }, true),
            Action("卡死无法关机？强制修复", async (_, _) => { dialog.Close(); await ForceRepairVirtualBoxDialog(); }));
        footer.Margin = new Thickness(24, 6, 24, 14);
        var footerBorder = new Border
        {
            Background = ModalSurface, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footer
        };
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        layout.Children.Add(footerBorder);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return dialog;
    }
    private async Task SyncGuestCredentialsDialog()
    {
        if (string.IsNullOrEmpty(state.VmId)) { Notice("请先载入原任务。"); return; }
        if (busy)
        {
            if (!CanPauseForDisplayRecovery || installationFinished is not { } stopping)
            {
                SetDesktopConnectionStatus("当前操作正在运行。结束后可同步虚拟机账号。");
                return;
            }
            PauseCurrentTask();
            SetDesktopConnectionStatus("正在结束来宾工具等待，稍后将打开账号同步窗口…");
            try { await stopping.Task.WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (TimeoutException) { Notice("当前步骤还在收尾。等任务已暂停后，再点同步账号。"); return; }
        }
        if (busy || closingDesktop || closeAfterPause || section != 7) return;

        var original = state;
        var virtualBox = original.Options.PlatformId == "virtualbox";
        var hyperVMode = original.Options.PlatformId == "hyperv";
        var existingSavedSecret = "";
        if (hyperVMode)
        {
            var currentPwd = CurrentGuestPassword();
            if (original.Options.HasUsableGuestPassword(currentPwd)) existingSavedSecret = currentPwd;
            else if (original.Options.Remember && SecretStore.Load(original) is { } loadedSec &&
                original.Options.HasUsableGuestPassword(loadedSec.VmPassword))
                existingSavedSecret = loadedSec.VmPassword;
        }
        var userInput = Input(original.Options.UserName);
        userInput.Background = Canvas;
        var useMicrosoft = Check("使用微软账号登录 Windows");
        useMicrosoft.Foreground = Ink;
        useMicrosoft.IsChecked = original.Options.UsesMicrosoftGuestAccount;
        var microsoftAddress = Input(guestMicrosoftAddress);
        microsoftAddress.Background = Canvas;
        var microsoftField = Field("微软账号邮箱", microsoftAddress);
        microsoftField.Visibility = useMicrosoft.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        useMicrosoft.Checked += (_, _) => microsoftField.Visibility = Visibility.Visible;
        useMicrosoft.Unchecked += (_, _) => microsoftField.Visibility = Visibility.Collapsed;
        var autoLogonCheck = Check("开机自动登录虚拟机桌面（交由来宾 Windows LSA 机密保存，不写入明文注册表）");
        autoLogonCheck.Name = "GuestAutoLogonCheck";
        autoLogonCheck.Foreground = Ink;
        autoLogonCheck.IsChecked = original.Options.AutoLogonGuest;
        autoLogonCheck.Margin = new Thickness(0, 8, 0, 2);
        var autoLogonHint = Text("开启后虚拟机启动可自动进桌面；来宾 LSA 机密按 Windows 本身机制保护（来宾管理员/SYSTEM 仍可访问）。关闭时须在虚拟机在线状态下立即清除并回读确认。", 11);
        autoLogonHint.Margin = new Thickness(24, 0, 0, 6);
        var guestPassword = new PasswordBox { Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(10, 8, 10, 8),
            Background = Canvas, Foreground = Ink, BorderBrush = Line };
        var status = Text(
            hyperVMode && original.AutoLogonPendingSync
                ? (original.Options.AutoLogonGuest
                    ? "提示：开机自动登录已勾选，待下次开机连接来宾后写入 LSA 机密并回读生效。"
                    : "警告：开机自动登录撤销待同步，请保持虚拟机在线并点击保存以立即清除来宾 LSA 机密并回读确认。")
                : "", 12);
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 14) };
        panel.Children.Add(Text("使用来宾 Windows 的实际账号", 18, false));
        panel.Children.Add(Text(
            "先在虚拟机桌面登录 Windows。打开虚拟机内的终端，输入 whoami，填写反斜杠后的用户名。登录画面上的显示名称可能不同。\n\n" +
            "用微软账号登录时，勾选下方选项并填绑定邮箱及微软账号密码。同步验证要求密码。", 12));
        panel.Children.Add(Field("实际 Windows 用户名", userInput));
        if (virtualBox)
        {
            panel.Children.Add(useMicrosoft);
            panel.Children.Add(microsoftField);
        }
        var pwdHint = original.Options.Remember
            ? (!string.IsNullOrEmpty(existingSavedSecret)
                ? "本任务已开启记住资料；如仅调整自动登录勾选项，密码可留空沿用已保存密码。"
                : "本任务已开启记住资料，验证后由当前 Windows 用户加密保存。")
            : "";
        panel.Children.Add(Field("Windows 账号密码", guestPassword, pwdHint));
        if (hyperVMode)
        {
            panel.Children.Add(autoLogonCheck);
            panel.Children.Add(autoLogonHint);
        }
        panel.Children.Add(status);

        var layout = new DockPanel();
        var dialog = new Window
        {
            Title = "同步虚拟机账号密码", Owner = this,
            Width = 580, Height = hyperVMode ? 520 : 460, MinHeight = 360, MinWidth = 480,
            MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 40),
            Content = layout, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ModalSurface, Foreground = Ink, FontFamily = FontFamily, ShowInTaskbar = false
        };
        var verifying = false;
        var resumeNow = false;
        var autoLogonSummary = "";
        dialog.Closing += (_, args) => args.Cancel = verifying;
        var footer = Row();
        footer.Children.Add(Action(virtualBox ? "验证并继续部署" : "保存并继续部署", async (_, _) => await Apply(true), true));
        footer.Children.Add(Action(virtualBox ? "仅验证并保存" : "仅保存", async (_, _) => await Apply(false)));
        var back = Action("返回虚拟机", (_, _) => dialog.Close());
        back.IsCancel = true;
        footer.Children.Add(back);
        footer.Margin = new Thickness(24, 6, 24, 16);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Loaded += (_, _) => guestPassword.Focus();

        async Task Apply(bool continueTask)
        {
            if (verifying) return;
            var account = userInput.Text.Trim();
            var microsoft = virtualBox && useMicrosoft.IsChecked == true;
            var loginAddress = microsoft ? microsoftAddress.Text.Trim() : "";
            var secret = guestPassword.Password;
            var wantAutoLogon = hyperVMode && autoLogonCheck.IsChecked == true;
            if (hyperVMode && string.IsNullOrEmpty(secret) &&
                !string.IsNullOrEmpty(existingSavedSecret) &&
                account.Equals(original.Options.UserName, StringComparison.OrdinalIgnoreCase))
            {
                secret = existingSavedSecret;
            }
            if (!Regex.IsMatch(account, @"^[\p{L}\p{N}](?:[\p{L}\p{N}_.-]| [\p{L}\p{N}_.-]){0,19}$") ||
                account.Contains("..", StringComparison.Ordinal) ||
                new[] { "administrator", "guest", "defaultaccount", "system", "wdagutilityaccount" }.Contains(account.ToLowerInvariant()))
            {
                status.Text = "请填写 whoami 中反斜杠后的有效用户名（最多 20 位）。";
                return;
            }
            if (microsoft && !SetupOptions.IsMicrosoftGuestAddress(loginAddress))
            {
                status.Text = "请输入关联到来宾 Windows 的微软账号邮箱。";
                return;
            }
            if (secret.Length < (microsoft ? 1 : 10) || secret.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                status.Text = microsoft ? "请输入来宾 Windows 正在使用的微软账号密码。" : "请输入至少 10 位的 Windows 账号密码。";
                return;
            }

            var saved = false;
            verifying = true;
            footer.IsEnabled = userInput.IsEnabled = guestPassword.IsEnabled = useMicrosoft.IsEnabled = microsoftAddress.IsEnabled = autoLogonCheck.IsEnabled = false;
            status.Text = virtualBox ? "正在验证本任务的 Windows 账号…" : "正在保存账号与登录设置…";
            try
            {
                using var taskLock = WorkspaceLock.Acquire(original);
                if (File.Exists(original.Options.StatePath) &&
                    JsonFile.Read<SessionState>(original.Options.StatePath).UpdatedUtc > original.UpdatedUtc)
                    throw new SetupException("另一窗口保存了更新的任务记录，请重新载入原任务后继续。");
                var localAppData = "";
                if (virtualBox)
                {
                    await using var box = new VirtualBox(new CommandRunner());
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    localAppData = await box.VerifyGuestLogin(original, account, secret, timeout.Token, loginAddress);
                }
                var wasAutoLogon = original.Options.AutoLogonGuest;
                var wasPendingSync = original.AutoLogonPendingSync;
                var autoLogonChanged = hyperVMode && (wantAutoLogon != wasAutoLogon || wasPendingSync || !string.IsNullOrEmpty(guestPassword.Password));
                if (hyperVMode && autoLogonChanged)
                {
                    status.Text = wantAutoLogon ? "正在在线写入并回读确认来宾开机自动登录（LSA 机密）…" : "正在在线清除并回读确认来宾开机自动登录设置…";
                    var syncedNow = false;
                    var expectedResult = wantAutoLogon ? "autologon-enabled" : "autologon-disabled";
                    try
                    {
                        using var autoTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                        var activeHv = BoundaryRuntime.BackendFor(original) as HyperV;
                        HyperV? ownedHv = activeHv is null ? new HyperV() : null;
                        try
                        {
                            var hv = activeHv ?? ownedHv!;
                            if (await hv.IsRunning(original, autoTimeout.Token))
                            {
                                var applied = await hv.SetGuestAutoLogonAsync(original, new Secrets { VmPassword = secret }, wantAutoLogon, autoTimeout.Token);
                                syncedNow = string.Equals(applied, expectedResult, StringComparison.Ordinal);
                            }
                        }
                        finally
                        {
                            if (ownedHv is not null) await ownedHv.DisposeAsync();
                        }
                    }
                    catch { syncedNow = false; }

                    var decision = AutoLogonSyncGate.Decide(wasAutoLogon, wasPendingSync, wantAutoLogon, syncedNow);
                    if (decision.Outcome == AutoLogonSyncOutcome.BlockOfflineRevoke)
                    {
                        autoLogonCheck.IsChecked = wasAutoLogon;
                        status.Text = decision.Message;
                        return;
                    }
                    CommitGuestCredentials(original, account, secret, localAppData, loginAddress, virtualBox,
                        decision.FinalAutoLogonGuest, autoLogonPendingSync: decision.FinalPendingSync);
                    autoLogonSummary = decision.Message;
                }
                else
                {
                    CommitGuestCredentials(original, account, secret, localAppData, loginAddress, virtualBox,
                        wantAutoLogon, autoLogonPendingSync: original.AutoLogonPendingSync);
                }
                resumeNow = continueTask;
                saved = true;
            }
            catch (OperationCanceledException) { status.Text = "验证超时。请确认来宾 Windows 正在运行后重试。"; }
            catch (IOException) { status.Text = "任务目录被占用或保存失败。请核对权限，并确认只有一个助手在操作。"; }
            catch (Exception error) { status.Text = Redaction.SafeError(error); }
            finally
            {
                verifying = false;
                footer.IsEnabled = userInput.IsEnabled = guestPassword.IsEnabled = useMicrosoft.IsEnabled = microsoftAddress.IsEnabled = autoLogonCheck.IsEnabled = true;
            }
            if (saved) dialog.DialogResult = true;
        }

        var host = consoleHost;
        var nativeVisibility = host?.Visibility;
        host?.ReleaseGuestInputCapture();
        if (host?.IsAttached == true) host.Visibility = Visibility.Hidden;
        var accepted = false;
        try { accepted = ShowDecisionDialog(dialog) == true; }
        finally
        {
            guestPassword.Clear();
            microsoftAddress.Clear();
            if (host is not null && nativeVisibility.HasValue) host.Visibility = nativeVisibility.Value;
        }

        if (accepted)
        {
            var baseMsg = virtualBox ? "来宾账号验证并保存成功，可以继续部署。" : "已保存来宾账号，可以继续部署。";
            SetDesktopConnectionStatus(string.IsNullOrEmpty(autoLogonSummary) ? baseMsg : autoLogonSummary);
            if (resumeNow) await ResumeDesktopTask();
        }
    }

    private void CommitGuestCredentials(SessionState original, string account, string secret, string localAppData, string loginAddress, bool verified, bool? autoLogonGuest = null, bool autoLogonPendingSync = false)
    {
        var updated = JsonSerializer.Deserialize<SessionState>(JsonSerializer.Serialize(original, JsonFile.Format), JsonFile.Format)
            ?? throw new SetupException("无法读取当前任务记录。");
        var oldSetupDirectory = updated.Options.GuestSetupDirectory;
        var changedAccount = !account.Equals(updated.Options.UserName, StringComparison.OrdinalIgnoreCase);
        updated.Options.UserName = account;
        updated.Options.GuestLocalAppData = localAppData;
        updated.Options.UsesMicrosoftGuestAccount = !string.IsNullOrEmpty(loginAddress);
        if (autoLogonGuest.HasValue)
        {
            updated.Options.AutoLogonGuest = autoLogonGuest.Value;
            updated.AutoLogonPendingSync = autoLogonPendingSync;
        }
        if (changedAccount || !oldSetupDirectory.Equals(updated.Options.GuestSetupDirectory, StringComparison.OrdinalIgnoreCase))
        {
            updated.Completed.RemoveAll(step => step is "guest-ready" or "guest-files" or "software");
            updated.GuestFilesStamp = updated.GuestSettingsStamp = updated.RestartBootBefore = "";
            updated.SetupFinished = false;
            updated.Protection = new();
            updated.ClashConfigured = updated.BrowserProfileConfigured = updated.NetworkPassed = updated.OutagePassed =
                updated.BrowserRuntimePassed = updated.BrowserReopenPassed = updated.TranslationPassed = updated.RestartPassed =
                updated.ApplicationAccepted = false;
        }
        updated.PendingActions.RemoveAll(action => action.Id == "guest-auth-sync");
        updated.Status = verified ? "来宾账号验证通过，可以继续部署" : "来宾账号已保存，可以继续部署";

        var rememberCredentials = updated.Options.Remember;
        Secrets? previous = null;
        var incoming = AppliedLogin();
        incoming.VmPassword = secret;
        incoming.VmMicrosoftAddress = loginAddress;
        if (rememberCredentials)
        {
            previous = SecretStore.Load(updated);
            SecretStore.SaveMerged(updated.Options.Private, incoming, updated.Options.NetworkSource == "稍后配置", !secretsLoaded, updated.CredentialsRevision);
        }
        try { updated.Save(); }
        catch
        {
            if (rememberCredentials)
            {
                if (previous is null) SecretStore.Forget(updated);
                else SecretStore.Save(updated.Options.Private, previous, updated.CredentialsRevision);
            }
            throw;
        }

        state = updated;
        RememberAppliedSecrets(incoming);
        guestMicrosoftAddress = loginAddress;
        user.Text = account;
        guestMicrosoftPassword = updated.Options.UsesMicrosoftGuestAccount ? secret : "";
        if (updated.Options.UsesMicrosoftGuestAccount)
        {
            showPassword.IsChecked = false;
            password.Clear();
            passwordVisible.Clear();
        }
        else
        {
            password.Password = secret;
            if (showPassword.IsChecked == true) passwordVisible.Text = secret;
        }
        RefreshCreationFields();
        RefreshPending();
        UpdateDesktopGuide();
        UpdateHyperVAudioControls();
    }

    private HyperVAudioSessionSurface CurrentHyperVAudioSurface()
    {
        if (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp && hyperVRdpHost?.IsConnected == true)
            return HyperVAudioSessionSurface.EmbeddedRdp;
        if (hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp && standaloneRdpWindow is { IsVisible: true, IsConnected: true })
            return HyperVAudioSessionSurface.StandaloneRdp;
        if (hyperVDesktopMode == HyperVDesktopMode.FallbackVmConnect || consoleHost?.IsAttached == true)
            return HyperVAudioSessionSurface.NativeVmConnect;
        return HyperVAudioSessionSurface.NoRdpSession;
    }

    private void UpdateHyperVAudioControls()
    {
        var show = state.Options.PlatformId == "hyperv" && !string.IsNullOrEmpty(state.VmId);
        var baseEnabled = show && !changingAudioRedirection && !handlingEnhancedDrop && !busy && !shuttingDownVm;
        var surface = CurrentHyperVAudioSurface();
        var pendingHint = state.AudioPolicyPendingSync ? "（存在来宾策略待同步，请在虚拟机在线时点击重试）" : "";
        var unavailableHint = surface == HyperVAudioSessionSurface.NativeVmConnect
            ? "当前使用原生控制台（VMConnect），请先点击「重新连接桌面」切回内嵌或独立桌面后再开启。"
            : "请先连接内嵌或独立虚拟机桌面后，再开启声音/麦克风。";
        if (desktopAudioButton is not null)
        {
            var canToggleAudio = HyperVAudioToggleCoordinator.CanToggleOnSurface(surface, state.Options.AudioPlaybackEnabled);
            desktopAudioButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            desktopAudioButton.IsEnabled = baseEnabled && canToggleAudio;
            desktopAudioButton.Content = HyperVAudioToggleCoordinator.FormatAudioButtonLabel(surface, state.Options.AudioPlaybackEnabled);
            desktopAudioButton.ToolTip = (state.Options.AudioPlaybackEnabled
                ? "虚拟机声音外放已开启（点击关闭并清理授权；若麦克风同时关闭将自动回退基础会话）"
                : canToggleAudio
                    ? "虚拟机声音外放已关闭（点击开启并重连桌面进入增强音频会话）"
                    : unavailableHint) + pendingHint;
        }
        if (desktopMicButton is not null)
        {
            var canToggleMic = HyperVAudioToggleCoordinator.CanToggleOnSurface(surface, state.Options.MicrophoneEnabled);
            desktopMicButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            desktopMicButton.IsEnabled = baseEnabled && canToggleMic;
            desktopMicButton.Content = HyperVAudioToggleCoordinator.FormatMicrophoneButtonLabel(surface, state.Options.MicrophoneEnabled);
            desktopMicButton.ToolTip = (state.Options.MicrophoneEnabled
                ? "虚拟机麦克风语音输入已开启（点击立即断开采集会话并撤回麦克风重定向；无 RDP 会话时也可清理已保存授权）"
                : canToggleMic
                    ? "虚拟机麦克风语音输入默认关闭（点击仅按需开启并重连生效）"
                    : unavailableHint) + pendingHint;
        }
    }

    private async Task<HyperV.HyperVAudioHostStatus> ApplyHyperVAudioPolicyCoreAsync(
        SessionState target, Secrets? credentials, bool audioPlayback, bool microphone, CancellationToken token)
    {
        var activeHv = BoundaryRuntime.BackendFor(target) as HyperV;
        HyperV? ownedHv = activeHv is null ? new HyperV() : null;
        try
        {
            return await (activeHv ?? ownedHv!).SetAudioRedirectionPolicyAsync(
                target, credentials, audioPlayback, microphone, target.Options.SharedClipboardEnabled, token);
        }
        finally
        {
            if (ownedHv is not null) await ownedHv.DisposeAsync();
        }
    }

    private void PersistHyperVAudioState(SessionState target, bool audioPlayback, bool microphone, bool pendingSync)
    {
        using var taskLock = WorkspaceLock.Acquire(target);
        target.Options.AudioPlaybackEnabled = audioPlayback;
        target.Options.MicrophoneEnabled = microphone;
        target.Options.HyperVBasicConsoleConfirmed = !(audioPlayback || microphone || target.Options.SharedClipboardEnabled);
        target.AudioPolicyPendingSync = pendingSync;
        target.Save();
    }

    private async Task HandleUnexpectedEnhancedAudioDropAsync(int disconnectCode, string disconnectDesc, bool reconnectBasic = true, bool fromStandalone = false)
    {
        if (handlingEnhancedDrop || closingDesktop || shuttingDownVm || state.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(state.VmId))
            return;
        handlingEnhancedDrop = true;
        UpdateHyperVAudioControls();
        var original = state;
        try
        {
            if (fromStandalone)
            {
                if (standaloneRdpWindow is { } standalone)
                    await standalone.DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
            }
            else if (hyperVRdpHost is not null)
            {
                await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(2));
            }

            var credentials = GpuCredentialsFor(original);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            const string interimMsg = "增强音频会话已断开，正在回滚音麦策略并尝试回退基础会话…";
            SetDesktopConnectionStatus(interimMsg, isSticky: true);
            standaloneRdpWindow?.SetStatusNotice(interimMsg, isSticky: true);

            var (revertVerified, revertError) = await HyperVAudioToggleCoordinator.TryRevertPolicyAsync(
                (a, m) => ApplyHyperVAudioPolicyCoreAsync(original, credentials, a, m, timeout.Token));

            PersistHyperVAudioState(original, audioPlayback: false, microphone: false, pendingSync: !revertVerified);
            UpdateHyperVAudioControls();

            bool basicReconnected;
            if (reconnectBasic && !closingDesktop && !shuttingDownVm && state.VmId == original.VmId)
            {
                if (fromStandalone && standaloneRdpWindow is { IsVisible: true } activeStandalone)
                {
                    basicReconnected = await activeStandalone.ReconnectBasicAsync(timeout.Token);
                }
                else if (section == 7)
                {
                    await ConnectDesktop(requested: true, renewHyperVRdp: true, allowEnhancedAudio: false);
                    basicReconnected = hyperVRdpHost?.IsConnected == true;
                }
                else
                {
                    basicReconnected = false;
                }
            }
            else
            {
                basicReconnected = fromStandalone
                    ? standaloneRdpWindow?.IsConnected == true
                    : hyperVRdpHost?.IsConnected == true;
            }

            var msg = HyperVAudioToggleCoordinator.DescribeEnhancedDropRecovery(
                disconnectCode, disconnectDesc, basicReconnected, revertVerified, revertError);
            SetDesktopConnectionStatus(msg, isSticky: true);
            standaloneRdpWindow?.SetStatusNotice(msg, isSticky: true);
            UpdateHyperVAudioControls();
        }
        catch (Exception ex)
        {
            PersistHyperVAudioState(original, audioPlayback: false, microphone: false, pendingSync: true);
            var errMsg = HyperVAudioToggleCoordinator.DescribeEnhancedDropRecovery(
                disconnectCode, disconnectDesc, basicReconnected: false, revertVerified: false, revertError: Redaction.SafeError(ex));
            SetDesktopConnectionStatus(errMsg, isSticky: true);
            standaloneRdpWindow?.SetStatusNotice(errMsg, isSticky: true);
        }
        finally
        {
            handlingEnhancedDrop = false;
            UpdateHyperVAudioControls();
            UpdateDesktopActivity();
        }
    }

    private async Task ToggleHyperVAudioRedirectionAsync(bool togglePlayback)
    {
        if (changingAudioRedirection || handlingEnhancedDrop || busy || shuttingDownVm || state.Options.PlatformId != "hyperv" || string.IsNullOrEmpty(state.VmId))
            return;
        var original = state;
        var prevAudio = original.Options.AudioPlaybackEnabled;
        var prevMic = original.Options.MicrophoneEnabled;
        var wantAudio = togglePlayback ? !prevAudio : prevAudio;
        var wantMic = togglePlayback ? prevMic : !prevMic;
        var surface = CurrentHyperVAudioSurface();

        stickyDesktopNotice.Clear();
        changingAudioRedirection = true;
        UpdateHyperVAudioControls();
        SetDesktopConnectionStatus("正在更新宿主机与来宾音频策略，并准备同步桌面状态…", clearSticky: true);
        standaloneRdpWindow?.SetStatusNotice("正在更新宿主机与来宾音频策略，并准备同步桌面状态…", clearSticky: true);
        try
        {
            var credentials = GpuCredentialsFor(original);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var wasEmbedded = surface == HyperVAudioSessionSurface.EmbeddedRdp;
            var wasStandalone = surface == HyperVAudioSessionSurface.StandaloneRdp;
            var hadActiveEnhanced =
                (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp && hyperVRdpHost?.IsEnhancedAudioActive == true) ||
                (wasStandalone && (standaloneRdpWindow?.IsEnhancedAudioActive == true ||
                                   standaloneRdpWindow?.IsCaptureActive == true ||
                                   standaloneRdpWindow?.InitialConnectOutcome is null));

            async Task<bool> DisconnectActiveSessionAsync()
            {
                if ((wasEmbedded || hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp) && hyperVRdpHost is not null)
                    return await hyperVRdpHost.DisconnectAndWaitAsync(TimeSpan.FromSeconds(3));
                if (hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp && standaloneRdpWindow is { } standalone)
                {
                    var closed = await standalone.CloseCleanlyAsync();
                    if (closed)
                    {
                        standaloneRdpWindow = null;
                        hyperVDesktopMode = HyperVDesktopMode.None;
                    }
                    return closed;
                }
                return true;
            }

            async Task<AudioReconnectOutcome> ReconnectWithTargetAsync(bool targetAudio, bool targetMic)
            {
                PersistHyperVAudioState(original, targetAudio, targetMic, pendingSync: original.AudioPolicyPendingSync);
                if ((wasEmbedded || hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp) && hyperVRdpHost is not null)
                {
                    SetDesktopConnectionStatus("正在重连桌面以应用音频/麦克风设置…");
                    await ConnectDesktop(requested: true, renewHyperVRdp: true);
                    var captureActive = hyperVRdpHost.IsConnected && hyperVRdpHost.ActiveProfile?.AudioCaptureRedirectionMode == true;
                    return new(
                        Connected: hyperVRdpHost.IsConnected,
                        FallbackOccurred: hyperVRdpHost.EnhancedFallbackOccurred,
                        DisconnectCode: hyperVRdpHost.EnhancedDisconnectCode,
                        DisconnectDesc: hyperVRdpHost.EnhancedDisconnectDesc,
                        CaptureActive: captureActive);
                }
                if (wasStandalone || hyperVDesktopMode == HyperVDesktopMode.StandaloneRdp || standaloneRdpWindow is not null)
                {
                    SetDesktopConnectionStatus("正在重连独立桌面以应用音频/麦克风设置…");
                    if (standaloneRdpWindow is { } standalone && !await standalone.CloseCleanlyAsync())
                        return new(false, false, 0, "standalone-close-failed", CaptureActive: standalone.IsCaptureActive);
                    standaloneRdpWindow = null;
                    hyperVDesktopMode = HyperVDesktopMode.None;
                    var standaloneOutcome = await OpenStandaloneHyperVAsync(managedByAudioToggle: true, timeout.Token);
                    return standaloneOutcome ?? new(false, false, 0, "standalone-open-failed", CaptureActive: false);
                }
                // Never fabricate Connected=true / CaptureActive when no managed RDP session exists.
                return new(Connected: false, FallbackOccurred: false, DisconnectCode: 0, DisconnectDesc: "no-active-rdp-session", CaptureActive: false);
            }

            var outcome = await HyperVAudioToggleCoordinator.ExecuteAsync(
                prevAudio, prevMic, wantAudio, wantMic, hadActiveEnhanced, togglePlayback,
                DisconnectActiveSessionAsync,
                (a, m) => ApplyHyperVAudioPolicyCoreAsync(original, credentials, a, m, timeout.Token),
                ReconnectWithTargetAsync,
                surface);

            PersistHyperVAudioState(original, outcome.FinalAudio, outcome.FinalMic, outcome.PolicyPendingSync);
            SetDesktopConnectionStatus(outcome.StatusMessage, isSticky: outcome.IsStickyNotice);
            standaloneRdpWindow?.SetStatusNotice(outcome.StatusMessage, isSticky: outcome.IsStickyNotice, clearSticky: !outcome.IsStickyNotice);
        }
        catch (Exception ex)
        {
            var errMsg = "切换音频/麦克风失败：" + Redaction.SafeError(ex);
            SetDesktopConnectionStatus(errMsg, isSticky: true);
            standaloneRdpWindow?.SetStatusNotice(errMsg, isSticky: true);
        }
        finally
        {
            changingAudioRedirection = false;
            if (hyperVDesktopMode == HyperVDesktopMode.EmbeddedRdp && hyperVRdpHost?.IsConnected != true)
                hyperVDesktopMode = HyperVDesktopMode.None;
            UpdateHyperVAudioControls();
            UpdateDesktopActivity();
        }
    }
}
