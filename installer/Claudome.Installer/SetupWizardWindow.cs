using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClaudeSetup;
using Microsoft.Win32;

namespace ClaudomeInstaller;

public sealed class SetupWizardWindow : Window
{
    private static SolidColorBrush Brush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    private static readonly Brush Bg = Brush("#F8F5F1");
    private static readonly Brush Surface = Brush("#FFFFFF");
    private static readonly Brush Ink = Brush("#181512");
    private static readonly Brush Muted = Brush("#5E544C");
    private static readonly Brush Line = Brush("#E3D9CE");
    private static readonly Brush Accent = Brush("#C9643B");
    private static readonly Brush Pale = Brush("#FBF0E8");

    private readonly EmbeddedPayloadMetadata metadata;
    private readonly MigrationHostCheck hostCheck;
    private DiscoveryReport discovery;
    private DiscoveredInstallation? selectedCandidate;
    private InstallerActionKind currentAction;
    private bool installToNewCopyMode;
    private bool busy;
    private CancellationTokenSource? cts;

    private readonly TextBlock headerSubtitle;
    private readonly Border statusBanner;
    private readonly TextBlock statusBannerText;
    private readonly Border candidateSection;
    private readonly ComboBox candidateCombo;
    private readonly TextBlock candidateDetailText;
    private readonly TextBox dirInput;
    private readonly Button browseDirBtn;
    private readonly Button locateExistingBtn;
    private readonly Button switchNewCopyBtn;
    private readonly CheckBox startMenuCheck;
    private readonly CheckBox desktopShortcutCheck;
    private readonly CheckBox launchAfterCheck;
    private readonly ProgressBar progressBar;
    private readonly TextBlock progressLabel;
    private readonly Button primaryBtn;
    private readonly Button secondaryBtn;
    private readonly Button cancelBtn;

