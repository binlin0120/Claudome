using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ClaudeSetup;

public sealed partial class SetupWindow
{
    private (string Name, bool Passed)[] VerifyToolAndDecisionWindowBehavior()
    {
        var mainHandle = new WindowInteropHelper(this).Handle;
        var initialState = WindowState;
        var gpu = new Window { Title = "GPU fixture", Width = 400, Height = 250, ResizeMode = ResizeMode.CanMinimize, ShowActivated = false };
        var disk = new Window { Title = "Shared disk fixture", Width = 400, Height = 250, ShowActivated = false };
        var decision = new Window { Title = "Decision fixture", Owner = this, Width = 400, Height = 250, ResizeMode = ResizeMode.CanResizeWithGrip };
        bool independent = false, restores = false, closes = false, modal = false;
        try
        {
            ShowToolWindow(ToolWindowKind.GpuSharing, gpu);
            ShowToolWindow(ToolWindowKind.SharedDrive, disk);
            IntPtr Handle(Window window) => new WindowInteropHelper(window).Handle;
            int style = GetDecisionWindowStyle(Handle(gpu), WindowStyleIndex);
            independent = gpu.Owner is null && disk.Owner is null && gpu.ShowInTaskbar && disk.ShowInTaskbar &&
                IsTestWindowEnabled(mainHandle) && (style & MinimizeBoxStyle) != 0;
            const int systemCommand = 0x0112;
            var minimize = new IntPtr(0xF020);
            SendTestWindowMessage(Handle(gpu), systemCommand, minimize, IntPtr.Zero);
            SendTestWindowMessage(Handle(disk), systemCommand, minimize, IntPtr.Zero);
            independent &= gpu.WindowState == WindowState.Minimized && disk.WindowState == WindowState.Minimized && WindowState == initialState;
            restores = ActivateToolWindow(ToolWindowKind.GpuSharing) && ActivateToolWindow(ToolWindowKind.SharedDrive) &&
                gpu.WindowState == WindowState.Normal && disk.WindowState == WindowState.Normal && toolWindows.Count == 2;
            CloseDesktopToolWindows();
            closes = !gpu.IsVisible && !disk.IsVisible && toolWindows.Count == 0;

            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    var handle = Handle(decision);
                    var decisionStyle = GetDecisionWindowStyle(handle, WindowStyleIndex);
                    SendTestWindowMessage(handle, systemCommand, minimize, IntPtr.Zero);
                    modal = !IsTestWindowEnabled(mainHandle) && (decisionStyle & MinimizeBoxStyle) == 0 &&
                        (decisionStyle & 0x00040000) != 0 && decision.WindowState == WindowState.Normal && WindowState == initialState;
                }
                finally { decision.DialogResult = false; }
            }));
            var cancelled = ShowDecisionDialog(decision) == false; // The nested dialog loop runs the callback.
            modal &= cancelled;
            modal &= IsTestWindowEnabled(mainHandle);
        }
        finally { CloseDesktopToolWindows(); }
        return
        [
            ("sharing-windows-minimize-independently-and-leave-main-window-enabled", independent),
            ("sharing-window-entry-restores-the-existing-window", restores),
            ("leaving-the-desktop-closes-its-modeless-tools", closes),
            ("resizable-decision-window-keeps-modal-confirmation-without-minimizing", modal)
        ];
    }

    private async Task<(string Name, bool Passed)[]> VerifyProtectionResultWindowBehavior()
    {
        const string report = "验真结果测试\n宿主网络状态\n1. 防护与运行配置\n2. 来宾出口\n3. DNS 与旁路\n4. 断线阻断与恢复\n手动浏览器出口确认";
        var ownerHandle = new WindowInteropHelper(this).Handle;
        var originalState = WindowState;
        var results = new List<(string, bool)>();
        try
        {
            foreach (var state in new[] { WindowState.Normal, WindowState.Maximized })
            {
                WindowState = state;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var existing = OwnedWindows.Cast<Window>().ToHashSet();
                Window? result = null;
                bool ownerEnabled = false, sawMinimize = false;
                var source = HwndSource.FromHwnd(ownerHandle);
                IntPtr WatchOwner(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
                {
                    if ((message == 0x0112 && (wParam.ToInt64() & 0xFFF0) == 0xF020) ||
                        (message == 0x0005 && wParam.ToInt64() == 1)) sawMinimize = true;
                    return IntPtr.Zero;
                }
                source.AddHook(WatchOwner);
                try
                {
                    var click = Dispatcher.InvokeAsync(() =>
                    {
                        result = OwnedWindows.Cast<Window>().Single(w => !existing.Contains(w));
                        try
                        {
                            ownerEnabled = IsTestWindowEnabled(ownerHandle);
                            var confirm = Descendants<Button>(result).Single(b => b.Content as string == "确定");
                            ((IInvokeProvider)new ButtonAutomationPeer(confirm)).Invoke();
                        }
                        catch
                        {
                            result.Close();
                            throw;
                        }
                    }, DispatcherPriority.ApplicationIdle);
                    ShowProtectionResult(report);
                    await click;
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    results.Add(($"protection-result-keeps-owner-enabled-{state}", ownerEnabled));
                    results.Add(($"protection-result-ok-closes-only-report-and-preserves-owner-{state}",
                        result is { IsVisible: false } && IsVisible && WindowState == state && !IsTestWindowIconic(ownerHandle) && !sawMinimize));
                }
                finally
                {
                    source.RemoveHook(WatchOwner);
                    if (result is { IsVisible: true }) result.Close();
                }
            }
        }
        finally { WindowState = originalState; }
        return results.ToArray();
    }

    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsTestWindowIconic(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "IsWindowEnabled")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsTestWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendTestWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
}
