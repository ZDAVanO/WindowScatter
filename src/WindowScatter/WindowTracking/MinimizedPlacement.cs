using System.Runtime.InteropServices;
using static WindowScatter.Win32Interop;

namespace WindowScatter;

internal static class MinimizedPlacement
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int Length, Flags, ShowCmd;
        public POINT MinPosition, MaxPosition;
        public RECT NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    public static bool TryGetFrame(IntPtr hwnd, MonitorHelper.MonitorBounds monitor, bool toolWindow, out RECT frame)
    {
        frame = default;
        // Windows uses the pre-minimize rectangle, even for a maximized window.
        if (MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) != monitor.Handle) return false;
        var placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        var normal = GetWindowPlacement(hwnd, ref placement) ? placement.NormalPosition : default;
        frame = ScreenFrame(normal, monitor, toolWindow);
        return true;
    }

    internal static RECT ScreenFrame(RECT normal, MonitorHelper.MonitorBounds monitor, bool toolWindow)
    {
        var work = monitor.WorkArea;
        // Normal positions use workspace coordinates except for tool windows.
        int x = normal.Left + (toolWindow ? 0 : (int)work.X);
        int y = normal.Top + (toolWindow ? 0 : (int)work.Y);
        int w = normal.Width, h = normal.Height;
        if (w <= 0 || h <= 0 || x >= monitor.Right || y >= monitor.Bottom ||
            x + w <= monitor.Left || y + h <= monitor.Top)
        {
            // Missing placement or a restore rectangle on a disconnected display.
            w = (int)(work.W * 0.6);
            h = (int)(work.H * 0.6);
            x = monitor.Left + (int)(work.CenterX - w / 2.0);
            y = monitor.Top + (int)(work.CenterY - h / 2.0);
        }
        return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }
}
