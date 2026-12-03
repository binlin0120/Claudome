using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ClaudeSetup;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--gateway-firewall") return GatewayFirewall.Elevated(args[1]);
        if (args.Length == 2 && args[0] == "--scan-machines") { try { JsonFile.Write(args[1], VmInventory.Scan(CancellationToken.None).GetAwaiter().GetResult()); return 0; } catch { return 1; } }
        if (args.Length == 2 && args[0] == "--diagnostics") { try { using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)); JsonFile.Write(args[1], Diagnostics.Collect(timeout.Token).GetAwaiter().GetResult()); return 0; } catch { return 1; } }
#if CLAUDOME_SHARED_DRIVE_FIXTURE
        if(args.Length==2 && args[0]=="--shared-drive-product-ui-test") return SetupWindow.RunSharedDriveProductUiFixture(args[1]);
        if(args.Length==2 && args[0]=="--shared-drive-test-host") return SharedDriveLiveFixture.Run(args[1]).GetAwaiter().GetResult();
#endif
        if (args.Length > 0 && args[0] == "--self-test") return SelfTests.Run(args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "ClaudeSetup-tests")).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "--uninstall-app")
        {
            var silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
            var currentDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
            if (!silent)
            {
                var confirm = MessageBox.Show(
                    $"确定要卸载 Claudome 程序吗？\n\n程序目录：{currentDir}\n\n" +
                    "• 仅移除安装器管理的程序文件和快捷方式\n" +
                    "• 完整保留所有用户配置、任务记录、虚拟机、快照、虚拟磁盘（VHDX/AVHDX）、ISO 及旧版迁移备份",
                    "卸载 Claudome",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return 0;
            }
            try
            {
                var res = InstallationManager.ExecuteUninstall(
                    targetDirOverride: currentDir,
                    allowSelfPid: Environment.ProcessId,
                    writeWindowsRegistry: true,
                    launchDeferredSelfCleanup: true);
                if (!silent)
                    MessageBox.Show(res.Summary, "Claudome 卸载完成", MessageBoxButton.OK, MessageBoxImage.Information);
                return 0;
            }
            catch (Exception ex)
            {
                if (!silent)
                    MessageBox.Show(Redaction.SafeError(ex), "无法完成卸载", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
        }
        var migrateLegacyMode = args.Length > 0 && args[0] == "--migrate-legacy";
        var currentAppDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
        try { SelfUpdater.CleanupStaleUpdateFiles(currentAppDir, Path.GetTempPath()); } catch { }
        if (args.Length == 0 || args[0] != "--preview")
        {
            try { InstallationManager.RecordStartupClue(currentAppDir); } catch { }
        }
        var app = new Application();
        app.Exit += (_, _) => Task.Run(() => BoundaryRuntime.Replace(null, "")).GetAwaiter().GetResult();
        app.DispatcherUnhandledException += (_, e) => { MessageBox.Show(Redaction.SafeError(e.Exception), "需要处理", MessageBoxButton.OK, MessageBoxImage.Information); e.Handled = true; };
        var window = new SetupWindow(restoreTask: !migrateLegacyMode && (args.Length == 0 || args[0] != "--preview"));
        if (migrateLegacyMode)
        {
            window.Loaded += (_, _) =>
            {
                window.OpenLegacyMigrationDialog();
            };
        }
        if (args.Length > 0 && args[0] == "--preview")
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.ShowInTaskbar = false; window.ShowActivated = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -12000; window.Top = -12000;
            window.Loaded += async (_, _) =>
            {
                var directory = args.Length > 1 ? args[1] : Path.GetTempPath(); Directory.CreateDirectory(directory);
                try
                {
                    window.PreviewTheme(false);
                    foreach (var (name, route) in new[] { ("overview", -1), ("virtual-machines", -2), ("network", -3), ("downloads", -4), ("dual-protection", -5), ("storage-cleanup", -6), ("platform-choice", 0), ("create-virtual-machine", 1), ("install-windows", 2), ("install-progress", 5) })
                    {
                        if (route == -1) window.Navigate(0); else if (route == -2) window.Navigate(2); else if (route == -3) window.Navigate(3); else if (route == -4) window.Navigate(4); else if (route == -5) window.Navigate(5); else if (route == -6) window.Navigate(8); else window.Go(route);
                        await Save(name);
                    }
                    await window.VerifyCustomerFeedbackUI(directory);
                    window.PreviewTheme(false, 0.05); window.Navigate(0); await Save("overview-opacity-5");
                    window.Go(2); await Save("install-windows-opacity-5");
                    window.PreviewTheme(false, 0.90); window.Navigate(0); await Save("overview-opacity-90");
                    window.PreviewTheme(true, 0.05); window.Navigate(0); await Save("appearance-dark-opacity-5");
                    window.PreviewTheme(true); window.Navigate(0); await Save("appearance-dark");
                    async Task Save(string name)
                    {
                        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                        var bitmap = new RenderTargetBitmap((int)window.ContentRoot.ActualWidth, (int)window.ContentRoot.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window.ContentRoot);
                        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
                        using var output = File.Create(Path.Combine(directory, name + ".png")); png.Save(output);
                    }
                }
                catch (Exception ex) { File.WriteAllText(Path.Combine(directory, "preview-error.txt"), ex.ToString()); app.Shutdown(1); return; }
                window.Close(); app.Shutdown();
            };
        }
        return app.Run(window);
    }
}