    public SetupWizardWindow()
    {
        metadata = PayloadLoader.LoadMetadata();
        hostCheck = InstallationManager.EvaluateCurrentWindowsHost();
        discovery = InstallationManager.DiscoverInstallations();

        Title = $"Claudome 安装程序 (v{metadata.Version})";
        Width = 660;
        Height = 620;
        MinWidth = 600;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Bg;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var rootGrid = new Grid { Margin = new Thickness(24, 20, 24, 20) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var headerStack = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        headerStack.Children.Add(new TextBlock
        {
            Text = $"Claudome  v{metadata.Version}",
            FontSize = 24,
            FontWeight = FontWeights.Bold,
            Foreground = Ink
        });
        headerSubtitle = new TextBlock
        {
            Text = "给 Claude 一个独立的安全工作区 · 仅安装或维护主机程序，不会重装虚拟机或改动已有任务与虚拟磁盘。",
            FontSize = 12,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        headerStack.Children.Add(headerSubtitle);
        rootGrid.Children.Add(headerStack);

        // Scrollable Body
        var bodyStack = new StackPanel();

        statusBannerText = new TextBlock
        {
            FontSize = 12,
            Foreground = Ink,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19
        };
        statusBanner = new Border
        {
            Background = Pale,
            BorderBrush = Accent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = statusBannerText
        };
        bodyStack.Children.Add(statusBanner);

        // Existing installations selector
        candidateCombo = new ComboBox { FontSize = 12.5, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 4, 0, 6) };
        candidateCombo.SelectionChanged += (_, _) =>
        {
            if (candidateCombo.SelectedItem is CandidateItem item)
            {
                selectedCandidate = item.Install;
                installToNewCopyMode = false;
                RefreshModeUi();
            }
        };
        candidateDetailText = new TextBlock { FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
        locateExistingBtn = MakeButton("定位现有 Claudome.exe / 文件夹…", (_, _) => LocateExistingProgram());
        switchNewCopyBtn = MakeButton("改为全新安装到其他目录", (_, _) => SwitchToFreshInstallDirectory());
        var candButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        candButtons.Children.Add(locateExistingBtn);
        candButtons.Children.Add(switchNewCopyBtn);

        candidateSection = MakeCard(
            "检测到的本机 Claudome 副本",
            candidateCombo,
            candidateDetailText,
            candButtons);
        bodyStack.Children.Add(candidateSection);

        // Install directory card
        dirInput = new TextBox
        {
            FontSize = 13,
            Padding = new Thickness(10, 7, 10, 7),
            Background = Surface,
            BorderBrush = Line,
            Foreground = Ink,
            Text = InstallationManager.DefaultInstallDirectory
        };
        browseDirBtn = MakeButton("浏览目录…", (_, _) => BrowseInstallDirectory());
        var dirRow = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dirRow.Children.Add(dirInput);
        browseDirBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(browseDirBtn, 1);
        dirRow.Children.Add(browseDirBtn);

        var dirHint = new TextBlock
        {
            Text = "默认当前用户目录，也可选择 D 盘等可写本地目录。程序安装目录与任务及虚拟磁盘目录分别管理；受保护或无写入权限的目录会在写入前提示重新选择。",
            FontSize = 11.5,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap
        };
        bodyStack.Children.Add(MakeCard("程序安装目录", dirRow, dirHint));

        // Options card
        startMenuCheck = new CheckBox { Content = "创建开始菜单入口（Claudome）", IsChecked = true, FontSize = 12.5, Foreground = Ink, Margin = new Thickness(0, 2, 0, 6) };
        desktopShortcutCheck = new CheckBox { Content = "创建桌面快捷方式（Claudome）", IsChecked = false, FontSize = 12.5, Foreground = Ink, Margin = new Thickness(0, 0, 0, 6) };
        launchAfterCheck = new CheckBox { Content = "完成后启动 Claudome（仅打开主程序，不会自动新建虚拟机）", IsChecked = true, FontSize = 12.5, Foreground = Ink };
        bodyStack.Children.Add(MakeCard("快捷方式与启动选项", startMenuCheck, desktopShortcutCheck, launchAfterCheck));

        // Progress area
        progressBar = new ProgressBar { Height = 7, Minimum = 0, Maximum = 100, Foreground = Accent, Margin = new Thickness(0, 4, 0, 6), Visibility = Visibility.Collapsed };
        progressLabel = new TextBlock { FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
        bodyStack.Children.Add(progressBar);
        bodyStack.Children.Add(progressLabel);

        var scroll = new ScrollViewer { Content = bodyStack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);
        rootGrid.Children.Add(scroll);

        // Footer buttons
        primaryBtn = MakeButton("开始安装", async (_, _) => await RunPrimaryActionAsync(), primary: true);
        secondaryBtn = MakeButton("修复程序文件", async (_, _) => await RunSecondaryActionAsync());
        cancelBtn = MakeButton("取消", (_, _) => HandleCancelOrClose());
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        footer.Children.Add(secondaryBtn);
        footer.Children.Add(primaryBtn);
        footer.Children.Add(cancelBtn);
        Grid.SetRow(footer, 2);
        rootGrid.Children.Add(footer);

        Content = rootGrid;
        Closing += (_, e) =>
        {
            if (busy)
            {
                cts?.Cancel();
                e.Cancel = true;
                progressLabel.Text = "正在安全取消并回退，请稍候…";
            }
        };

        BindDiscovery();
    }

    private sealed record CandidateItem(DiscoveredInstallation Install)
    {
        public override string ToString()
        {
            var chan = Install.Kind == InstallationCandidateKind.HyperVStandalone ? "独立专线版" : "旧多线路版";
            var reg = Install.IsRegistered ? " · 已登记" : " · ZIP/未登记";
            return $"[{chan} v{Install.Version}{reg}] {Install.DirectoryPath}";
        }
    }

    private void BindDiscovery()
    {
        candidateCombo.Items.Clear();
        foreach (var cand in discovery.Candidates)
            candidateCombo.Items.Add(new CandidateItem(cand));

        if (candidateCombo.Items.Count > 0)
        {
            candidateCombo.SelectedIndex = 0;
            selectedCandidate = discovery.Candidates[0];
        }
        else
        {
            selectedCandidate = null;
        }
        RefreshModeUi();
    }

    private void RefreshModeUi()
    {
        currentAction = installToNewCopyMode
            ? (hostCheck.IsEligible ? InstallerActionKind.FreshInstall : InstallerActionKind.HostIneligible)
            : InstallationManager.DetermineAction(selectedCandidate, metadata.Version, hostCheck);

        candidateCombo.Visibility = discovery.Candidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        switchNewCopyBtn.Visibility = selectedCandidate is not null && !installToNewCopyMode ? Visibility.Visible : Visibility.Collapsed;

        secondaryBtn.Visibility = Visibility.Collapsed;
        primaryBtn.IsEnabled = !busy;
        dirInput.IsReadOnly = false;
        browseDirBtn.IsEnabled = !busy;

        if (!hostCheck.IsEligible)
        {
            statusBannerText.Text = $"⚠ 宿主机环境不满足要求：{hostCheck.BlockReason}\n{hostCheck.Guidance}";
            primaryBtn.Content = "无法继续安装";
            primaryBtn.IsEnabled = false;
            cancelBtn.Content = "退出";
            dirInput.IsReadOnly = true;
            browseDirBtn.IsEnabled = false;
            return;
        }

        if (InstallationManager.HasInterruptedSetup(selectedCandidate?.DirectoryPath ?? dirInput.Text.Trim()))
        {
            statusBannerText.Text = "检测到上次安装未完成。恢复原程序后再继续维护。";
            primaryBtn.Content = "恢复上次安装";
            cancelBtn.Content = "退出";
            dirInput.IsReadOnly = selectedCandidate is not null;
            if (selectedCandidate is not null) dirInput.Text = selectedCandidate.DirectoryPath;
            return;
        }

        switch (currentAction)
        {
            case InstallerActionKind.FreshInstall:
                if (discovery.HasStaleRegistration)
                {
                    statusBannerText.Text = $"检测到先前登记的安装路径已失效（{discovery.StaleRegisteredDirectory}）。如您已手动移动程序，可点击「定位现有 Claudome.exe / 文件夹…」接管；否则可直接选择目录重新安装并修复登记。";
                }
                else if (installToNewCopyMode)
                {
                    statusBannerText.Text = "您选择了全新安装到独立目录。请注意：若保留两个安装目录，本安装器将更新默认的「Claudome」开始菜单快捷方式指向本次新目录，原目录任务与磁盘不受影响。";
                }
                else
                {
                    statusBannerText.Text = "欢迎安装 Claudome。安装器将在所选目录写入程序、快速开始与许可文件，并建立开始菜单入口与 Windows 应用列表卸载项；安装完成后不会自动新建虚拟机。如果您之前使用过 ZIP 解压版，可先点击「定位现有 Claudome.exe / 文件夹…」直接接管升级。";
                }
                candidateDetailText.Text = discovery.Candidates.Count == 0
                    ? "未自动检测到已有 Claudome 程序。如您正在使用任意位置的 ZIP 解压版，请点击下方按钮定位。"
                    : "已切换到全新安装模式；随时可在上方下拉框切回维护现有副本。";
                primaryBtn.Content = "开始安装";
                cancelBtn.Content = "取消";
                break;

            case InstallerActionKind.UpgradeExisting:
                dirInput.Text = selectedCandidate!.DirectoryPath;
                dirInput.IsReadOnly = true;
                browseDirBtn.IsEnabled = false;
                var zipNote = selectedCandidate.IsRegistered
                    ? $"检测到已安装的 Claudome v{selectedCandidate.Version}，将原地升级到 v{metadata.Version}。"
                    : $"已识别 ZIP 解压版 Claudome v{selectedCandidate.Version}（来源：{selectedCandidate.DiscoverySource}），将在原目录原地升级到 v{metadata.Version} 并补齐安装登记与快捷方式。";
                var mixedNote = selectedCandidate.IsMixedWithWorkspaceData
                    ? "\n检测到该目录同时存放了任务数据：升级与后续卸载将严格仅处理程序文件，绝不清空或移动任务与虚拟磁盘。"
                    : "";
                statusBannerText.Text = zipNote + "\n原有配置、任务列表、虚拟磁盘路径和以后软件内在线更新能力全部保留。" + mixedNote;
                candidateDetailText.Text = $"当前选中：{selectedCandidate.ExePath}（v{selectedCandidate.Version} · 专线通道）";
                primaryBtn.Content = $"升级现有 Claudome (v{selectedCandidate.Version} → v{metadata.Version})";
                cancelBtn.Content = "取消";
                break;

            case InstallerActionKind.SameVersionMaintenance:
                dirInput.Text = selectedCandidate!.DirectoryPath;
                dirInput.IsReadOnly = true;
                browseDirBtn.IsEnabled = false;
                statusBannerText.Text = $"当前目录已安装 Claudome v{metadata.Version}。您可以直接打开主程序，或选择「修复程序文件」（仅重新校验并修复随包程序文件，绝不重置配置、不改动来宾防火墙、不删除迁移备份或任务）。";
                candidateDetailText.Text = $"当前选中：{selectedCandidate.ExePath}（已安装同版本 v{selectedCandidate.Version}）";
                primaryBtn.Content = "打开 Claudome";
                secondaryBtn.Content = "修复程序文件";
                secondaryBtn.Visibility = Visibility.Visible;
                cancelBtn.Content = "取消";
                break;

            case InstallerActionKind.NewerAlreadyInstalled:
                dirInput.Text = selectedCandidate!.DirectoryPath;
                dirInput.IsReadOnly = true;
                browseDirBtn.IsEnabled = false;
                statusBannerText.Text = $"检测到目标目录已安装更新版本的 Claudome（v{selectedCandidate.Version}），高于当前安装器版本（v{metadata.Version}）。为保护现有程序与配置，安装器不会自动降级，也不会用旧包覆盖修复新版本。";
                candidateDetailText.Text = $"当前选中：{selectedCandidate.ExePath}（v{selectedCandidate.Version} > v{metadata.Version}）";
                primaryBtn.Content = "打开 Claudome";
                cancelBtn.Content = "退出";
                break;

            case InstallerActionKind.LegacyMigrationRequired:
                dirInput.Text = selectedCandidate!.DirectoryPath;
                dirInput.IsReadOnly = true;
                browseDirBtn.IsEnabled = false;
                statusBannerText.Text = $"检测到旧多线路版 Claudome v{selectedCandidate.Version}。安装器不会直接覆盖旧版，而是执行完整的「旧版迁移到专线版」流程：宿主机预检 → 明确确认 → 完整备份旧版并保留旧版启动与回退入口（VirtualBox/VMware 任务继续可用）→ 原地升级到 v{metadata.Version} 并登记快捷方式。";
                candidateDetailText.Text = $"当前选中旧版目录：{selectedCandidate.DirectoryPath}（v{selectedCandidate.Version} · 多线路版）";
                primaryBtn.Content = $"开始旧版迁移并升级到 v{metadata.Version}";
                cancelBtn.Content = "取消";
                break;
        }
    }

    private void BrowseInstallDirectory()
    {
        var dialog = new OpenFolderDialog { Title = "选择 Claudome 程序安装目录" };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            var chosen = dialog.FolderName;
            // Check if the chosen directory already holds a Claudome binary!
            var inspected = InstallationManager.InspectCandidateDirectory(chosen, "用户手动选择目录");
            if (inspected is not null && inspected.Kind != InstallationCandidateKind.UnrelatedExecutable)
            {
                if (!discovery.Candidates.Any(c => string.Equals(c.DirectoryPath, inspected.DirectoryPath, StringComparison.OrdinalIgnoreCase)))
                {
                    discovery.Candidates.Add(inspected);
                    candidateCombo.Items.Add(new CandidateItem(inspected));
                }
                selectedCandidate = inspected;
                installToNewCopyMode = false;
                for (var i = 0; i < candidateCombo.Items.Count; i++)
                {
                    if (candidateCombo.Items[i] is CandidateItem ci &&
                        string.Equals(ci.Install.DirectoryPath, inspected.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                    {
                        candidateCombo.SelectedIndex = i;
                        break;
                    }
                }
                RefreshModeUi();
                return;
            }
            dirInput.Text = chosen;
        }
    }

    private void LocateExistingProgram()
    {
        var dialog = new OpenFileDialog
        {
            Title = "定位现有的 Claudome.exe",
            Filter = "Claudome 主程序 (Claudome.exe)|Claudome.exe|可执行文件 (*.exe)|*.exe"
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        var inspected = InstallationManager.InspectCandidateDirectory(dialog.FileName, "用户手动定位");
        if (inspected is null || inspected.Kind == InstallationCandidateKind.UnrelatedExecutable)
        {
            MessageBox.Show(this,
                $"所选文件未通过 Claudome 产品身份核验（{dialog.FileName}），不是有效的 Claudome 程序，不会对其覆盖或关闭。",
                "未能识别 Claudome 程序", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!discovery.Candidates.Any(c => string.Equals(c.DirectoryPath, inspected.DirectoryPath, StringComparison.OrdinalIgnoreCase)))
        {
            discovery.Candidates.Add(inspected);
            candidateCombo.Items.Add(new CandidateItem(inspected));
        }
        selectedCandidate = inspected;
        installToNewCopyMode = false;
        for (var i = 0; i < candidateCombo.Items.Count; i++)
        {
            if (candidateCombo.Items[i] is CandidateItem ci &&
                string.Equals(ci.Install.DirectoryPath, inspected.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            {
                candidateCombo.SelectedIndex = i;
                break;
            }
        }
        RefreshModeUi();
    }

    private void SwitchToFreshInstallDirectory()
    {
        if (selectedCandidate?.Kind == InstallationCandidateKind.LegacyMultiPlatform)
        {
            var choice = MessageBox.Show(this,
                "您当前选中了旧多线路版 Claudome。\n\n" +
                "• 点击「是」：另选新目录全新安装新版 Claudome（保留旧版目录不迁移，您可分别使用两个入口）\n" +
                "• 点击「否」：返回继续原地「旧版迁移」（自动备份旧版并原地升级）",
                "迁移或另建新目录", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (choice != MessageBoxResult.Yes) return;
        }
        installToNewCopyMode = true;
        dirInput.Text = InstallationManager.DefaultInstallDirectory;
        RefreshModeUi();
    }

    private async Task RunPrimaryActionAsync()
    {
        if (busy || !hostCheck.IsEligible) return;
        if (InstallationManager.HasInterruptedSetup(dirInput.Text.Trim()))
        {
            await RunInstallOrUpgradeAsync(isRepair: true);
            return;
        }
        if (currentAction is InstallerActionKind.SameVersionMaintenance or InstallerActionKind.NewerAlreadyInstalled)
        {
            LaunchClaudomeAndClose(selectedCandidate!.ExePath);
            return;
        }
        if (currentAction == InstallerActionKind.LegacyMigrationRequired)
        {
            await RunLegacyMigrationAsync();
            return;
        }
        await RunInstallOrUpgradeAsync(isRepair: false);
    }

    private async Task RunSecondaryActionAsync()
    {
        if (busy) return;
        if (currentAction == InstallerActionKind.SameVersionMaintenance)
            await RunInstallOrUpgradeAsync(isRepair: true);
    }

    private async Task RunInstallOrUpgradeAsync(bool isRepair)
    {
        var targetDir = dirInput.Text.Trim();
        try
        {
            InstallationManager.VerifyDirectoryWritable(targetDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "目录不可写", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (currentAction == InstallerActionKind.UpgradeExisting || isRepair)
        {
            var label = isRepair ? "修复" : "升级";
            var msg = $"即将{label}目标目录：{targetDir}\n" +
                      $"目标版本：Claudome v{metadata.Version}\n\n" +
                      "• 仅更新/修复程序文件与快捷方式\n" +
                      "• 完整保留所有用户配置、任务、虚拟机、虚拟磁盘与旧版迁移备份\n\n确认继续吗？";
            if (MessageBox.Show(this, msg, $"确认{label} Claudome", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        SetBusy(true, isRepair ? "正在修复 Claudome 程序文件…" : "正在安装 Claudome…");
        cts = new CancellationTokenSource();
        try
        {
            using var zipStream = PayloadLoader.OpenPayloadZipStream();
            var opts = new InstallOperationOptions(
                TargetDirectory: targetDir,
                CreateStartMenuShortcut: startMenuCheck.IsChecked == true,
                CreateDesktopShortcut: desktopShortcutCheck.IsChecked == true,
                IsRepair: isRepair,
                AdoptExistingZip: selectedCandidate is { IsRegistered: false },
                WriteWindowsRegistry: true);
            var prog = new Progress<string>(msg => Dispatcher.Invoke(() => progressLabel.Text = msg));
            var result = await Task.Run(() =>
                InstallationManager.ExecuteInstallOrUpgradeAsync(zipStream, metadata, opts, prog, cts.Token));

            SetBusy(false, result.Summary);
            MessageBox.Show(this, result.Summary, "Claudome 安装完成", MessageBoxButton.OK, MessageBoxImage.Information);
            if (launchAfterCheck.IsChecked == true)
                LaunchClaudomeAndClose(result.ExePath);
            else
                Close();
        }
        catch (OperationCanceledException ex)
        {
            SetBusy(false, ex.Message);
            MessageBox.Show(this, ex.Message, "已取消安装", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            var msg = Redaction.SafeError(ex);
            SetBusy(false, msg);
            MessageBox.Show(this, msg, "安装未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            cts?.Dispose();
            cts = null;
        }
    }

    private async Task RunLegacyMigrationAsync()
    {
        if (selectedCandidate is null) return;
        SetBusy(true, "正在执行旧版迁移预检与载荷校验…");
        cts = new CancellationTokenSource();
        try
        {
            var legacyDir = selectedCandidate.DirectoryPath;
            var tempZipPath = Path.Combine(Path.GetTempPath(), $"claudome-migrate-payload-{Guid.NewGuid():N}.zip");
            try
            {
                using (var src = PayloadLoader.OpenPayloadZipStream())
                using (var dst = File.Create(tempZipPath))
                    await src.CopyToAsync(dst, cts.Token);

                using var payload = await Task.Run(() =>
                    LegacyMigration.StageHyperVPackageFromZipAsync(tempZipPath, Path.GetTempPath(), metadata.ZipSha256, metadata.ExeSha256, cts.Token));
                var legacyInfo = LegacyMigration.InspectLegacyDirectory(legacyDir);
                var tasks = LegacyMigration.DiscoverLegacyTasks();
                var plan = LegacyMigration.BuildPlan(hostCheck, legacyInfo, payload, tasks);

                SetBusy(false, "请核对旧版迁移计划并确认执行。");
                var confirm = MessageBox.Show(this,
                    plan.FormatSummary() + "\n\n确认执行上述旧版迁移并升级吗？",
                    "确认旧版迁移到专线版", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;

                SetBusy(true, "正在备份旧多线路版并原地升级到 Claudome v" + metadata.Version + "…");
                var migResult = await Task.Run(() => LegacyMigration.ExecuteMigrationAsync(plan, payload, token: cts.Token));

                // Register installation record, shortcuts & Uninstall entry for the newly migrated directory.
                var targetExe = Path.Combine(migResult.TargetDirectory, "Claudome.exe");
                var startShortcut = "";
                var deskShortcut = "";
                if (startMenuCheck.IsChecked == true)
                {
                    Directory.CreateDirectory(InstallationManager.DefaultStartMenuDirectory);
                    startShortcut = Path.Combine(InstallationManager.DefaultStartMenuDirectory, "Claudome.lnk");
                    InstallationManager.CreateWindowsShortcut(startShortcut, targetExe, migResult.TargetDirectory, "Claudome - Claude 独立安全工作区");
                }
                if (desktopShortcutCheck.IsChecked == true)
                {
                    Directory.CreateDirectory(InstallationManager.DefaultDesktopDirectory);
                    deskShortcut = Path.Combine(InstallationManager.DefaultDesktopDirectory, "Claudome.lnk");
                    InstallationManager.CreateWindowsShortcut(deskShortcut, targetExe, migResult.TargetDirectory, "Claudome - Claude 独立安全工作区");
                }
                var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in payload.FileSha256Map) owned[kv.Key] = kv.Value;
                var rec = new InstallationRecord
                {
                    InstallDirectory = migResult.TargetDirectory,
                    ExePath = targetExe,
                    Version = migResult.InstalledVersion,
                    ExeSha256 = migResult.InstalledExeSha256,
                    OwnedFiles = owned,
                    StartMenuShortcutPath = startShortcut,
                    DesktopShortcutPath = deskShortcut,
                    InstalledUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow
                };
                InstallationManager.SaveInstallRecord(rec);
                InstallationManager.WriteWindowsUninstallEntry(rec);

                SetBusy(false, migResult.Summary);
                MessageBox.Show(this, migResult.Summary + "\n\n后续可直接在软件内在线更新，无须重新下载安装器。", "旧版迁移完成", MessageBoxButton.OK, MessageBoxImage.Information);
                if (launchAfterCheck.IsChecked == true)
                    LaunchClaudomeAndClose(targetExe);
                else
                    Close();
            }
            finally
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            var msg = Redaction.SafeError(ex);
            SetBusy(false, msg);
            MessageBox.Show(this, msg, "旧版迁移未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            cts?.Dispose();
            cts = null;
        }
    }

    private void LaunchClaudomeAndClose(string exePath)
    {
        try
        {
            if (File.Exists(exePath))
            {
                Process.Start(new ProcessStartInfo(exePath)
                {
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法自动启动 {exePath}：{ex.Message}", "启动提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Close();
    }

    private void HandleCancelOrClose()
    {
        if (busy)
        {
            cts?.Cancel();
            progressLabel.Text = "已请求取消，正在安全回退…";
            return;
        }
        Close();
    }

    private void SetBusy(bool isBusy, string message)
    {
        busy = isBusy;
        progressBar.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        progressBar.IsIndeterminate = isBusy;
        progressLabel.Text = message;
        primaryBtn.IsEnabled = !isBusy;
        secondaryBtn.IsEnabled = !isBusy;
        browseDirBtn.IsEnabled = !isBusy && !dirInput.IsReadOnly;
        locateExistingBtn.IsEnabled = !isBusy;
        switchNewCopyBtn.IsEnabled = !isBusy;
        candidateCombo.IsEnabled = !isBusy;
        startMenuCheck.IsEnabled = !isBusy;
        desktopShortcutCheck.IsEnabled = !isBusy;
        launchAfterCheck.IsEnabled = !isBusy;
    }

    private static Border MakeCard(string heading, params UIElement[] children)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ink,
            Margin = new Thickness(0, 0, 0, 6)
        });
        foreach (var child in children) stack.Children.Add(child);
        return new Border
        {
            Background = Surface,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack
        };
    }

    private static Button MakeButton(string text, RoutedEventHandler onClick, bool primary = false)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 12.5,
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
            Background = primary ? Accent : Surface,
            Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Accent : Line,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += onClick;
        return btn;
    }
}
