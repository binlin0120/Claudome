using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ClaudeSetup;

public sealed partial class SetupWindow
{
    private enum ToolWindowKind { GpuSharing, SharedDrive, Licenses }
    private readonly Dictionary<ToolWindowKind, Window> toolWindows = new();
    private bool preparingSharedDrive;
    private bool SharingOperationActive => changingGpuSharing || preparingSharedDrive;

    private bool ActivateToolWindow(ToolWindowKind kind)
    {
        if (!toolWindows.TryGetValue(kind, out var window)) return false;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        return true;
    }

    private void ShowToolWindow(ToolWindowKind kind, Window window)
    {
        window.ShowInTaskbar = true;
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        toolWindows.Add(kind, window);
        window.Closed += (_, _) => toolWindows.Remove(kind);
        try { window.Show(); }
        catch { toolWindows.Remove(kind); throw; }
    }

    private void CloseDesktopToolWindows()
    {
        if (toolWindows.TryGetValue(ToolWindowKind.GpuSharing, out var gpu)) gpu.Close();
        if (toolWindows.TryGetValue(ToolWindowKind.SharedDrive, out var drive)) drive.Close();
    }

    private void CloseToolWindows()
    {
        foreach (var window in toolWindows.Values.ToArray()) window.Close();
    }

    // Keep the native main caption responsive while a sharing change owns the active task.
    private void UpdateSharingOperationUi() => ContentRoot.IsEnabled = !SharingOperationActive;

    // Decision dialogs still require a response. Preserve their sizing grip when present,
    // but keep Windows from minimizing the disabled owner through the modal window.
    private static bool? ShowDecisionDialog(Window dialog)
    {
        if (dialog.ResizeMode == ResizeMode.NoResize) return dialog.ShowDialog();
        dialog.ShowInTaskbar = false;
        HwndSource? source = null;
        void OnWindowCreated(object? sender, EventArgs args)
        {
            var handle = new WindowInteropHelper(dialog).Handle;
            int style = GetDecisionWindowStyle(handle, WindowStyleIndex);
            if ((style & MinimizeBoxStyle) != 0)
            {
                SetDecisionWindowStyle(handle, WindowStyleIndex, style & ~MinimizeBoxStyle);
                RefreshDecisionWindowFrame(handle, IntPtr.Zero, 0, 0, 0, 0, RefreshFrameFlags);
            }
            source = HwndSource.FromHwnd(handle);
            source?.AddHook(SuppressDecisionWindowMinimize);
        }
        dialog.SourceInitialized += OnWindowCreated;
        try { return dialog.ShowDialog(); }
        finally
        {
            dialog.SourceInitialized -= OnWindowCreated;
            if (source is { IsDisposed: false }) source.RemoveHook(SuppressDecisionWindowMinimize);
        }
    }

    private const int WindowStyleIndex = -16;
    private const int MinimizeBoxStyle = 0x00020000;
    private const uint RefreshFrameFlags = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020; // No size, move, Z-order, or activation.
    private static IntPtr SuppressDecisionWindowMinimize(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int systemCommand = 0x0112;
        const int minimize = 0xF020;
        if (msg == systemCommand && (wParam.ToInt64() & 0xFFF0) == minimize) handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetDecisionWindowStyle(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetDecisionWindowStyle(IntPtr window, int index, int style);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RefreshDecisionWindowFrame(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
}