public sealed partial class SetupWindow : Window
{
    private static readonly Brush Ink = Brush("#161310"), Muted = Brush("#5A5149"), Accent = Brush("#C9643B"), Pale = Brush("#FBF0E8");
    public Grid ContentRoot { get; } = new();
    private readonly string[] titles = ["检查这台电脑", "创建或载入虚拟机", "准备 Windows 镜像", "选择网络与节点", "保存本机资料", "部署与验收"];
    private readonly string[] subtitles = ["先了解可用资源，保留你已有的软件和资料。", "先扫描已有环境，或新建独立虚拟机并选择保存位置。", "使用官方镜像，已有 ISO 可以直接选择。", "已有订阅和节点可以继续用，不需要重新购买。", "资料留在这台电脑，按需传给虚拟机。", "每一步显示实际结果，中断后可以接着完成。"];
    private readonly StackPanel navigation = new(), main = new(), footer = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock title = new(), subtitle = new(), hostText = new(), hostNote = new(), banner = new();
    private readonly List<StackPanel> pages = [];
    private readonly List<Button> navigationButtons = [];
    private readonly ComboBox initialVideoLimit = Choice([]);
    private readonly TextBlock initialVideoLimitHint = Text("", 11);
    private StackPanel? initialVideoLimitField;
    private readonly ComboBox platform = Choice([]), fixedNtfsDrives = Choice([]), candidateIsos = Choice([]);
    private readonly TextBlock platformReason = new() { TextWrapping = TextWrapping.Wrap, Foreground = Muted, LineHeight = 22 };
    private readonly TextBox root = Input(), vmName = Input("Claude-Workspace"), memory = Input("4096"), cpu = Input("2"), disk = Input("80"), iso = Input(), isoUrl = Input(), isoHash = Input(), imageIndex = Input("1"), user = Input("ClaudeUser"), subscription = Input(), expectedIp = Input();
    private readonly TextBox networkText = Input("", true), passwordVisible = Input(), log = Input("", true);
    private readonly PasswordBox password = new() { FontSize = 14, Padding = new Thickness(10), Height = 42, BorderBrush = Line, Background = Surface, Foreground = Ink };
    private readonly StackPanel localGuestPasswordControls = new();
    private readonly TextBlock microsoftGuestPasswordHint = Text("此任务使用微软账号。请在「虚拟机桌面 → 同步虚拟机账号密码」更新。", 11);
    private readonly ComboBox source = Choice(["已有订阅链接", "节点链接 / 本地配置", "手动 HTTP / SOCKS5 节点", "稍后配置"]), node = Choice([]), country = Choice(RegionCatalog.All.Select(r => r.Code)), timeZone = Choice(TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id));
    private readonly ComboBox protocol = Choice(["socks5", "http", "https"]);
    private readonly TextBox server = Input(), port = Input("1080"), proxyUser = Input();
    private readonly PasswordBox adsApiKey = new() { FontSize = 14, Padding = new Thickness(10), Height = 42 };
    private readonly StackPanel pendingPanel = new();
    private Border? hyperVConsoleCard;
    private readonly PasswordBox proxyPassword = new() { FontSize = 14, Padding = new Thickness(10), Height = 42 };
    private readonly CheckBox manualAdsPower = Check("手动使用 AdsPower（无需本机 API）");
    private readonly CheckBox remember = Check("在本机加密记住必要资料（不勾选则仅本次使用）"), showPassword = Check("显示虚拟机密码"), license = Check("我已核对所选 Windows 的许可与来宾使用授权"), consent = Check("我已阅读组件许可，并确认所选虚拟机方案的安装与配置范围"), outage = Check("对本次新建来宾执行短暂的代理停止与恢复测试"), useCustomVmConfig = Check("使用我填写的自定义资源配置（不自动启用 VirtualBox 防卡死降核）");
    private readonly TextBlock cpuNemWarning = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, LineHeight = 18, Margin = new Thickness(0, 2, 0, 8), Visibility = Visibility.Collapsed };
    private Border? step2CollisionBanner;
    private TextBlock? step2CollisionText;
    private Button? step2LoadExistingBtn, step2UseSuggestedBtn;
    private Step2CollisionInfo? lastStep2Collision;
    private List<string> cachedHostVmNames = [];
    private Dictionary<string, string> cachedHostVmIdsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBlock updateStatusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Muted, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ProgressBar updateProgressBar = new() { Minimum = 0, Maximum = 100, Height = 6, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed, Foreground = Accent };
    private Border? overviewUpdateCard;
    private Button? checkUpdateButton, applyUpdateButton, localZipUpdateButton;
    private UpdateCheckResult? pendingUpdateCheck;
    private bool checkingUpdates;
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Height = 8, Margin = new Thickness(0, 12, 0, 10), Foreground = Accent };
    private readonly TextBlock progressText = new() { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar mediaProgressBar = new() { Minimum = 0, Maximum = 100, Height = 6, Margin = new Thickness(0, 6, 0, 4), Foreground = Accent, Visibility = Visibility.Collapsed };
    private readonly TextBlock mediaStatusText = new() { FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    private Button? pickRootBtn, applySuggestedRootBtn, selectIsoBtn, scanIsoBtn, adoptIsoBtn, downloadIsoBtn, pauseIsoBtn, inspectMediaBtn;
    private readonly Button previous, next;
    private int page;
    private bool busy, mediaBusy, downloadingOfficialIso, mediaInElevatedInspect, autoJumpedToDesktopThisRun, refreshingPlatforms, secretsLoaded = true, updatingCpuRecommendation;
    private string guestMicrosoftAddress = "";
    private Button? restartAdminButton;
    private string guestMicrosoftPassword = "";
    private int platformInvalidations;
    private CancellationTokenSource? cancellation, mediaCancellation;
    private TaskCompletionSource? installationFinished;
    private SessionState state = new();
    private List<ProxyNode> nodes = [];
    private string importedInput = "";

    public SetupWindow(bool restoreTask = true)
    {
        (previous, next) = BuildShell();
        root.Text = state.Options.Root; ApplyRecommendedCpuIfNotCustom();
        country.ItemsSource = RegionCatalog.All.Select(r => new ChoiceItem(r.Code, r.Label)).ToList();
        country.DisplayMemberPath = "Label"; country.SelectedValuePath = "Id";
        timeZone.ItemsSource = TimeZoneInfo.GetSystemTimeZones().Select(z => new ChoiceItem(z.Id, z.DisplayName)).ToList(); timeZone.DisplayMemberPath = "Label"; timeZone.SelectedValuePath = "Id";
        source.SelectedIndex = 3; protocol.SelectedIndex = 0;
        country.SelectionChanged += (_, _) => {
            if (updatingCpuRecommendation) return;
            if (RegionCatalog.DefaultWindowsTimeZone(country.SelectedValue?.ToString()) is { } recommendedZone)
                timeZone.SelectedValue = recommendedZone;
        };
        cpu.TextChanged += (_, _) => {
            if (!updatingCpuRecommendation && string.IsNullOrEmpty(state.VmId))
            {
                var selectedPlatform = platform.SelectedValue?.ToString() ?? "virtualbox";
                if (int.TryParse(cpu.Text.Trim(), out var parsed) && parsed != SetupOptions.RecommendedCpuCount(selectedPlatform))
                    useCustomVmConfig.IsChecked = true;
            }
            UpdateCreationCpuNemWarning();
        };
        useCustomVmConfig.Unchecked += (_, _) => ApplyRecommendedCpuIfNotCustom();
        BuildPages(); ApplyRecommendedCpuIfNotCustom(); RefreshCreationFields(); RefreshHost(); if (restoreTask) RestoreLastTask(); Navigate(0);
        platform.SelectionChanged += (_, _) => { if (!refreshingPlatforms) platformInvalidations++; };
        SourceInitialized += (_, _) => RefreshInitialVideoLimitHint();
        LocationChanged += (_, _) => RefreshInitialVideoLimitHint();
        DpiChanged += (_, _) => RefreshInitialVideoLimitHint();
        InitializeTaskSaving(restoreTask);
        if (restoreTask) Loaded += async (_, _) =>
        {
            SurfacePendingUpdateArtifacts();
            if(ProductProfile.IsHyperVStandalone)try{SharedDriveRuntime.Restore();}catch(Exception ex){banner.Text="共享磁盘恢复未完成："+Redaction.SafeError(ex);}
            if(ProductProfile.OnlineUpdatesEnabled) await UpdateChecks().StartAsync();
        };
    }
    private static SolidColorBrush Brush(string color)
    {
        var source = new PaletteColor { Value = (Color)ColorConverter.ConvertFromString(color) };
        var brush = new SolidColorBrush();
        System.Windows.Data.BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new System.Windows.Data.Binding("Value") { Source = source, Mode = System.Windows.Data.BindingMode.OneWay });
        PaletteSources.Add(brush, source);
        return brush;
    }
    private static System.Runtime.CompilerServices.ConditionalWeakTable<SolidColorBrush, PaletteColor> PaletteSources => paletteSources ??= new();
    private static System.Runtime.CompilerServices.ConditionalWeakTable<SolidColorBrush, PaletteColor>? paletteSources;
    private sealed class PaletteColor : DependencyObject
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(Color), typeof(PaletteColor));
        public Color Value { get => (Color)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    }
    private static TextBox Input(string text = "", bool multiline = false) => new() { Text = text, Padding = new Thickness(10), FontSize = 13, MinHeight = 42, BorderBrush = Line, Background = Surface, Foreground = Ink, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden };
    private static ComboBox Choice(IEnumerable<string> items) => new() { ItemsSource = items.ToList(), MinHeight = 40, Padding = new Thickness(8), FontSize = 13, Background = Surface, BorderBrush = Line, Foreground = Ink };
    private static CheckBox Check(string text) => new() { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 10, 0, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private static TextBlock Text(string text, double size = 13, bool muted = true) => new() { Text = text, FontSize = size, Foreground = muted ? Muted : Ink, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.6, Margin = new Thickness(0, 0, 0, 12) };
    private static Button Action(string label, RoutedEventHandler click, bool primary = false)
    {
        var button = new Button { Content = label, Padding = new Thickness(17, 10, 17, 10), Margin = new Thickness(0, 4, 8, 4), Background = primary ? Accent : Surface, Foreground = primary ? OnAccent : Ink, BorderBrush = primary ? Accent : Line, BorderThickness = new Thickness(1), FontSize = 13, Cursor = System.Windows.Input.Cursors.Hand };
        button.Template = RoundedButtonTemplate(); button.Click += click; return button;
    }
    private static Border Card(params UIElement[] content)
    {
        var panel = new StackPanel(); foreach (var item in content) panel.Children.Add(item);
        return new Border { Background = Surface, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(15), Padding = new Thickness(20, 18, 20, 18), Margin = new Thickness(0, 0, 5, 16), Child = panel };
    }
    private static StackPanel Field(string label, UIElement control, string? hint = null)
    {
        var box = new StackPanel { Margin = new Thickness(0, 0, 0, 14) }; box.Children.Add(Text(label, 13, false)); box.Children.Add(control);
        if (hint is not null) { var note = Text(hint, 11); note.Margin = new Thickness(0, 5, 0, 0); box.Children.Add(note); } return box;
    }
    private static StackPanel Row(params UIElement[] children) { var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 10) }; foreach (var child in children) row.Children.Add(child); return row; }
    private void BuildPages()
    {
        for (int i = 0; i < 6; i++) pages.Add(new StackPanel());
        hostText.FontSize = 15; hostText.TextWrapping = TextWrapping.Wrap; hostText.LineHeight = 22; hostText.Margin = new Thickness(0, 0, 0, 5);
        hostNote.TextWrapping = TextWrapping.Wrap; hostNote.Foreground = Muted; hostNote.FontSize = 12; hostNote.LineHeight = 18; hostNote.Margin = new Thickness(0, 0, 0, 6);
        var hostActions = Row(Action("重新检查", (_, _) => RefreshHost()), Action("载入已有安装任务", (_, _) => LoadTask()));
        hostActions.Margin = new Thickness(0, 2, 0, 2);
        if (ProductProfile.IsHyperVStandalone)
        {
            hostActions.Children.Add(Action("启用 / 核对 Hyper-V 功能", async (_, _) => await EnableHyperVHostFeatureAsync()));
            restartAdminButton = Action("以管理员身份重启", (_, _) => RestartAsAdministrator(), true);
            restartAdminButton.Name = "RestartAsAdminButton";
            restartAdminButton.Visibility = Machine.HasHyperVConsoleAccess ? Visibility.Collapsed : Visibility.Visible;
            hostActions.Children.Add(restartAdminButton);
        }
        var hostTitle = Text("当前电脑", 15, false);
        hostTitle.Margin = new Thickness(0, 0, 0, 6);
        var hostCard = Card(hostTitle, hostText, hostNote, hostActions);
        hostCard.Padding = new Thickness(18, 12, 18, 12);
        hostCard.Margin = new Thickness(0, 0, 5, 9);
        pages[0].Children.Add(hostCard);
        platform.DisplayMemberPath = "Label"; platform.SelectedValuePath = "Id";
        platform.SelectionChanged += (_, _) => { if(hyperVConsoleCard is not null) hyperVConsoleCard.Visibility = platform.SelectedValue?.ToString() == "hyperv" ? Visibility.Visible : Visibility.Collapsed; ApplyRecommendedCpuIfNotCustom(); UpdateCreationCpuNemWarning(); UpdateInitialVideoLimitVisibility(); if (platform.SelectedItem is PlatformChoice choice) { platformReason.Text = choice.Reason + "\n" + string.Join("\n", choice.Instructions); RefreshConsent(); } };
        RefreshPlatforms();
        platformReason.FontSize = 12;
        platformReason.LineHeight = 18;
        platformReason.Margin = new Thickness(0, 0, 0, 6);
        var platformField = Field("选择虚拟机方案（按这台电脑的推荐度排序）", platform);
        platformField.Margin = new Thickness(0, 0, 0, 8);
        if (platformField.Children[0] is TextBlock pfLabel) pfLabel.Margin = new Thickness(0, 0, 0, 6);
        var platformFootNote = Text("推荐度综合系统版本、架构、硬件虚拟化与已有软件；自动部署能力单独标明。Mac 在项目中另有 Fusion / Parallels / UTM 流程，此 Windows 程序不在 Mac 上运行。", 11);
        platformFootNote.LineHeight = 16;
        platformFootNote.Margin = new Thickness(0);
        var platformCard = Card(platformField, platformReason, platformFootNote);
        platformCard.Padding = new Thickness(18, 12, 18, 12);
        platformCard.Margin = new Thickness(0, 0, 5, 9);
        pages[0].Children.Add(platformCard);
        pages[0].Children.Add(Card(Text("这次会做什么", 16, false), Text("创建独立的 Windows 虚拟机，准备网络代理与 AdsPower 环境。你可以继续使用已有订阅，自行选择节点。"), Text("所有目录选择、组件许可与管理员权限均在执行前清晰提示，现有虚拟机和本机资料不会被覆盖。"), Row(Action("查看组件来源与许可", (_, _) => ShowLicenses()))));
        pages[1].Children.Add(Card(Text("已有虚拟机？", 16, false), Text("先查看当前电脑已注册的环境，再决定新建还是载入原任务。", 12), Row(Action("扫描本机已有虚拟机", async (_, _) => await ScanMachines()), Action("载入已有安装任务", (_, _) => LoadTask())), inventoryPanel));
        cpuNemWarning.Foreground = Accent;
        useCustomVmConfig.Visibility = ProductProfile.IsHyperVStandalone ? Visibility.Collapsed : Visibility.Visible;
        var cpuFieldHint = ProductProfile.IsHyperVStandalone
            ? "Hyper-V 独立版默认推荐 2 核；如需调整可在创建前直接修改。"
            : "开启虚拟化安全（Hyper-V 兼容模式）的电脑上 VirtualBox 默认推荐 1 核以彻底避免多核跨核中断死锁；若你自行修改核数或勾选下方自定义开关，程序将按你选择的配置运行，不自动启用防卡死降核。";
        fixedNtfsDrives.DisplayMemberPath = "DisplayLabel";
        fixedNtfsDrives.SelectedValuePath = "SuggestedWorkspacePath";
        applySuggestedRootBtn = Action("使用所选 NTFS 盘建议目录", (_, _) =>
        {
            if (busy || mediaBusy) { banner.Text = "Windows 镜像正在后台下载或读取中，此时不可修改任务目录。"; return; }
            if (!string.IsNullOrEmpty(state.VmId)) { Notice("原任务目录已固定。新建请使用独立任务；不会移动或覆盖现有虚拟机。"); return; }
            if (fixedNtfsDrives.SelectedValue is string suggested && !string.IsNullOrWhiteSpace(suggested)) root.Text = suggested;
        });
        var driveQuickRow = Row(applySuggestedRootBtn);
        step2CollisionText = Text("", 11.5, false);
        step2CollisionText.Margin = new Thickness(0, 0, 0, 6);
        step2LoadExistingBtn = Action("载入原环境", (_, _) => LoadStep2CollidingTask(), true);
        step2UseSuggestedBtn = Action("自动换用新名称与目录", (_, _) => ApplyStep2SuggestedTarget());
        step2CollisionBanner = new Border
        {
            Name = "Step2CollisionBanner",
            Background = Pale,
            BorderBrush = Accent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 4, 0, 10),
            Visibility = Visibility.Collapsed,
            Child = new StackPanel { Children = { step2CollisionText, Row(step2LoadExistingBtn, step2UseSuggestedBtn) } }
        };
        initialVideoLimit.ItemsSource = new[] { new ChoiceItem("0", "自动（按本窗口所在屏幕）"),
            new ChoiceItem("1920", "1920×1080"), new ChoiceItem("2560", "2560×1440"), new ChoiceItem("3840", "3840×2160") };
        initialVideoLimit.DisplayMemberPath = "Label";
        initialVideoLimit.SelectedValuePath = "Id";
        initialVideoLimit.SelectedValue = "0";
        initialVideoLimit.SelectionChanged += (_, _) => RefreshInitialVideoLimitHint();
        initialVideoLimitField = Field("来宾分辨率上限", initialVideoLimit);
        initialVideoLimitHint.Margin = new Thickness(0, 5, 0, 0);
        initialVideoLimitField.Children.Add(initialVideoLimitHint);
        root.TextChanged += (_, _) => OnStep2IdentityFieldChanged();
        vmName.TextChanged += (_, _) => OnStep2IdentityFieldChanged();
        pages[1].Children.Add(step2CollisionBanner);
        pages[1].Children.Add(Card(
            Field("数据与虚拟磁盘目录", root, "建议至少预留 95 GB；可选择本机任意固定 NTFS 盘（无需强制 C/D 盘）。大型 Windows ISO 建议存放在独立共享目录（如 D:\\Claudome-ISO），重建任务目录时无需重复下载。"),
            Field("快速选择本机可用 NTFS 分区", fixedNtfsDrives),
            Row(pickRootBtn = Action("选择文件夹", (_, _) => { if (busy || mediaBusy) { banner.Text = "Windows 镜像正在后台下载或读取中，此时不可修改任务目录。"; return; } if(!string.IsNullOrEmpty(state.VmId)){Notice("原任务目录已固定。新建请使用独立任务；不会移动或覆盖现有虚拟机。");return;}var d = new OpenFolderDialog(); if (d.ShowDialog() == true) root.Text = d.FolderName; }), driveQuickRow),
            Field("虚拟机名称", vmName, "使用英文字母、数字、短横线或下划线。"),
            Field("来宾内存（MB）", memory),
            Field("虚拟 CPU 数量", cpu, cpuFieldHint),
            useCustomVmConfig, cpuNemWarning, Field("虚拟磁盘最大容量（GB）", disk), initialVideoLimitField, creationNote));
        iso.IsReadOnly = true;
        candidateIsos.DisplayMemberPath = "DisplayLabel";
        candidateIsos.SelectedValuePath = "IsoPath";
        pages[2].Children.Add(Card(
            Text("方式一：选择本机已有或扫描到的 Windows 11 ISO", 17, false),
            Text("如本机已有官方 Windows 11 x64 ISO，可直接浏览选择，或点击扫描本机常见下载目录/NTFS 分区。", 12),
            Field("Windows 11 x64 镜像路径", iso),
            Row(selectIsoBtn = Action("选择已下载的 ISO", (_, _) => { var d = new OpenFileDialog { Filter = "Windows ISO|*.iso" }; if (d.ShowDialog() == true) { iso.Text = d.FileName; isoHash.Clear(); } }),
                scanIsoBtn = Action("扫描本机已有 ISO", (_, _) => ScanCandidateIsos())),
            Field("扫描到的本机候选 ISO", candidateIsos),
            Row(adoptIsoBtn = Action("采用所选候选 ISO", (_, _) => { if (candidateIsos.SelectedValue is string foundIso && !string.IsNullOrWhiteSpace(foundIso)) { iso.Text = foundIso; isoHash.Clear(); banner.Text = "已选中候选 ISO，请点击下方「读取镜像版本」。"; } }))));
        pauseIsoBtn = Action("暂停下载/读取", (_, _) => PauseMediaWork());
        pauseIsoBtn.IsEnabled = false;
        downloadIsoBtn = Action("从官网链接下载 ISO", async (_, _) => await DownloadIsoFromUrlAsync(), true);
        pages[2].Children.Add(Card(
            Text("方式二：粘贴微软官网下载链接，由程序自主下载", 17, false),
            Text("前往微软官网找到「下载适用于 x64 设备的 Windows 11 磁盘映像 (ISO)」→ 下拉选择「Windows 11（适用于 x64 设备的多版本 ISO）」→ 点击「立即下载」→ 语言选择「简体中文」并确认 → 对随后出现的「64 位 下载」按钮右键「复制链接地址」并粘贴到下方（下载或读取镜像期间，可先点击「下一步」配置网络节点与账号资料）。", 12),
            Field("微软官网 ISO 下载直链（HTTPS）", isoUrl, "仅接受微软官方下载域（*.microsoft.com / windowsupdate.com），支持断点续传。"),
            Field("微软官网公布的 SHA-256（可选，建议填写以严格校验）", isoHash, "填写后下载完成立即核验；留空则在下载完成后由程序自动计算并记录指纹。"),
            Row(Action("打开微软 Windows 11 官网下载页", (_, _) => OpenUrl("https://www.microsoft.com/software-download/windows11")),
                downloadIsoBtn,
                pauseIsoBtn),
            mediaProgressBar,
            mediaStatusText,
            Row(Action("改用微软媒体创建工具下载", async (_, _) => await Perform(async (o, token) => { await Engine().PrepareWindowsMedia(o, token); Notice("微软工具已打开。确认许可 → 选择 ISO 文件（不要选 U 盘）→ 保存镜像。下载完成后回到上方选择该 ISO。"); })))));
        windowsImages.DisplayMemberPath="Label";windowsImages.SelectedValuePath="Index";
        windowsImages.SelectionChanged+=(_,_)=>{license.IsChecked=false;RefreshConsent();};
        iso.TextChanged+=(_,_)=>ClearMedia();
        inspectMediaBtn = Action("读取镜像版本", async (_, _) => await InspectMedia(), true);
        pages[2].Children.Add(Card(Text("确认本次安装的系统",16,false),Text("读取将临时只读挂载 ISO，并用微软 DISM 查询系统信息，需要管理员确认；不会创建虚拟机、安装系统或修改镜像。",11),Row(inspectMediaBtn,Action("查看微软软件许可条款",(_,_)=>OpenUrl("https://www.microsoft.com/useterms"))),Field("选择实际安装版本",windowsImages),mediaDetails,license));
        ClearMedia();
        networkText.Height = 105;
        source.SelectionChanged += (_, _) =>
        {
            nodes = [];
            node.ItemsSource = null;
            importedInput = "";
            currentFinalSubscription = false;
            UpdateRouteActionsVisibility();
        };
        pages[3].Children.Add(BuildRouteActions());
        var subscriptionField = Field("已有订阅链接", subscription, "仅在本机读取，不发送到聊天或我们的服务器。");
        var configField = Field("节点链接 / Clash 配置文本", networkText);
        var importRow = Row(Action("选择本地配置", (_, _) => { var d = new OpenFileDialog { Filter = "节点配置|*.yaml;*.yml;*.json;*.txt|全部文件|*.*" }; if (d.ShowDialog() == true) { if (new FileInfo(d.FileName).Length > NetworkImport.MaximumBytes) { Notice("文件超过 8 MB。"); return; } networkText.Text = File.ReadAllText(d.FileName); source.SelectedIndex = 1; } }), Action("读取节点列表", async (_, _) => await ParseNodes()),Action("查看未导入项",(_,_)=>ShowImportIssues()));
        pages[3].Children.Add(Card(Field("你准备使用哪种网络配置？", source), Row(Action("粘贴并导入节点", (_, _) => PasteAndImportNodes())), subscriptionField, configField, importRow, Text("选择稍后配置时，先完成虚拟机与软件安装，网络、节点地区和时区会保留待配置状态。", 11)));
        var manual = new Expander { Header = "手动填写 HTTP / SOCKS5 节点", Margin = new Thickness(0, 0, 5, 16) };
        manual.Content = Card(Field("协议", protocol), Field("服务器", server), Field("端口", port), Field("账号（可选）", proxyUser), Field("密码（可选）", proxyPassword), Row(Action("采用手动节点", (_, _) => ManualNode()))); pages[3].Children.Add(manual);
        var nodeProbeNote = Text("选好节点后可点击下方按钮先行测速，自动识别真实出口国家/地区并匹配对应城市时区（全程仅经所选节点探测，不改本机代理）。", 11);
        var nodeCard = Card(
            Field("由你选择要使用的节点", node, "不会自动挑选或跨地区切换。这里选择最终出口；需要前置代理时，展开下面的链式配置。"),
            Row(Action("测速并自动识别出口地区与时区", async (_, _) => await ProbeSelectedNode(), true)),
            nodeProbeNote,
            Field("最终出口国家或地区", country, "按实际出口核对，不凭节点名称猜测。"),
            Field("节点所在城市的 Windows 时区", timeZone),
            Field("预期固定出口 IPv4（可选）", expectedIp, "独享/静态住宅 IP 可填入用于严格锁死出口；机场动态轮换节点请留空。"),
            outage);
        pages[3].Children.Add(nodeCard);
        BuildChainPage();
        void UpdateNetworkFields()
        {
            subscriptionField.Visibility = source.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            configField.Visibility = source.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            importRow.Visibility = source.SelectedIndex is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
            manual.Visibility = source.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            manual.IsExpanded = source.SelectedIndex == 2;
            nodeCard.Visibility = source.SelectedIndex == 3 ? Visibility.Collapsed : Visibility.Visible;
        }
        source.SelectionChanged += (_, _) => UpdateNetworkFields(); UpdateNetworkFields();
        passwordVisible.Visibility = Visibility.Collapsed;
        showPassword.Checked += (_, _) => { passwordVisible.Text = password.Password; passwordVisible.Visibility = Visibility.Visible; password.Visibility = Visibility.Collapsed; };
        showPassword.Unchecked += (_, _) => { password.Password = passwordVisible.Text; password.Visibility = Visibility.Visible; passwordVisible.Visibility = Visibility.Collapsed; passwordVisible.Clear(); };
        localGuestPasswordControls.Children.Add(Field("独立虚拟机密码", password, "至少 10 位。它是虚拟机的真实密码，不是主机 PIN。"));
        localGuestPasswordControls.Children.Add(passwordVisible);
        localGuestPasswordControls.Children.Add(showPassword);
        localGuestPasswordControls.Children.Add(Row(
            Action("生成独立密码", (_, _) =>
            {
                var value = "C!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)) + "a9";
                password.Password = value;
                if (showPassword.IsChecked == true) passwordVisible.Text = value;
            }),
            Action("复制账号和密码", (_, _) =>
            {
                var value = showPassword.IsChecked == true ? passwordVisible.Text : password.Password;
                if (value.Length == 0) return;
                Clipboard.SetText("虚拟机账号：" + user.Text + "\r\n虚拟机密码：" + value);
                Notice("已复制。请由你本人妥善保存，不要发到聊天或公开仓库。");
            })));
        pages[4].Children.Add(Card(Field("虚拟机 Windows 账号", user), localGuestPasswordControls, microsoftGuestPasswordHint, remember,
            Text("勾选后使用当前 Windows 用户的本机加密机制保存。换电脑不能直接复制使用；不勾选时，重开安装器需要重新填写。", 11)));
        if (ProductProfile.IsHyperVStandalone)
        {
            manualAdsPower.IsChecked = true;
            manualAdsPower.Visibility = Visibility.Collapsed;
            adsApiKey.Visibility = Visibility.Collapsed;
            pages[4].Children.Add(Card(
                Text("浏览器配置方式 · 手动模式", 14, false),
                Text("Hyper-V 专线版新建任务直接使用手动浏览器模式，无需开启 AdsPower 本地 API 或填写 API Key。安装完成后在专属桌面按 3 步指引核对即可。", 11.5)));
        }
        else
        {
            pages[4].Children.Add(Card(manualAdsPower, Field("AdsPower API Key（自动配置时选填）", adsApiKey, "手动使用时无须开启 API 或填写密钥。自动配置时，如果接口要求密钥，可从 AdsPower 的 API 页面复制到这里。")));
        }
        log.IsReadOnly = true; log.Height = 175;
        pages[5].Children.Add(Card(Text("准备好后开始", 16, false), Text("安装流程：核验资源 → 安装虚拟机组件 → 安装 Windows → 配置所选网络 → 安装 AdsPower → 回读结果。遇到需要本人操作的步骤会暂停提示。"), consent, Row(Action("仅下载并核验资源", async (_, _) => await Perform(async (o, token) => await Engine().DownloadResources(o, token))), Action("开始 / 继续部署", async (_, _) => await StartInstall(), true), Action("暂停", (_, _) => { cancellation?.Cancel(); banner.Text = "已请求暂停；进行中的系统安装或来宾配置步骤会先结束。"; })), progress, progressText, log));
        pages[5].Children.Add(BuildValidationCard());
        pages[5].Children.Add(pendingPanel);
        hyperVConsoleCard = Card(Text("Hyper-V 共享剪贴板与安全边界", 15, false), Text("默认自动开启 Hyper-V 仅剪贴板增强会话（支持宿主机与桌面无缝 Ctrl+C / Ctrl+V 复制粘贴），同时来宾策略保持禁用磁盘、USB、音频与设备重定向。如曾手动关闭并切换为基本会话，可在所有受保护环境正常关机后恢复主机增强会话原值。", 11), Row(Action("恢复主机增强会话设置", async (_, _) => {
            if (busy || state.Options.PlatformId != "hyperv") { Notice("请先载入原来的 Hyper-V 任务。"); return; }
            if (MessageBox.Show(this, "恢复主机增强会话设置会结束本任务的基本会话保护。请先正常关闭虚拟机。是否继续？", "恢复主机设置", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await Perform(async (_, token) => await Engine().RestoreHyperVConsole(state, token));
        })));
        hyperVConsoleCard.Visibility = platform.SelectedValue?.ToString() == "hyperv" ? Visibility.Visible : Visibility.Collapsed;
        pages[5].Children.Add(hyperVConsoleCard);
        pages[5].Children.Add(Card(Text("完成后的检查", 16, false), Text("环境安装完成后，在 AdsPower 专用窗口先打开指定检测页，确认网络、DNS、WebRTC 和时区，再登录 Claude。安装成功不会被写成账号或浏览器已经验收。"), Row(Action("进入虚拟机桌面",(_,_)=>Navigate(7)), Action("打开任务目录", (_, _) => { try { Paths.ValidateRoot(root.Text); if (Directory.Exists(root.Text)) Process.Start(new ProcessStartInfo(root.Text) { UseShellExecute = true }); } catch (Exception ex) { Notice(Redaction.SafeError(ex)); } }), Action("查看本机验收报告", (_, _) => ShowReport()))));
        pages[5].Children.Add(Card(Text("恢复选项", 16, false), Text("仅撤回本工具在这台来宾中设置的 Clash 服务配置和网络规则，并恢复记录的防火墙默认值；已有虚拟磁盘和浏览器数据保留。同时关闭外层通道，虚拟机保留断网状态。", 11), Row(Action("撤回来宾网络配置", async (_, _) =>
        {
            if (busy) return;
            if (Path.GetFullPath(root.Text) != Path.GetFullPath(state.Options.Root) || user.Text != state.Options.UserName) { Notice("请先载入要撤回的原任务，保持任务目录与账号一致。"); return; }
            if (MessageBox.Show(this, "将停止本工具的来宾代理、移除本工具的网络规则，并恢复此前记录的防火墙默认值。来宾防火墙会恢复原值，外层通道同时关闭；再次使用前需要重新配置。继续吗？", "撤回来宾网络配置", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await Perform(async (_, token) => await Engine().RollbackNetwork(state, AppliedLogin(), token), useSavedOptions: true);
        }))));
    }
    public void Go(int index)
    {
        CloseInlineModal();
        page = index; MarkSection(1);
        ApplySectionSurfaceMode(1);
        SetDesktopSidebar(false);
        title.Text = "准备你的专属环境"; subtitle.Text = titles[index] + " · " + subtitles[index];
        main.Children.Clear(); main.Children.Add(pages[index]); shellContentScroll?.ScrollToTop();
        steps.Visibility = Visibility.Visible; steps.Children.Clear(); footer.Visibility = Visibility.Visible;
        var labels = new[] { "电脑检查", "虚拟机与位置", "Windows 镜像", "网络节点", "本机资料", "开始安装" };
        for (int i = 0; i < labels.Length; i++)
        {
            var target = i; var button = Action((i + 1) + "  " + labels[i], (_, _) => { if (!busy) TryGoWizardPage(target); });
            button.FontSize = 11; button.Padding = new Thickness(10, 8, 10, 8); button.BorderThickness = new Thickness(0);
            button.Background = i == index ? Accent : Surface; button.Foreground = i == index ? OnAccent : Muted;
            steps.Children.Add(button);
        }
        previous.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible; next.Visibility = index == 5 ? Visibility.Collapsed : Visibility.Visible;
        banner.Text = mediaBusy ? "⬇ 后台正在准备 Windows 镜像 · 可先点「下一步」配置网络节点与账号" : "准备到哪一步，下次就从哪里继续。";
        if (index == 1) RefreshStep2CollisionBanner(queryHostVms: false);
    }

    private void OnStep2IdentityFieldChanged()
    {
        if (string.IsNullOrEmpty(state.VmId))
        {
            if (consent.IsChecked == true && !ConsentScopePolicy.CanRestoreChangesConsent(state, root.Text, vmName.Text))
                consent.IsChecked = false;
            if (page == 1) RefreshStep2CollisionBanner(queryHostVms: false);
        }
    }

    private WizardStepSnapshot CaptureWizardStepSnapshot()
    {
        var selectedPlatform = platform.SelectedValue?.ToString() ?? (ProductProfile.IsHyperVStandalone ? "hyperv" : "virtualbox");
        var hostBlocker = ProductProfile.IsHyperVStandalone ? (Machine.HyperVStandaloneIneligibilityReason() ?? "") : "";
        var hostEligible = string.IsNullOrEmpty(hostBlocker);
        if (hostEligible && platform.SelectedItem is PlatformChoice pc && (!pc.Compatible || !pc.Automatic))
        {
            hostEligible = false;
            hostBlocker = pc.Name + "：" + pc.Reason;
        }
        _ = int.TryParse(memory.Text.Trim(), out var memVal);
        _ = int.TryParse(cpu.Text.Trim(), out var cpuVal);
        _ = int.TryParse(disk.Text.Trim(), out var diskVal);
        var selectedImg = windowsImages.SelectedItem as WindowsImageChoice;
        var isoPathVal = iso.Text.Trim();
        var mediaMatches = selectedMedia is not null &&
            !string.IsNullOrWhiteSpace(isoPathVal) &&
            selectedImg is not null &&
            string.Equals(selectedMedia.Sha256, isoHash.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        var officialDlActive = downloadingOfficialIso && mediaCancellation is { IsCancellationRequested: false };
        var netSource = source.SelectedItem?.ToString() ?? "稍后配置";
        var chainOn = source.SelectedIndex != 3 && (chain.IsChecked == true || (node.SelectedItem as ProxyNode)?.Upstream is not null);
        var hasUpstream = (upstreamNode.SelectedItem as ProxyNode) is not null || (node.SelectedItem as ProxyNode)?.Upstream is not null;
        var pwd = CurrentGuestPassword();
        var hasUsablePwd = state.Options.HasUsableGuestPassword(pwd);
        return new WizardStepSnapshot(
            HostEligible: hostEligible,
            HostBlockerReason: hostBlocker,
            HasCreatedVm: !string.IsNullOrEmpty(state.VmId),
            CurrentWorkspaceId: state.Options.WorkspaceId,
            CurrentVmId: state.VmId,
            Root: root.Text.Trim(),
            VmName: vmName.Text.Trim(),
            MemoryMb: memVal,
            CpuCount: cpuVal,
            DiskGb: diskVal,
            PlatformId: selectedPlatform,
            IsoPath: isoPathVal,
            IsoSha256: isoHash.Text.Trim(),
            MediaLoadedAndMatchesIso: mediaMatches,
            SelectedImageBlocked: selectedImg?.IsHomeChinaBlocked == true,
            WindowsLicenseChecked: license.IsChecked == true,
            IsOfficialIsoDownloadActive: officialDlActive,
            NetworkSource: netSource,
            HasSelectedNode: node.SelectedItem is ProxyNode,
            ChainEnabled: chainOn,
            HasSelectedUpstreamNode: hasUpstream,
            Country: country.SelectedValue?.ToString() ?? "",
            TimeZoneId: timeZone.SelectedValue?.ToString() ?? "",
            UserName: user.Text.Trim(),
            HasUsablePassword: hasUsablePwd,
            UsesMicrosoftGuestAccount: state.Options.UsesMicrosoftGuestAccount,
            AcceptChangesChecked: consent.IsChecked == true,
            RememberLoadedSecretsWithoutPasswordInput: !string.IsNullOrEmpty(state.VmId) && state.Options.Remember && !secretsLoaded,
            ExistingVmNames: cachedHostVmNames,
            ExistingVmIdsByName: cachedHostVmIdsByName);
    }

    private void RefreshStep2CollisionBanner(bool queryHostVms)
    {
        if (step2CollisionBanner is null || step2CollisionText is null) return;
        if (queryHostVms && string.IsNullOrEmpty(state.VmId) && ProductProfile.IsHyperVStandalone)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idsByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var v in VmInventory.ListHyperVReadOnly())
                {
                    if (string.IsNullOrWhiteSpace(v.Name)) continue;
                    names.Add(v.Name);
                    if (!string.IsNullOrWhiteSpace(v.Id)) idsByName[v.Name] = v.Id;
                }
            }
            catch { }
            // Non-elevated users may not have WMI Hyper-V query access; supplement read-only from known local task states (zero UAC).
            var knownStateFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(ProductProfile.DefaultWorkspaceRoot, "setup-state.json")
            };
            try
            {
                var prefPath = Path.Combine(ProductProfile.AppDataDirectory, "preferences.json");
                if (File.Exists(prefPath))
                {
                    using var pdoc = JsonDocument.Parse(File.ReadAllText(prefPath));
                    if (pdoc.RootElement.TryGetProperty("StatePath", out var sp) && sp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sp.GetString()))
                        knownStateFiles.Add(sp.GetString()!);
                }
            }
            catch { }
            foreach (var sf in knownStateFiles)
            {
                if (!File.Exists(sf)) continue;
                try
                {
                    var st = JsonFile.Read<SessionState>(sf);
                    if (!string.IsNullOrWhiteSpace(st.VmId) &&
                        !string.Equals(st.Options.WorkspaceId, state.Options.WorkspaceId, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(st.Options.VmName))
                    {
                        names.Add(st.Options.VmName);
                        idsByName[st.Options.VmName] = st.VmId;
                    }
                }
                catch { }
            }
            cachedHostVmNames = [.. names];
            cachedHostVmIdsByName = idsByName;
        }
        var col = WizardStepValidator.InspectStep2Collision(
            root.Text.Trim(), vmName.Text.Trim(), !string.IsNullOrEmpty(state.VmId),
            state.Options.WorkspaceId, state.VmId, cachedHostVmNames, cachedHostVmIdsByName);
        lastStep2Collision = col;
        if (col is null)
        {
            step2CollisionBanner.Visibility = Visibility.Collapsed;
            return;
        }
        step2CollisionText.Text = col.Message;
        if (step2LoadExistingBtn is not null)
            step2LoadExistingBtn.Visibility = !string.IsNullOrWhiteSpace(col.ExistingStatePath) ? Visibility.Visible : Visibility.Collapsed;
        if (step2UseSuggestedBtn is not null)
            step2UseSuggestedBtn.Content = col.Kind == Step2CollisionKind.NonEmptyDirectory
                ? $"使用建议空目录 ({System.IO.Path.GetFileName(col.SuggestedRoot)})"
                : $"换用新名称与目录 ({col.SuggestedVmName})";
        step2CollisionBanner.Visibility = Visibility.Visible;
    }

    private void LoadStep2CollidingTask()
    {
        if (lastStep2Collision?.ExistingStatePath is not { Length: > 0 } statePath || !File.Exists(statePath))
        {
            LoadTask();
            return;
        }
        try
        {
            var loaded = JsonFile.Read<SessionState>(statePath);
            if (string.IsNullOrWhiteSpace(loaded.Options.WorkspaceId))
                throw new SetupException("所选任务文件缺少 WorkspaceId，无法直接接管，请通过「载入已有安装任务」手动核对。");
            var normalizedDir = ConsentScopePolicy.NormalizePath(System.IO.Path.GetDirectoryName(statePath));
            if (!string.Equals(ConsentScopePolicy.NormalizePath(loaded.Options.Root), normalizedDir, StringComparison.OrdinalIgnoreCase))
                throw new SetupException("任务文件内记录的目录路径与当前目录不一致，已停止自动接管，请手动核对后再载入。");
            var err = ApplyLoadedTask(loaded, loadSecrets: loaded.Options.Remember, interactive: true);
            if (!string.IsNullOrEmpty(err)) Notice(err);
            var targetSection = ResolveLoadedTaskSection(state, CanEnterDesktopWorkspace());
            if (targetSection == 1) Go(5); else Navigate(targetSection);
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
    }

    private void ApplyStep2SuggestedTarget()
    {
        if (busy || mediaBusy) { banner.Text = "Windows 镜像正在后台下载或读取中，此时不可修改任务目录。"; return; }
        if (!string.IsNullOrEmpty(state.VmId)) return;
        RefreshStep2CollisionBanner(queryHostVms: true);
        if (lastStep2Collision is not { } col) return;
        if (!string.IsNullOrWhiteSpace(col.SuggestedRoot)) root.Text = col.SuggestedRoot;
        if (col.Kind != Step2CollisionKind.NonEmptyDirectory && !string.IsNullOrWhiteSpace(col.SuggestedVmName))
            vmName.Text = col.SuggestedVmName;
        RefreshStep2CollisionBanner(queryHostVms: false);
        banner.Text = $"已切换至未占用的目标：{vmName.Text} · {root.Text}";
    }

    public void TryGoWizardPage(int target)
    {
        if (target <= page) { Go(target); return; }
        if (page <= 1 && target > 1) RefreshStep2CollisionBanner(queryHostVms: true);
        var snapshot = CaptureWizardStepSnapshot();
        string? parallelNotice = null;
        for (var step = page; step < target; step++)
        {
            var result = WizardStepValidator.ValidateStep(step, snapshot);
            if (!result.Allowed)
            {
                if (step != page) Go(step);
                if (step == 1) RefreshStep2CollisionBanner(queryHostVms: false);
                banner.Text = result.Message;
                Notice(result.Message);
                return;
            }
            if (result.ParallelDownloadNotice) parallelNotice = result.Message;
        }
        Go(target);
        if (!string.IsNullOrWhiteSpace(parallelNotice)) banner.Text = parallelNotice;
    }
    private void RefreshHost()
    {
        try
        {
            var host = Machine.Read();
            hostText.Text = host.Summary;
            if (platform.Items.Count > 0) RefreshPlatforms();

            var memoryNote = host.FreeMemory < 6L * 1024 * 1024 * 1024
                ? "可以先下载资源。启动 4 GB 虚拟机前，请至少空出约 6 GB 内存。程序不会自动关闭你的应用。"
                : "当前空闲内存满足默认 4 GB 来宾的启动余量，实际启动前还会重新检查。";
            if (ProductProfile.IsHyperVStandalone)
            {
                var preflight = Machine.ReadHyperVPreflight(host);
                if (restartAdminButton is not null)
                    restartAdminButton.Visibility = preflight.HasConsolePermission ? Visibility.Collapsed : Visibility.Visible;
                var permissionHint = preflight.HasConsolePermission
                    ? ""
                    : "\n\n提示：当前普通会话尚未获得 Hyper-V 控制台权限（新开 Hyper-V 电脑常见）。为避免第 4/7 步弹出「没有完成此任务所需的权限」并导致安装卡顿，建议点击下方「以管理员身份重启」（立即生效），或点击「启用 / 核对 Hyper-V 功能」自动加入 Hyper-V Administrators 组后重新登录 Windows。";
                hostNote.Text = (Machine.HyperVStandaloneIneligibilityReason(host) is { } reason
                    ? reason
                    : "当前电脑符合 Hyper-V 独立版要求（Windows 11 专业版 / 企业版 x64）。") +
                    "\n" + preflight.SummaryLine + permissionHint + "\n\n" + memoryNote;
            }
            else
            {
                hostNote.Text = Machine.IsHomeEdition(host.Edition)
                    ? Machine.HomeEditionHyperVNotice + "\n\n" + memoryNote
                    : memoryNote;
            }
            var drives = Machine.GetFixedNtfsDrives();
            fixedNtfsDrives.ItemsSource = drives;
            if (drives.Count > 0 && fixedNtfsDrives.SelectedIndex < 0)
                fixedNtfsDrives.SelectedIndex = 0;
        }
        catch (Exception ex) { hostText.Text = "当前检查未完成"; hostNote.Text = Redaction.SafeError(ex); }
    }

    private void ScanCandidateIsos()
    {
        try
        {
            var found = WindowsMedia.DiscoverCandidateIsos();
            candidateIsos.ItemsSource = found;
            if (found.Count > 0)
            {
                candidateIsos.SelectedIndex = 0;
                if (string.IsNullOrWhiteSpace(iso.Text)) iso.Text = found[0].IsoPath;
                Notice($"已扫描到 {found.Count} 个候选 ISO 镜像（大于 1 GB）。请确认后点击下方「读取镜像版本」。");
            }
            else
            {
                Notice("常见目录（下载、桌面及各 NTFS 盘根目录/ISO 文件夹）中暂未发现大于 1 GB 的 ISO 镜像，可手动浏览选择或粘贴官网链接下载。");
            }
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
    }

    private async Task EnableHyperVHostFeatureAsync()
    {
        await Perform(async (o, token) =>
        {
            if (string.IsNullOrEmpty(state.VmId))
                state.Options = o;
            await Engine().EnableHyperVFeatureAsync(state, token);
            RefreshHost();
            Notice("Hyper-V 功能与虚拟机管理服务（vmms）均已就绪，可以继续下一步配置。");
        });
    }

    private bool IsSameMediaWorkspace(SessionState expectedTask, string expectedWorkspaceId, string expectedRoot)
    {
        if (!ReferenceEquals(state, expectedTask) || state.Options.WorkspaceId != expectedWorkspaceId)
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(root.Text.Trim()), expectedRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void PauseMediaWork()
    {
        mediaCancellation?.Cancel();
        if (mediaInElevatedInspect)
        {
            mediaStatusText.Text = "正在等待管理员授权 / 镜像检查子进程（DISM）安全结束后暂停…";
            banner.Text = "正在等待镜像检查子进程安全结束后暂停，请完成或关闭管理员窗口…";
            return;
        }
        banner.Text = "正在暂停后台镜像任务，已下载部分已保留（支持断点续传）。";
    }

    private void UpdateMediaLockState(string? statusMessage = null)
    {
        var mediaEditable = !busy && !mediaBusy;
        foreach (var el in new UIElement?[] { root, fixedNtfsDrives, pickRootBtn, applySuggestedRootBtn, iso, isoUrl, isoHash, candidateIsos, selectIsoBtn, scanIsoBtn, adoptIsoBtn, downloadIsoBtn, inspectMediaBtn, windowsImages })
            if (el is not null) el.IsEnabled = mediaEditable;
        if (pauseIsoBtn is not null) pauseIsoBtn.IsEnabled = mediaBusy;
        license.IsEnabled = mediaEditable && windowsImages.SelectedItem is WindowsImageChoice image && !image.IsHomeChinaBlocked;
        if (statusMessage is not null)
        {
            mediaStatusText.Text = statusMessage;
            mediaStatusText.Visibility = Visibility.Visible;
        }
        else if (!mediaBusy && string.IsNullOrWhiteSpace(mediaStatusText.Text))
        {
            mediaStatusText.Visibility = Visibility.Collapsed;
            mediaProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task DownloadIsoFromUrlAsync()
    {
        if (Machine.HyperVStandaloneIneligibilityReason() is { } ineligibility)
        {
            Notice(ineligibility);
            return;
        }
        if (busy || mediaBusy)
        {
            Notice("Windows 镜像或部署任务正在进行中；此时可先切换到「网络节点」和「本机资料」配置节点与账号。");
            return;
        }
        SetupOptions o;
        try
        {
            o = Options();
        }
        catch (Exception ex)
        {
            Notice(Redaction.SafeError(ex));
            return;
        }
        var expectedTask = state;
        var expectedWorkspaceId = o.WorkspaceId;
        var expectedRoot = Path.GetFullPath(o.Root);
        using var operation = new CancellationTokenSource();
        mediaCancellation = operation;
        mediaBusy = true;
        downloadingOfficialIso = Deployment.IsOfficialMicrosoftDownloadUri(o.IsoUrl);
        mediaInElevatedInspect = false;
        UpdateMediaLockState("正在连接微软官方下载节点… 可先点击「下一步」配置网络节点与账号资料");
        mediaProgressBar.Visibility = Visibility.Visible;
        mediaProgressBar.IsIndeterminate = true;
        banner.Text = "⬇ 后台正在下载 Windows ISO · 您现在可先配置「网络节点」与「本机资料」";
        try
        {
            var mediaEngine = new Deployment(
                new Progress<string>(message =>
                {
                    log.AppendText(message + Environment.NewLine);
                    log.ScrollToEnd();
                    mediaStatusText.Text = message + "（可先切换至网络节点 / 账号资料继续配置）";
                    banner.Text = "⬇ 后台下载镜像：" + message;
                }),
                new Progress<DownloadProgress>(p =>
                {
                    progressText.Text = p.Display;
                    mediaProgressBar.IsIndeterminate = p.Total is not > 0;
                    mediaProgressBar.Value = p.Total > 0 ? p.Received * 100d / p.Total.Value : 0;
                    mediaStatusText.Text = p.Display + " · 可先配置「网络节点」与「本机资料」";
                    banner.Text = $"⬇ 后台下载镜像：{p.Display} · 可先配置网络与账号";
                }));
            var (path, computedSha) = await mediaEngine.DownloadIso(o, operation.Token);
            downloadingOfficialIso = false;
            if (operation.IsCancellationRequested || !IsSameMediaWorkspace(expectedTask, expectedWorkspaceId, expectedRoot))
            {
                banner.Text = "Windows ISO 下载已完成，但当前任务或目录已变更，未覆盖当前设置。";
                return;
            }
            iso.Text = path;
            isoHash.Text = computedSha;
            mediaProgressBar.IsIndeterminate = false;
            mediaProgressBar.Value = 100;
            mediaStatusText.Text = "下载完成，已记录 SHA-256 指纹。请点击下方「读取镜像版本」。";
            banner.Text = "Windows ISO 下载完成！请点击「读取镜像版本」选择版本。";
            Notice($"Windows ISO 已下载完成并记录 SHA-256 指纹：\n{path}\n\n请接着点击「Windows 镜像 → 读取镜像版本」选择要安装的版本（如 Windows 11 专业版）。");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            mediaProgressBar.IsIndeterminate = false;
            mediaStatusText.Text = "下载已暂停，已接收分片已安全保留（.part），可随时继续。";
            banner.Text = "Windows ISO 下载已暂停，可随时继续断点续传。";
        }
        catch (Exception ex)
        {
            mediaProgressBar.IsIndeterminate = false;
            var message = Redaction.SafeError(ex);
            mediaStatusText.Text = message;
            banner.Text = message;
            if (!closeAfterPause) Notice(message);
        }
        finally
        {
            mediaBusy = false;
            downloadingOfficialIso = false;
            mediaCancellation = null;
            UpdateMediaLockState();
            CompleteCloseAfterPause();
        }
    }
    private void ApplyRecommendedCpuIfNotCustom()
    {
        if (!string.IsNullOrEmpty(state.VmId) || useCustomVmConfig.IsChecked == true)
        {
            UpdateCreationCpuNemWarning();
            return;
        }
        var selectedPlatform = platform.SelectedValue?.ToString() ?? state.Options.PlatformId;
        updatingCpuRecommendation = true;
        try { cpu.Text = SetupOptions.RecommendedCpuCount(selectedPlatform).ToString(); }
        finally { updatingCpuRecommendation = false; }
        UpdateCreationCpuNemWarning();
    }
    private void UpdateCreationCpuNemWarning()
    {
        if (ProductProfile.IsHyperVStandalone)
        {
            cpuNemWarning.Text = "";
            cpuNemWarning.Visibility = Visibility.Collapsed;
            return;
        }
        var selectedPlatform = platform.SelectedValue?.ToString() ?? state.Options.PlatformId;
        var warning = string.IsNullOrEmpty(state.VmId) && int.TryParse(cpu.Text.Trim(), out var parsed)
            ? SetupOptions.MultiCoreNemWarning(selectedPlatform, parsed)
            : null;
        cpuNemWarning.Text = warning ?? "";
        cpuNemWarning.Visibility = string.IsNullOrEmpty(warning) ? Visibility.Collapsed : Visibility.Visible;
    }
    private (int Width, int Height) CurrentMonitorVideoLimit()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return (1920, 1080);

        // Query physical monitor pixels even when WPF uses a different DPI context.
        var previousContext = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            var monitor = MonitorFromWindow(handle, 2);
            var info = new DisplayMonitorInfo { Size = Marshal.SizeOf<DisplayMonitorInfo>() };
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info)
                ? HyperVRdpDisplayGeometry.RecommendInitialVideoLimit(info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top)
                : (1920, 1080);
        }
        finally
        {
            if (previousContext != IntPtr.Zero) SetThreadDpiAwarenessContext(previousContext);
        }
    }

    private void UpdateInitialVideoLimitVisibility()
    {
        if (initialVideoLimitField is null) return;
        var isHyperV = (platform.SelectedValue?.ToString() ?? state.Options.PlatformId) == "hyperv";
        initialVideoLimitField.Visibility = isHyperV && string.IsNullOrEmpty(state.VmId)
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshInitialVideoLimitHint();
    }

    private void RefreshInitialVideoLimitHint()
    {
        if (initialVideoLimitField?.Visibility != Visibility.Visible) return;
        if (initialVideoLimit.SelectedValue as string == "0")
        {
            var (width, height) = CurrentMonitorVideoLimit();
            initialVideoLimitHint.Text = $"当前屏幕建议 {width}×{height}。以后使用更高分辨率屏幕，可以提前选高一档。";
        }
        else
        {
            initialVideoLimitHint.Text = "建机前写入所选上限。来宾 Windows 可以使用更低的分辨率。";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayMonitorRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayMonitorInfo { public int Size; public DisplayMonitorRect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref DisplayMonitorInfo info);

    private SetupOptions Options()
    {
        int Number(TextBox field, string label) => int.TryParse(field.Text.Trim(), out var n) ? n : throw new SetupException(label + "请填写整数。");
        var selectedPlatform = platform.SelectedValue?.ToString() ?? (ProductProfile.IsHyperVStandalone ? "hyperv" : "virtualbox");
        var effectiveManualAdsPower = SetupOptions.ShouldForceManualAdsPower(ProductProfile.IsHyperVStandalone, selectedPlatform, state.VmId)
            ? true
            : (ProductProfile.IsHyperVStandalone ? state.Options.ManualAdsPower : manualAdsPower.IsChecked == true);
        var o = new SetupOptions { Root = root.Text.Trim(), VmName = vmName.Text.Trim(), MemoryMb = Number(memory, "内存"), CpuCount = Number(cpu, "CPU"), DiskGb = Number(disk, "磁盘"), IsoPath = iso.Text.Trim(), IsoUrl = isoUrl.Text.Trim(), IsoSha256 = isoHash.Text.Trim().ToLowerInvariant(), WindowsImageIndex = Number(imageIndex, "镜像索引"), UserName = user.Text.Trim(), NetworkSource = source.SelectedItem?.ToString() ?? "稍后配置", NodeName = (node.SelectedItem as ProxyNode)?.Name ?? "", Country = country.SelectedValue?.ToString() ?? "US", TimeZoneId = timeZone.SelectedValue?.ToString() ?? "Pacific Standard Time", Remember = remember.IsChecked == true, AcceptChanges = consent.IsChecked == true, AcceptWindowsLicense = license.IsChecked == true && windowsImages.SelectedItem is WindowsImageChoice && selectedMedia?.Sha256 == isoHash.Text.Trim(), TestOutage = outage.IsChecked == true, ManualAdsPower = effectiveManualAdsPower, WorkspaceId = state.Options.WorkspaceId };
        o.ChainEnabled = source.SelectedIndex!=3 && (chain.IsChecked == true || (node.SelectedItem as ProxyNode)?.Upstream is not null);
        o.ChainFromImport=o.ChainEnabled && chain.IsChecked!=true;
        o.UpstreamSource=upstreamSource.SelectedItem?.ToString() ?? "节点链接 / 本地配置";o.UpstreamName=(upstreamNode.SelectedItem as ProxyNode)?.Name ?? (node.SelectedItem as ProxyNode)?.Upstream?.Name ?? "";
        o.PlatformId = selectedPlatform;
        if (selectedPlatform == "hyperv")
        {
            var configuredWidth = int.TryParse(initialVideoLimit.SelectedValue as string, out var width) ? width : 0;
            var created = !string.IsNullOrEmpty(state.VmId);
            o.HyperVVideoLimitWidth = created ? state.Options.HyperVVideoLimitWidth :
                configuredWidth == 0 ? CurrentMonitorVideoLimit().Width : configuredWidth;
            o.HyperVVideoLimitManual = created ? state.Options.HyperVVideoLimitManual : configuredWidth != 0;
        }
        o.VmwareSecurityConfirmed = state.Options.VmwareSecurityConfirmed;
        o.HyperVBasicConsoleConfirmed = state.Options.HyperVBasicConsoleConfirmed;
        o.SharedClipboardEnabled = state.Options.SharedClipboardEnabled;
        o.DirectClipboardDisabled = state.Options.DirectClipboardDisabled;
        o.AutoLogonGuest = state.Options.AutoLogonGuest;
        o.AudioPlaybackEnabled = state.Options.AudioPlaybackEnabled;
        o.MicrophoneEnabled = state.Options.MicrophoneEnabled;
        o.ManualCpuConfirmed = !string.IsNullOrEmpty(state.VmId)
            ? state.Options.ManualCpuConfirmed
            : (useCustomVmConfig.IsChecked == true || o.CpuCount != SetupOptions.RecommendedCpuCount(o.PlatformId));
        o.ConsentScope = o.AcceptChanges
            ? ConsentScopePolicy.Capture(
                new SessionState { VmId = state.VmId, Options = o },
                acceptChanges: true,
                acceptWindowsLicense: o.AcceptWindowsLicense || state.Completed.Contains("windows-started"),
                authorizeBlockAudit: true)
            : state.Options.ConsentScope;
        o.Validate(false); return o;
    }
    private string CurrentGuestPassword()
    {
        if (state.Options.UsesMicrosoftGuestAccount) return guestMicrosoftPassword;
        return showPassword.IsChecked == true ? passwordVisible.Text : password.Password;
    }
    private Secrets ReadSecrets()
    {
        var omitAdsApiKey = SetupOptions.ShouldForceManualAdsPower(ProductProfile.IsHyperVStandalone, state.Options.PlatformId, state.VmId) ||
            state.Options.ManualAdsPower || manualAdsPower.IsChecked == true;
        return ChainSecrets(new()
        {
            VmPassword = CurrentGuestPassword(),
            VmMicrosoftAddress = guestMicrosoftAddress,
            SubscriptionUrl = subscription.Text.Trim(),
            NetworkText = networkText.Text,
            SelectedNodeJson = (node.SelectedItem as ProxyNode)?.Json ?? "",
            ExpectedExitIp = expectedIp.Text.Trim(),
            AdsPowerApiKey = omitAdsApiKey ? "" : adsApiKey.Password
        });
    }
    private Deployment Engine() => new(new Progress<string>(message => { log.AppendText(message + Environment.NewLine); log.ScrollToEnd(); banner.Text = message; RecordTaskActivity(message); }), new Progress<DownloadProgress>(p => { progressText.Text = p.Display; RecordTaskDownload(p.Display); progress.IsIndeterminate=p.Total is not >0; progress.Value = p.Total > 0 ? p.Received * 100d / p.Total.Value : 0; if (downloadFeatureInfo is not null) downloadFeatureInfo.Text = p.Display; if (downloadFeatureBar is not null) downloadFeatureBar.Value = progress.Value; }), new Progress<InstallationProgress>(ShowInstallationProgress));
    private void ShowInstallationProgress(InstallationProgress value)
    {
        progressText.Text=value.Display;banner.Text=value.Display;RecordTaskActivity(value.Display);
        if(framebufferConflictVm != state.VmId && !desktopConnectionPolicy.Suspended && !closeAfterPause && busy && !autoJumpedToDesktopThisRun && value.Display.StartsWith("4 / 7") && !string.IsNullOrEmpty(state.VmId) && !state.Completed.Contains("guest-ready"))
        {
            autoJumpedToDesktopThisRun = true;
            autoConnectDesktop = true;
            if (section != 7) Navigate(7);
        }
        progress.IsIndeterminate=value.Percent is null;
        if(value.Percent is double percent)progress.Value=percent;
    }
    private void AllowEditing(bool allowed)
    {
        for(var i=0;i<navigationButtons.Count;i++)navigationButtons[i].IsEnabled=allowed || i==7;
        foreach(var panel in pages.Take(5)) panel.IsEnabled=allowed;
        consent.IsEnabled=allowed; license.IsEnabled=allowed && !mediaBusy && windowsImages.SelectedItem is WindowsImageChoice; previous.IsEnabled=next.IsEnabled=allowed;
        RefreshCreationFields();UpdateDesktopActivity();
        if(allowed) UpdateMediaLockState();
    }
    private async Task Perform(Func<SetupOptions, CancellationToken, Task> operation, bool useSavedOptions = false)
    {
        if (Machine.HyperVStandaloneIneligibilityReason() is { } ineligibility)
        {
            Notice(ineligibility);
            return;
        }
        if (mediaBusy)
        {
            Notice("Windows 镜像正在后台下载或读取版本中。您可以先前往「网络节点」与「本机资料」完成配置，或暂停下载后再开始部署。");
            return;
        }
        if (busy) { Notice("请等待当前操作完成，或先暂停。"); return; }
        autoJumpedToDesktopThisRun = false;
        try { taskFaulted=false;installationNetworkFailed=false;latestTaskDownload="";RecordTaskActivity("正在核对原任务与所选节点…"); var o = useSavedOptions ? state.Options : Options(); busy = true; AllowEditing(false);SetDesktopConnectionStatus(DesktopWaitingText()); cancellation = new(); await operation(o, cancellation.Token); }
        catch(OperationCanceledException){state.Status="已暂停，可继续原任务";RecordTaskActivity("任务已暂停，原任务与磁盘保留。");SetDesktopConnectionStatus("任务已暂停，点击继续原任务后恢复。");SaveCurrentTask();}
        catch (Exception ex)
        {
            taskFaulted = true;
            installationNetworkFailed = ex is BootstrapProbeException;
            var signInNetwork = ex is HandoffException { Action.Id: "guest-auth-sync" } &&
                BoundaryRuntime.IsWindowsSignInNetworkActive(state);
            var message = signInNetwork
                ? "安装网络已暂时保留。请先在虚拟机中完成 Windows 登录，再同步来宾账号密码。"
                : Redaction.SafeError(ex);
            RecordTaskActivity(message);
            SetDesktopConnectionStatus(section == 7 && installationNetworkFailed ? "安装网络未连通，可继续操作原桌面。" : message);
            log.AppendText(message + Environment.NewLine);
            var guestNetworkProbeFailed = state.PendingActions.Any(ResumePlan.IsGuestNetworkProbe);
            if (section == 7 && state.PendingActions.Any(a => a.Id is "resume-network" or "runtime-validation") && desktopTopBarCollapsed)
            {
                desktopTopBarCollapsed = false;
                ApplyDesktopTopBarState();
            }
            if (!closeAfterPause && !(section == 7 && (installationNetworkFailed || signInNetwork || guestNetworkProbeFailed))) Notice(message);
        }
        finally { busy = false; if (!string.IsNullOrEmpty(state.VmId)) { updatingCpuRecommendation = true; try { cpu.Text = state.Options.CpuCount.ToString(); memory.Text = state.Options.MemoryMb.ToString(); useCustomVmConfig.IsChecked = state.Options.ManualCpuConfirmed; } finally { updatingCpuRecommendation = false; } } SaveCurrentTask();progress.IsIndeterminate=false; AllowEditing(true); cancellation?.Dispose(); cancellation = null; RefreshHost(); RefreshPending(); CompleteCloseAfterPause(); }
    }
    private async Task StartInstall(bool applyRoute = false, bool checkSavedNetwork = false, bool reconfigureGuestNetwork = false)
    {
        if (installationFinished is not null || recoveringDisplay) return;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        installationFinished = finished;
        try
        {
            if (state.SetupFinished && !applyRoute && !checkSavedNetwork && !reconfigureGuestNetwork)
            {
                await EnterOriginalWorkspace();
                return;
            }
            await Perform((opts, token) =>
            {
                if (reconfigureGuestNetwork)
                {
                    // Explicit secondary confirmation was already obtained on the current page for network/firewall reconfiguration.
                    opts.AcceptChanges = true;
                    if (state.Completed.Contains("windows-started") || !string.IsNullOrEmpty(state.VmId))
                        opts.AcceptWindowsLicense = true;
                }
                if (checkSavedNetwork)
                {
                    // Read-only network inspection must never require write/install consent.
                    opts.AcceptChanges = true;
                    opts.AcceptWindowsLicense = true;
                }
                return InstallOriginalTask(opts, token, applyRoute, checkSavedNetwork, reconfigureGuestNetwork);
            }, useSavedOptions: reconfigureGuestNetwork || checkSavedNetwork);
        }
        finally
        {
            installationFinished = null;
            finished.TrySetResult();
            UpdateDesktopActivity();
        }
    }

    private async Task InstallOriginalTask(SetupOptions o, CancellationToken token, bool applyRoute, bool checkSavedNetwork, bool reconfigureGuestNetwork)
    {
        var secrets = ReadSecrets();
        secrets.BackupRoutes = [.. (pendingBackupRoutes ?? appliedSecrets?.BackupRoutes ?? [])];
        if (platform.SelectedItem is PlatformChoice selected && (!selected.Compatible || !selected.Automatic)) throw new SetupException(selected.Name + "：" + selected.Reason + "\n\n" + string.Join("\n", selected.Instructions));
        var hasSavedSnapshot = HasSavedRouteSnapshot();
        if (!applyRoute && hasSavedSnapshot)
        {
            var saved = ResolveAppliedSnapshotSecrets();
            if (state.Options.NetworkSource != "稍后配置")
            {
                ValidateSavedRouteSnapshot(state.Options, saved);
                if (HasUnappliedNetworkDraft(o, secrets, state.Options, saved))
                {
                    Go(3);
                    throw new SetupException("存在尚未应用的网络草稿。已自动跳转至「4 网络节点」，请点击「应用线路」或「恢复原已保存线路」后再继续部署。");
                }
                secrets = MergeRuntimeCredentials(saved, secrets);
                o.NetworkSource = state.Options.NetworkSource;
                o.NodeName = state.Options.NodeName;
                o.ChainEnabled = state.Options.ChainEnabled;
                o.ChainFromImport = state.Options.ChainFromImport;
                o.UpstreamSource = state.Options.UpstreamSource;
                o.UpstreamName = state.Options.UpstreamName;
                o.Country = state.Options.Country;
                o.TimeZoneId = state.Options.TimeZoneId;
            }
            else if (o.NetworkSource != "稍后配置")
            {
                Go(3);
                throw new SetupException("存在尚未应用的网络草稿。已自动跳转至「4 网络节点」，请点击「应用线路」或恢复为「稍后配置」后再继续部署。");
            }
        }
        else
        {
            if (o.NetworkSource != "稍后配置" && (country.SelectedValue is null || timeZone.SelectedValue is null)) throw new SetupException("请按节点实际地区选择国家和城市时区。程序不会默认采用美国时区。");
            var currentNetworkInput = o.NetworkSource == "已有订阅链接" ? subscription.Text.Trim() : o.NetworkSource == "手动 HTTP / SOCKS5 节点" ? ManualFingerprint() : networkText.Text;
            if (o.NetworkSource != "稍后配置" && (string.IsNullOrWhiteSpace(currentNetworkInput) || node.SelectedItem is not ProxyNode || importedInput != currentNetworkInput)) throw new SetupException("请先读取并选择一个节点；网络资料已变化或尚未载入时需重新读取，避免使用旧配置。");
            if (applyRoute && state.Completed.Contains("software"))
            {
                await RefreshSelectedRoutes(o, secrets, token);
                await ApplyConfiguredRoute(o, secrets, token);
                return;
            }
            await RefreshSelectedRoutes(o, secrets, token);
        }
        if (File.Exists(o.StatePath))
        {
            var existing = JsonFile.Read<SessionState>(o.StatePath);
            existing.RequireResumeIdentity(o);
            if (!string.IsNullOrEmpty(existing.VmId) && (existing.Options.VmName != o.VmName || existing.Options.UserName != o.UserName || existing.Options.MemoryMb != o.MemoryMb || existing.Options.DiskGb != o.DiskGb || existing.Options.CpuCount != o.CpuCount)) throw new SetupException("任务已创建虚拟机，名称、账号和资源分配已固定。请载入原任务继续；需要另建时选择新目录。");
            if (existing.Options.PlatformId != o.PlatformId) throw new SetupException("已有任务的虚拟机方案已固定；切换方案请新建独立任务目录。");
            o.ManualCpuConfirmed = existing.Options.ManualCpuConfirmed;
            o.GuestLocalAppData = existing.Options.GuestLocalAppData;
            o.UsesMicrosoftGuestAccount = existing.Options.UsesMicrosoftGuestAccount;
            state = existing;
        }
        state.Options = o; RememberTask();
        if (!string.IsNullOrEmpty(secrets.SelectedNodeJson) || o.NetworkSource == "稍后配置")
            RememberAppliedSecrets(secrets);
        desktopConnectionPolicy.ResumeExplicitly();
        if (consoleHost?.IsAttached == true)
        {
            desktopConnectionPolicy.ObserveRunning();
            desktopConnectionPolicy.ObserveWindow();
        }
        else
        {
            desktopConnectionCancellation?.Cancel();
            lastConsoleWindow = null;
        }
        await (runEngineHookForTests is not null
            ? runEngineHookForTests(state, secrets, token, !secretsLoaded, checkSavedNetwork, reconfigureGuestNetwork)
            : Engine().Run(state, secrets, token, preserveUnloadedSecrets: !secretsLoaded, checkSavedNetwork: checkSavedNetwork, reconfigureGuestNetwork: reconfigureGuestNetwork,
                preferredDesktopWidth: state.Options.PlatformId == "hyperv" ? (consoleHost?.IsAttached == true ? consoleHost.GetVmConnectContentViewport().Width : Math.Max(640, (int)ActualWidth - 80)) : 0,
                preferredDesktopHeight: state.Options.PlatformId == "hyperv" ? (consoleHost?.IsAttached == true ? consoleHost.GetVmConnectContentViewport().Height : Math.Max(360, (int)ActualHeight - 280)) : 0));
        secretsLoaded = true;
        RememberAppliedSecrets(secrets);
        var adsPending = state.PendingActions.FirstOrDefault(action => action.Id is "adspower" or "browser-active" or CustomerGuide.ManualAdsPowerId);
        if (adsPending is not null)
            Notice(adsPending.Title + "\n\n" + string.Join("\n", adsPending.Steps));
        else
            Notice(state.Stage + "\n\n已进入专属桌面，按上方状态或「安全验真」完成浏览器验收。");
    }
    private void PasteAndImportNodes()
    {
        if (busy) { Notice("请等待当前处理完成后再导入节点。"); return; }
        try
        {
            var text = NetworkImport.NormalizePastedYaml(Clipboard.GetText());
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
            {
                source.SelectedIndex = 0;
                subscription.Text = text;
                banner.Text = "已填入 HTTPS 订阅地址，请点击「读取节点列表」。";
                return;
            }
            var imported = NetworkImport.Parse(text);
            source.SelectedIndex = 1;
            networkText.Text = text;
            ReplaceFinalDraft(imported);
            UpdateRouteActionsVisibility();
            banner.Text = $"已导入 {nodes.Count} 个节点，请选择要应用的线路。" +
                (imported.Unsupported > 0 ? $" 另有 {imported.Unsupported} 个节点未导入，可查看原因。" : "");
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
    }

    private async Task ParseNodes(bool interactive = true)
    {
        if (busy) return;
        try
        {
            busy = true; cancellation = new(); AllowEditing(false); var selected = source.SelectedItem?.ToString();
            if (selected == "稍后配置") { nodes = []; node.ItemsSource = nodes; UpdateRouteActionsVisibility(); if (interactive) Notice("已选择稍后配置网络。安装结果会保留网络待配置状态。"); return; }
            if (selected == "手动 HTTP / SOCKS5 节点") { ManualNode(); return; }
            var text = selected == "已有订阅链接" ? await NetworkImport.Fetch(subscription.Text.Trim(), cancellation.Token) : networkText.Text;
            var parsed = NetworkImport.Parse(selected == "节点链接 / 本地配置" ? NetworkImport.NormalizePastedYaml(text) : text);
            ReplaceFinalDraft(parsed);
            UpdateRouteActionsVisibility();
            var parsedSummary = $"载入 {nodes.Count} 个支持的节点。请由你选择一个；可导入不代表已测通。" + (parsed.Unsupported > 0 ? $"另有 {parsed.Unsupported} 个未支持的节点未导入。" : "");
            banner.Text = parsedSummary;
            if (interactive) Notice(parsedSummary);
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true) { }
        catch (Exception ex) { if (interactive && !closeAfterPause) Notice(Redaction.SafeError(ex)); }
        finally { busy = false; cancellation?.Dispose(); cancellation = null; AllowEditing(true); CompleteCloseAfterPause(); }
    }
    private async Task ProbeSelectedNode()
    {
        if (busy) { Notice("请等待当前操作完成，或先暂停。"); return; }
        if (node.SelectedItem is not ProxyNode selectedNode) { Notice("请先导入并选择一个节点，再执行出口测速与识别。"); return; }
        ProxyNode? upstream = null;
        if (chain.IsChecked == true)
        {
            if (upstreamNode.SelectedItem is not ProxyNode explicitUpstream) { Notice("已开启链式配置，请先选择前置节点。"); return; }
            upstream = explicitUpstream;
        }
        else if (selectedNode.Upstream is not null) upstream = selectedNode.Upstream;

        try
        {
            busy = true;
            cancellation = new();
            AllowEditing(false);
            banner.Text = "正在经所选节点测速并识别出口国家与时区…";
            var probeOptions = new SetupOptions { Root = root.Text.Trim() };
            var probeStrategy = ProductProfile.IsHyperVStandalone ? EndpointResolutionStrategy.HyperVStandalone : EndpointResolutionStrategy.Default;
            var result = await NodeExitProbe.ProbeAsync(probeOptions, selectedNode, upstream, cancellation.Token,
                new Progress<DownloadProgress>(p => { progressText.Text = p.Display; banner.Text = p.Display; }), probeStrategy);
            updatingCpuRecommendation = true;
            try
            {
                if (result.SupportedRegion) country.SelectedValue = result.CountryCode;
                if (!string.IsNullOrEmpty(result.WindowsTimeZoneId)) timeZone.SelectedValue = result.WindowsTimeZoneId;
            }
            finally { updatingCpuRecommendation = false; }

            var regionHint = result.SupportedRegion
                ? $"已自动选中出口地区：{result.CountryCode}"
                : $"检测到出口地区 {result.CountryCode}（当前列表未内置该地区自动语言模板，请确认节点地区）";
            var zoneHint = string.IsNullOrEmpty(result.WindowsTimeZoneId)
                ? "请手动核对 Windows 时区"
                : $"已自动匹配时区：{result.WindowsTimeZoneId}" + (string.IsNullOrEmpty(result.IanaTimeZone) ? "" : $"（{result.IanaTimeZone}）");
            var ifaceNote = string.IsNullOrEmpty(result.OutboundInterfaceSummary) ? "" : $" · {result.OutboundInterfaceSummary}";
            var segmentLines = new List<string>();
            if (!string.IsNullOrEmpty(result.ResolutionSummary)) segmentLines.Add($"1) 节点地址解析：{result.ResolutionSummary}");
            if (!string.IsNullOrEmpty(result.HandshakeSummary)) segmentLines.Add($"2) 节点连接／握手：{result.HandshakeSummary}");
            if (!string.IsNullOrEmpty(result.TargetSummary)) segmentLines.Add($"3) 出口目标验证：{result.TargetSummary}");
            else segmentLines.Add($"3) 出口目标验证：{result.LatencyMs} ms · 检测出口 IP：{result.ExitIp}");
            if (!string.IsNullOrEmpty(result.HostNetworkSummary)) segmentLines.Add($"4) 宿主网络环境：{result.HostNetworkSummary}");
            var detailBlock = string.Join("\n", segmentLines);
            banner.Text = $"检测服务已返回出口资料（{result.LatencyMs} ms）· {regionHint}{ifaceNote}";
            if (MessageBox.Show(this,
                $"{detailBlock}\n" +
                $"{regionHint}\n{zoneHint}\n\n" +
                "是否将该 IP 填入“预期固定出口 IPv4”？（独享静态 IP 推荐选择“是”；机场动态节点请选择“否”留空）",
                "节点出口测速与自动匹配", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                expectedIp.Text = result.ExitIp;
            }
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true) { }
        catch (NodeProbeException error)
        {
            banner.Text = "出口资料待核对，可手动选择地区和时区。";
            if (!closeAfterPause) Notice(error.Message);
        }
        catch (Exception ex) { if (!closeAfterPause) Notice(Redaction.SafeError(ex)); }
        finally { busy = false; cancellation?.Dispose(); cancellation = null; AllowEditing(true); CompleteCloseAfterPause(); }
    }
    private string ManualFingerprint() => JsonSerializer.Serialize(new { scheme = protocol.SelectedItem?.ToString(), host = server.Text, port = port.Text, user = proxyUser.Text, password = proxyPassword.Password });
    private void ManualNode()
    {
        try
        {
            if (!int.TryParse(port.Text, out var number)) throw new SetupException("请填写正确的端口。");
            var scheme = protocol.SelectedItem?.ToString() ?? "socks5";
            var proxy = NetworkImport.Validate(new() { ["name"] = "手动节点", ["type"] = scheme == "https" ? "http" : scheme, ["server"] = server.Text.Trim(), ["port"] = number, ["username"] = proxyUser.Text, ["password"] = proxyPassword.Password, ["tls"] = scheme == "https" });
            source.SelectedIndex = 2; nodes = [proxy]; node.ItemsSource = nodes; node.SelectedIndex = 0; importedInput = ManualFingerprint(); UpdateRouteActionsVisibility(); Notice("已采用手动节点。请核对出口地区与时区。");
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
    }
    private async Task StartIndependentTask()
    {
        if (busy || mediaBusy || installationFinished is not null || recoveringDisplay || string.IsNullOrEmpty(state.VmId)) return;
        var previous = state;
        if (MessageBox.Show(this,
            "将保存当前任务并暂停其受控连接，然后打开独立的新建向导。旧虚拟机、磁盘和任务记录会保留。若原 ISO 仍在，将预填路径供重新核验。继续吗？",
            "新建独立环境任务", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!SaveCurrentTask(showFailure: true)) return;

        busy = true;
        try
        {
            desktopTimer.Stop();
            desktopConnectionCancellation?.Cancel();
            await BoundaryRuntime.StopFor(previous);
            var options = new SetupOptions();
            var suffix = options.WorkspaceId[..8];
            options.Root = Path.Combine(Path.GetDirectoryName(previous.Options.Root) ?? options.Root, $"ClaudeWorkspace-{suffix}");
            options.VmName = $"Claude-Workspace-{suffix}";
            if (File.Exists(previous.Options.IsoPath)) options.IsoPath = previous.Options.IsoPath;
            ApplyLoadedTask(new SessionState { Options = options }, loadSecrets: false);
            log.Clear();
            Go(0);
            banner.Text = "已打开新任务。请选择独立目录并重新核对镜像和安装选项。";
        }
        catch (Exception error) { Notice(Redaction.SafeError(error)); }
        finally { busy = false; CompleteCloseAfterPause(); }
    }

    internal static bool TryRejectUnsupportedTaskForEdition(SessionState loaded, out string message,
        HostInfo? hostOverride = null, PlatformFacts? factsOverride = null)
    {
        if (!ProductProfile.IsHyperVStandalone)
        {
            message = "";
            return false;
        }
        var platformId = loaded.Options?.PlatformId ?? "";
        if (!string.Equals(platformId, "hyperv", StringComparison.OrdinalIgnoreCase))
        {
            message = $"此任务使用的是「{platformId}」方案，不属于 {ProductProfile.WindowTitle}。程序已保留原任务目录、虚拟机和凭据未作任何改动；请继续使用原版 Claudome 打开该任务。";
            return true;
        }
        if (Machine.HyperVStandaloneIneligibilityReason(hostOverride, factsOverride) is { } hostReason)
        {
            message = hostReason;
            return true;
        }
        message = "";
        return false;
    }

    private void LoadTask(string? selectedPath = null, bool loadSecrets = true, bool interactive = true)
    {
        if (mediaBusy) { if (interactive) Notice("Windows 镜像正在后台下载或读取中，请先暂停或等待完成后再切换任务。"); return; }
        try
        {
            if (selectedPath is null) { var dialog = new OpenFileDialog { Filter = "安装状态|setup-state.json" }; if (dialog.ShowDialog() != true) return; selectedPath = dialog.FileName; }
            var loaded = JsonFile.Read<SessionState>(selectedPath);
            if (loaded.Options is null || string.IsNullOrWhiteSpace(loaded.Options.Root))
                throw new SetupException("状态文件缺少有效的任务目录。");
            if (!Path.GetFullPath(selectedPath).Equals(Path.GetFullPath(loaded.Options.StatePath), StringComparison.OrdinalIgnoreCase))
                throw new SetupException("状态文件位置与任务目录不一致，请选择原目录中的文件。");
            if (TryRejectUnsupportedTaskForEdition(loaded, out var rejectReason))
            {
                if (interactive) Notice(rejectReason); else banner.Text = rejectReason;
                return;
            }
            loaded.Options.Validate(false);
            _ = BoundaryRuntime.Replace(null, "");
            var credentialsNote = ApplyLoadedTask(loaded, loadSecrets, interactive);
            RememberTask();
            log.Text = "已载入：" + state.Stage + "\n状态：" + state.Status + (string.IsNullOrEmpty(credentialsNote) ? "" : "\n" + credentialsNote) + "\n请确认当前阶段后继续。";
            var targetSection = ResolveLoadedTaskSection(state, CanEnterDesktopWorkspace());
            if (targetSection == 1) Go(5);
            else Navigate(targetSection);
            if (!string.IsNullOrEmpty(credentialsNote)) banner.Text = credentialsNote;
        }
        catch (Exception ex) { if (interactive) Notice(Redaction.SafeError(ex)); else banner.Text = Redaction.SafeError(ex); }
    }

    internal static int ResolveLoadedTaskSection(SessionState loaded, bool canEnterDesktop)
    {
        if (loaded.SetupFinished && canEnterDesktop) return 7;
        if (loaded.Completed.Contains("software") && !loaded.SetupFinished && !loaded.Protection.FourDimensionsPassed(loaded)) return 5;
        if (canEnterDesktop) return 7;
        return 1;
    }
    private string ApplyLoadedTask(SessionState loaded, bool loadSecrets, bool interactive = true)
    {
        CloseDesktopToolWindows();
        // A task without saved secrets must never inherit the previous task's inputs.
        ClearChainInputs();
        showPassword.IsChecked = false;
        password.Clear(); passwordVisible.Clear(); adsApiKey.Clear(); proxyPassword.Clear();
        guestMicrosoftAddress = "";
        guestMicrosoftPassword = "";
        foreach (var input in new[] { subscription, networkText, expectedIp, server, proxyUser, isoUrl }) input.Clear();
        protocol.SelectedIndex = 0; port.Text = "1080";
        nodes = []; node.ItemsSource = null; importedInput = ""; ClearMedia();
        ReleaseDesktopWindow();
        state = loaded;
        appliedSecrets = null;
        routeMeasurements.Clear();
        pendingBackupRoutes = null;
        UpdateRouteSummary();
        UpdateRouteActionsVisibility();
        taskFaulted=false;installationNetworkFailed=false;latestTaskActivity="";latestTaskDownload="";
        if(state.PendingActions.RemoveAll(a=>a.Id=="isolation-boundary")>0){state.Status="旧任务已载入，请重新检查当前方案";state.Stage="按当前流程重新确认镜像与隔离配置";}
        var o = state.Options;
        platform.SelectedValue = o.PlatformId; RefreshPending();
        initialVideoLimit.SelectedValue = o.HyperVVideoLimitManual && o.HyperVVideoLimitWidth is 1920 or 2560 or 3840
            ? o.HyperVVideoLimitWidth.ToString(CultureInfo.InvariantCulture) : "0";
        updatingCpuRecommendation = true;
        try
        {
            root.Text = o.Root; vmName.Text = o.VmName; memory.Text = o.MemoryMb.ToString(); cpu.Text = string.IsNullOrEmpty(state.VmId) && !o.ManualCpuConfirmed ? SetupOptions.RecommendedCpuCount(o.PlatformId).ToString() : o.CpuCount.ToString(); useCustomVmConfig.IsChecked = o.ManualCpuConfirmed; disk.Text = o.DiskGb.ToString(); iso.Text = o.IsoPath; isoHash.Text = o.IsoSha256; imageIndex.Text = o.WindowsImageIndex.ToString(); user.Text = o.UserName; source.SelectedItem = o.NetworkSource; country.SelectedValue = o.Country; timeZone.SelectedValue = o.TimeZoneId; remember.IsChecked = o.Remember; outage.IsChecked = o.TestOutage; manualAdsPower.IsChecked = o.ManualAdsPower;
        }
        finally { updatingCpuRecommendation = false; }
        chain.IsChecked=o.ChainEnabled&&!o.ChainFromImport;upstreamSource.SelectedItem=o.UpstreamSource;
        if(WindowsMedia.Saved(o) is { } media) ApplyMedia(media,o.WindowsImageIndex);
        SetDesktopFullscreen(false);
        ResetDesktopForTaskLoad();
        hyperVRdpHost?.Dispose(); hyperVRdpHost = null;
        standaloneRdpWindow = null; hyperVDesktopMode = HyperVDesktopMode.None; explicitHyperVFallbackToA = false;
        desktopTimer.Stop();autoConnectDesktop=false;desktopConnectionPolicy.ResumeExplicitly();lastConsoleWindow=null;pendingConsole=null;desktopView=null;consoleHost=null;desktopTopBar=null;desktopDetailDrawer=null;desktopActionCluster=null;desktopTopBarToggle=null;desktopFullscreenButton=null;desktopTopBarCollapsed=false;desktopResumeNetworkBanner=null;desktopResumeNetworkText=null;desktopRetryNetworkBtn=null;desktopReconfigureNetworkBtn=null;fallbackVmConnectMenuItem=null;desktopGuidePanel=null;consoleIdleOverlay=null;idleWizardButton=null;desktopMaintenancePopup=null;desktopMaintenanceExpander=null;desktopStepGuideExpander=null;guideStepChoice=null;guideStepText=null;guidePhase="";
        RefreshCreationFields();taskFaulted=false;latestTaskActivity="";latestTaskDownload="";
        consent.IsChecked = ConsentScopePolicy.CanRestoreChangesConsent(state, root.Text, vmName.Text);
        license.IsChecked = ConsentScopePolicy.CanRestoreLicenseConsent(state, isoHash.Text, state.Options.WindowsImageIndex);
        secretsLoaded = !o.Remember || loadSecrets;
        Secrets? saved = null;
        if (loadSecrets && o.Remember)
        {
            try { saved = SecretStore.Load(loaded); }
            catch (SetupException ex)
            {
                secretsLoaded = false;
                if (interactive) throw;
                remember.IsChecked = false;
                return ex.Message;
            }
        }
        if (saved is not null)
        {
            RememberAppliedSecrets(saved);
            LoadChainSecrets(saved);
            if (o.UsesMicrosoftGuestAccount)
            {
                guestMicrosoftAddress = saved.VmMicrosoftAddress;
                guestMicrosoftPassword = saved.VmPassword;
            }
            else password.Password = saved.VmPassword;
            subscription.Text = saved.SubscriptionUrl; networkText.Text = saved.NetworkText; expectedIp.Text = saved.ExpectedExitIp; adsApiKey.Password = saved.AdsPowerApiKey;
            if (!string.IsNullOrEmpty(saved.SelectedNodeJson))
            {
                PopulateSavedFinalNodeUi(saved, o);
            }
        }
        return "";
    }
    private Border BuildGlobalUpdateBanner()
    {
        globalUpdateBannerText = new TextBlock
        {
            FontSize = 12,
            Foreground = Ink,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        globalUpdateActionButton = Action("立即原地更新", async (_, _) => await ApplyPendingOnlineUpdateAsync(), true);
        globalUpdateActionButton.Padding = new Thickness(13, 6, 13, 6);
        globalUpdateActionButton.Margin = new Thickness(12, 0, 6, 0);
        var dismiss = Action("稍后再说", (_, _) =>
        {
            if (globalUpdateBanner is not null) globalUpdateBanner.Visibility = Visibility.Collapsed;
        });
        dismiss.Padding = new Thickness(11, 6, 11, 6);
        dismiss.Margin = new Thickness(0);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { globalUpdateActionButton, dismiss }
        };
        DockPanel.SetDock(actions, Dock.Right);
        var layout = new DockPanel();
        layout.Children.Add(actions);
        layout.Children.Add(globalUpdateBannerText);
        return new Border
        {
            Name = "GlobalUpdateBanner",
            Background = Pale,
            BorderBrush = Accent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 14),
            Visibility = Visibility.Collapsed,
            Child = layout
        };
    }
    private Border BuildUpdateCard()
    {
        if (overviewUpdateCard is null)
        {
            var current = SelfUpdater.CurrentVersion().ToString(3);
            updateStatusText.Text = ProductProfile.OnlineUpdatesEnabled
                ? $"当前版本：{ProductProfile.WindowTitle} v{current}。支持联网检查最新版（SHA-256 校验后本地原地替换重启），也支持直接选取收到的 .zip 压缩包原地升级，不改动任务与虚拟机。"
                : $"当前版本：{ProductProfile.WindowTitle} v{current}。在线更新暂未开放，请前往预发布页手动下载更新包，或直接选取收到的同版系 .zip 压缩包本地原地升级，不改动任务与虚拟机。";
            checkUpdateButton = ProductProfile.OnlineUpdatesEnabled
                ? Action("检查在线更新", async (_, _) => await CheckForUpdatesAsync(interactive: true))
                : Action("打开预发布页", (_, _) => OpenUrl(ProductProfile.PreReleasePageUrl));
            applyUpdateButton = Action("一键更新并重启", async (_, _) => await ApplyPendingOnlineUpdateAsync(), true);
            applyUpdateButton.Visibility = Visibility.Collapsed;
            localZipUpdateButton = Action("从本地 ZIP 更新", async (_, _) => await ApplyLocalZipUpdateAsync());
            var actionButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            actionButtons.Children.Add(applyUpdateButton);
            actionButtons.Children.Add(checkUpdateButton);
            actionButtons.Children.Add(localZipUpdateButton);
            if (ProductProfile.IsHyperVStandalone)
            {
                var migrateLegacyBtn = Action("从旧版升级到专线版", (_, _) => OpenLegacyMigrationDialog());
                migrateLegacyBtn.Name = "LegacyMigrationButton";
                actionButtons.Children.Add(migrateLegacyBtn);
            }
            DockPanel.SetDock(actionButtons, Dock.Right);
            var updateDock = new DockPanel();
            updateDock.Children.Add(actionButtons);
            var updateLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            updateStatusText.Margin = new Thickness(0, 2, 0, 0);
            updateStatusText.FontSize = 11.5;
            updateLeft.Children.Add(new TextBlock { Text = "版本与本地更新", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Ink });
            updateLeft.Children.Add(updateStatusText);
            updateLeft.Children.Add(updateProgressBar);
            updateDock.Children.Add(updateLeft);
            overviewUpdateCard = new Border { Background = Surface, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 11, 18, 11), Margin = new Thickness(0, 0, 5, 6), Child = updateDock };
        }
        if (overviewUpdateCard.Parent is Panel prior) prior.Children.Remove(overviewUpdateCard);
        return overviewUpdateCard;
    }
    private void SetUpdateButtonsEnabled(bool enabled)
    {
        if (checkUpdateButton is not null) checkUpdateButton.IsEnabled = enabled;
        if (applyUpdateButton is not null) applyUpdateButton.IsEnabled = enabled;
        if (localZipUpdateButton is not null) localZipUpdateButton.IsEnabled = enabled;
    }
    private UpdateCheckCoordinator? updateChecks;
    private System.Windows.Controls.Button? desktopUpdateNotice;
    private UpdateCheckCoordinator UpdateChecks()
    {
        if(updateChecks is not null) return updateChecks;
        updateChecks=new(token=>SelfUpdater.CheckForUpdateAsync(SelfUpdater.CurrentVersion(),token:token));
        updateChecks.Changed+=snapshot=>Dispatcher.BeginInvoke(new Action(()=>RenderUpdateCheck(snapshot)));
        return updateChecks;
    }
    private void RenderUpdateCheck(UpdateCheckSnapshot snapshot)
    {
        checkingUpdates=snapshot.Phase==UpdateCheckPhase.Checking;
        SetUpdateButtonsEnabled(!checkingUpdates);
        if(snapshot.Phase==UpdateCheckPhase.Checking) { updateStatusText.Text="正在检查最新版本…"; return; }
        if(snapshot.Phase==UpdateCheckPhase.Failed) {
            updateStatusText.Text="检查更新未成功，可手动重试："+snapshot.Error;
            return; // Preserve a previously confirmed update, including its desktop badge.
        }
        if(snapshot.Result is not { } result) return;
        pendingUpdateCheck=result;
        if(result.HasUpdate && result.Manifest is {} m) ShowAvailableUpdateNotice(result,m);
        else {
            updateStatusText.Text=result.StatusMessage+"（检查时间："+snapshot.CheckedUtc.ToLocalTime().ToString("HH:mm:ss")+"）";
            if(applyUpdateButton is not null) applyUpdateButton.Visibility=Visibility.Collapsed;
            if(globalUpdateBanner is not null) globalUpdateBanner.Visibility=Visibility.Collapsed;
            RefreshDesktopUpdateNotice();
        }
    }
    private System.Windows.Controls.Button BuildDesktopUpdateNotice()
    {
        desktopUpdateNotice=Action("检查更新",async (_,_)=> {
            Navigate(0);
            await CheckForUpdatesAsync(true);
        });
        desktopUpdateNotice.Name="DesktopUpdateNotice";
        desktopUpdateNotice.Width=104;desktopUpdateNotice.FontSize=11;
        desktopUpdateNotice.Padding=new Thickness(6,4,6,4);
        RefreshDesktopUpdateNotice();
        return desktopUpdateNotice;
    }
    private void RefreshDesktopUpdateNotice()
    {
        if(desktopUpdateNotice is null) return;
        bool available=pendingUpdateCheck is { HasUpdate:true, Manifest:not null };
        desktopUpdateNotice.Content="发现新版 · 查看";
        desktopUpdateNotice.Visibility=available ? Visibility.Visible : Visibility.Collapsed;
        desktopUpdateNotice.ToolTip=available ? "发现新版本，点击查看并选择是否更新" : "查看版本与检查更新";
        desktopUpdateNotice.FontWeight=available ? FontWeights.Bold : FontWeights.Normal;
    }
    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if(!ProductProfile.OnlineUpdatesEnabled) {
            if(interactive) updateStatusText.Text="在线更新暂未开放，请使用本地 ZIP 更新。";
            return;
        }
        try { RenderUpdateCheck(await UpdateChecks().CheckAsync(interactive)); }
        catch(OperationCanceledException) { }
    }
    internal void ShowAvailableUpdateNotice(UpdateCheckResult result, ReleaseManifest m)
    {
        pendingUpdateCheck = result;
        RefreshDesktopUpdateNotice();
        updateStatusText.Text = $"发现新版本 v{m.Version}（{m.ZipName}），已就绪下载校验与本地原地更新。";
        if (applyUpdateButton is not null)
        {
            applyUpdateButton.Content = $"一键更新到 v{m.Version} 并重启";
            applyUpdateButton.Visibility = Visibility.Visible;
        }
        if (globalUpdateBannerText is not null)
            globalUpdateBannerText.Text = $"发现新版本 v{m.Version}（当前 v{SelfUpdater.CurrentVersion().ToString(3)}）：支持通过 SHA-256 校验后在本地原地升级，虚拟机和任务目录完全保留。";
        if (globalUpdateActionButton is not null)
            globalUpdateActionButton.Content = $"一键更新到 v{m.Version}";
        if (globalUpdateBanner is not null)
            globalUpdateBanner.Visibility = Visibility.Visible;
        banner.Text = $"发现新版本 v{m.Version}，点击上方提示条即可直接在本地升级。";
    }
    internal static (string Message, string ActionLabel, bool ClearErrorMarker)? DescribePendingUpdateNotice(SelfUpdater.PendingUpdateNotice pending)
    {
        if (pending.IsUpdateInProgress)
        {
            return (
                "后台正在执行原地更新替换，请等待当前更新完成后再试。",
                "",
                false);
        }
        if (pending.IsRollbackIncomplete)
        {
            var filesText = pending.UnrecoveredFiles is { Length: > 0 }
                ? string.Join("、", pending.UnrecoveredFiles)
                : "部分核心文件";
            return (
                $"上次原地更新失败且回滚未完成，以下文件仍未恢复原版：{filesText}。关闭占用这些文件的程序后，点击下方按钮继续从本地备份恢复。",
                "继续恢复原版",
                false);
        }
        if (!string.IsNullOrWhiteSpace(pending.ErrorReason))
        {
            if (pending.IsOriginalGroupVerifiedRestored)
            {
                return (
                    $"上次原地更新未完成，已核验原版程序及必需文件完整（{pending.ErrorReason}）。关闭占用文件后可点击下方按钮重试。",
                    "重试检查更新",
                    true);
            }
            return (
                $"上次原地更新异常且未能确认原版完整（{pending.ErrorReason}）。请核实或点击下方按钮继续恢复后重试。",
                "继续恢复原版",
                false);
        }
        if (!string.IsNullOrWhiteSpace(pending.DeferredFile))
        {
            return (
                $"主程序已更新，但随包文件 {pending.DeferredFile} 上次被占用尚未替换。",
                "补全随包文件",
                false);
        }
        return null;
    }

    private void SurfacePendingUpdateArtifacts()
    {
        var appDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
        var pending = SelfUpdater.ReadPendingUpdateNotice(appDir);
        if (DescribePendingUpdateNotice(pending) is not { } display)
            return;

        updateStatusText.Text = display.Message;
        if (globalUpdateBannerText is not null && globalUpdateBanner is not null && globalUpdateActionButton is not null)
        {
            globalUpdateBannerText.Text = display.Message;
            if (string.IsNullOrEmpty(display.ActionLabel))
            {
                globalUpdateActionButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                globalUpdateActionButton.Content = display.ActionLabel;
                globalUpdateActionButton.Visibility = Visibility.Visible;
            }
            globalUpdateBanner.Visibility = Visibility.Visible;
        }
        banner.Text = display.Message;
        if (display.ClearErrorMarker)
            SelfUpdater.ClearUpdateErrorMarker(appDir);
    }

    private async Task ApplyPendingOnlineUpdateAsync()
    {
        var appDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
        var pending = SelfUpdater.ReadPendingUpdateNotice(appDir);
        if (pending.IsUpdateInProgress)
        {
            Notice("后台正在执行原地更新替换，请等待当前更新完成后再试。");
            return;
        }
        if (pending.IsRollbackIncomplete)
        {
            try
            {
                var resumed = SelfUpdater.ResumePendingRollback(appDir);
                updateStatusText.Text = resumed.Message;
                banner.Text = resumed.Message;
                if (resumed.Succeeded)
                {
                    if (globalUpdateBanner is not null) globalUpdateBanner.Visibility = Visibility.Collapsed;
                }
                else if (globalUpdateBannerText is not null && globalUpdateBanner is not null && globalUpdateActionButton is not null)
                {
                    globalUpdateBannerText.Text = resumed.Message;
                    globalUpdateActionButton.Content = "继续恢复原版";
                    globalUpdateBanner.Visibility = Visibility.Visible;
                }
                Notice(resumed.Message);
                return;
            }
            catch (Exception ex) { Notice("继续恢复原版未成功：" + Redaction.SafeError(ex)); return; }
        }
        if (!string.IsNullOrWhiteSpace(pending.DeferredFile))
        {
            try
            {
                SelfUpdater.RetryDeferredSideFiles(appDir);
                updateStatusText.Text = $"已补全更新随包文件（{pending.DeferredFile}）。";
                if (globalUpdateBanner is not null) globalUpdateBanner.Visibility = Visibility.Collapsed;
                Notice(updateStatusText.Text);
                return;
            }
            catch (Exception ex) { Notice("补全随包文件未成功：" + Redaction.SafeError(ex)); return; }
        }
        if (pendingUpdateCheck is not { HasUpdate: true, Manifest: { } manifest } check)
        {
            if (SelfUpdater.TryGetPendingUpdateBlocker(appDir, out var blockerMsg))
            {
                Notice(blockerMsg);
                return;
            }
            await CheckForUpdatesAsync(interactive: true);
            return;
        }
        if (SelfUpdater.TryGetPendingUpdateBlocker(appDir, out var preDownloadBlocker))
        {
            Notice(preDownloadBlocker);
            return;
        }
        await ExecuteLocalSwapUpdateAsync(
            manifest.Version,
            (progressReporter, token) => SelfUpdater.DownloadAndStageAsync(manifest, check.DownloadUrl, SelfUpdater.CurrentVersion(), Path.GetTempPath(), progressReporter, token));
    }
    private async Task ApplyLocalZipUpdateAsync()
    {
        var currentExe = Environment.ProcessPath;
        var appDir = Path.GetDirectoryName(currentExe ?? "") ?? AppContext.BaseDirectory;
        if (SelfUpdater.TryGetPendingUpdateBlocker(appDir, out var blockerMsg))
        {
            Notice(blockerMsg);
            return;
        }
        var dialog = new OpenFileDialog { Filter = $"{ProductProfile.WindowTitle} 更新包|{ProductProfile.PackagePrefix}_*_win-x64.zip|ZIP 压缩包|*.zip", Title = $"选择新版 {ProductProfile.WindowTitle} 安装包" };
        if (dialog.ShowDialog() != true) return;
        var current = SelfUpdater.CurrentVersion();
        var stagingDir = Path.Combine(Path.GetTempPath(), "claudome-stage-" + Guid.NewGuid().ToString("N"));
        await ExecuteLocalSwapUpdateAsync(
            "本地包",
            (_, token) => SelfUpdater.ExtractAndVerifyPackageAsync(dialog.FileName, stagingDir, current, null, null, allowSameVersion: false, token),
            stagingDir);
    }
    private async Task ExecuteLocalSwapUpdateAsync(
        string targetLabel,
        Func<IProgress<double>, CancellationToken, Task<StagedUpdate>> stagePackage,
        string? cleanupDirOnFailure = null)
    {
        if (busy) { Notice("当前正在执行部署或网络操作，请等待完成后再更新。"); return; }
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            Notice("当前未从独立 Claudome.exe 启动，无法执行原地文件替换。");
            return;
        }
        var appDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;
        if (SelfUpdater.TryGetPendingUpdateBlocker(appDir, out var preBlockerMsg))
        {
            Notice(preBlockerMsg);
            return;
        }
        var confirm = MessageBox.Show(this,
            $"将验证并应用更新（{targetLabel}），随后自动重启 Claudome。\n\n• 你的虚拟机、磁盘和任务配置会完整保留；\n• 如果当前正在运行受控网络网关，重启期间会暂停网关保护，新版打开后重新连接即可。\n\n是否立即更新并重启？",
            "确认原地更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SetUpdateButtonsEnabled(false);
        updateProgressBar.Visibility = Visibility.Visible;
        updateProgressBar.IsIndeterminate = false;
        updateProgressBar.Value = 0;
        updateStatusText.Text = $"正在下载并校验 {targetLabel}（SHA-256 与版本检查）…";
        StagedUpdate? staged = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var progressReporter = new Progress<double>(pct =>
            {
                updateProgressBar.Value = pct;
                updateStatusText.Text = $"正在准备更新包… {pct:F0}%";
            });
            staged = await stagePackage(progressReporter, cts.Token);
            if (SelfUpdater.TryGetPendingUpdateBlocker(appDir, out var postStageBlocker))
                throw new SetupException(postStageBlocker);
            updateProgressBar.Value = 100;
            updateStatusText.Text = $"校验通过（v{staged.Version}），正在准备重启替换…";

            await BoundaryRuntime.Replace(null, "");
            if (desktopTimer is not null) desktopTimer.Stop();
            SelfUpdater.StartSwapAndRestart(staged, currentExe, Environment.ProcessId, relaunch: true);
            Close();
        }
        catch (Exception ex)
        {
            if (staged is not null) try { Directory.Delete(staged.StagingDirectory, true); } catch { }
            else if (!string.IsNullOrEmpty(cleanupDirOnFailure)) try { Directory.Delete(cleanupDirOnFailure, true); } catch { }
            updateProgressBar.Visibility = Visibility.Collapsed;
            updateStatusText.Text = "更新已取消或校验未通过：" + Redaction.SafeError(ex);
            Notice(updateStatusText.Text);
            SetUpdateButtonsEnabled(true);
        }
    }
    private void ShowReport()
    {
        try
        {
            var path = Paths.Under(root.Text, "acceptance.json");
            if (!File.Exists(path)) throw new SetupException("尚未生成实际验收报告。");
            var reportText = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(reportText);
            var claimedSuccess = (doc.RootElement.TryGetProperty("setupFinished", out var sf) && sf.GetBoolean()) ||
                                 (doc.RootElement.TryGetProperty("browserAcceptance", out var ba) && ba.GetString() == "user-confirmed");
            if (claimedSuccess && (!state.NetworkPassed || state.Protection.Browser.Status != CheckStatus.Passed || (!state.SetupFinished && doc.RootElement.TryGetProperty("setupFinished", out var sf2) && sf2.GetBoolean())))
                throw new SetupException("检测到本地验收报告与当前防护状态不一致（可能已过期或复核未通过），请先重新核验当前防护。");
            Notice(reportText);
        }
        catch (Exception ex) { Notice(Redaction.SafeError(ex)); }
    }
    internal Action<string>? noticeSinkForTests;
    internal Func<SessionState, Secrets, CancellationToken, bool, bool, bool, Task>? runEngineHookForTests;

    private void Notice(string text)
    {
        if (noticeSinkForTests is { } sink)
        {
            sink(text);
            return;
        }
        if (text.Length <= 220 && text.Count(c => c == '\n') < 6)
        {
            MessageBox.Show(this, text, ProductProfile.WindowTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ShowDecisionDialog(BuildNoticeDialog(text, isModal: true));
    }

    private Window BuildNoticeDialog(string text, bool isModal)
    {
        var dialog = new Window
        {
            Title = isModal ? ProductProfile.WindowTitle : "安全验真结果",
            Owner = this,
            WindowStyle = isModal ? WindowStyle.SingleBorderWindow : WindowStyle.ToolWindow,
            Width = 560,
            MinWidth = 420,
            MaxWidth = 680,
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 60),
            ResizeMode = ResizeMode.CanResizeWithGrip,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ModalSurface,
            Foreground = Ink,
            FontFamily = FontFamily,
            ShowInTaskbar = false
        };
        var layout = new Grid { Margin = new Thickness(20, 18, 20, 16) };
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 180),
            Content = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Ink,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            }
        };
        layout.Children.Add(scroll);
        void Dismiss()
        {
            var returnFocus = !isModal && dialog.IsActive;
            dialog.Close();
            if (returnFocus && IsVisible && WindowState != WindowState.Minimized) Activate();
        }

        var ok = Action("确定", (_, _) => Dismiss(), true);
        ok.IsDefault = true;
        ok.IsCancel = isModal;
        if (!isModal)
        {
            dialog.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Escape) return;
                e.Handled = true;
                Dismiss();
            };
        }
        ok.HorizontalAlignment = HorizontalAlignment.Right;
        ok.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(ok, 1);
        layout.Children.Add(ok);
        dialog.Content = layout;
        return dialog;
    }
    private static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private sealed record ChoiceItem(string Id, string Label);
}
