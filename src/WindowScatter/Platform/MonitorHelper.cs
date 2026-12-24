using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static WindowScatter.Win32Interop;

namespace WindowScatter
{
    internal static class MonitorHelper
    {
        public sealed class MonitorBounds
        {
            public IntPtr Handle { get; init; }
            public int Left { get; init; }
            public int Top { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public bool IsPrimary { get; init; }

            /// <summary>
            /// The part of the monitor not covered by a docked (always-visible) taskbar,
            /// relative to the monitor. Equal to the whole monitor with auto-hide on.
            /// </summary>
            public ThumbRect WorkArea { get; init; }

            public int Right => Left + Width;
            public int Bottom => Top + Height;

            public RECT ToLocal(RECT frame) => new RECT
            {
                Left = frame.Left - Left,
                Top = frame.Top - Top,
                Right = frame.Right - Left,
                Bottom = frame.Bottom - Top
            };

            public override string ToString() =>
                $"Monitor: {Width}x{Height} at ({Left},{Top}){(IsPrimary ? " [PRIMARY]" : "")}";
        }

        // The first overlay takes focus and stays on the monitor under the cursor.
        public static List<MonitorBounds> GetOverviewMonitors(POINT cursor, bool all)
        {
            var monitors = new List<MonitorBounds> { GetMonitorFromPoint(cursor.X, cursor.Y) };
            if (all)
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (handle, _, _, _) =>
                {
                    if (handle != monitors[0].Handle)
                    {
                        var monitor = GetMonitorBounds(handle);
                        if (monitor.Handle != IntPtr.Zero) monitors.Add(monitor);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            return monitors;
        }

        public static MonitorBounds GetMonitorFromCursor()
        {
            return GetCursorPos(out POINT p) ? GetMonitorFromPoint(p.X, p.Y) : GetPrimaryMonitor();
        }

        public static MonitorBounds GetMonitorFromPoint(int x, int y)
        {
            return GetMonitorBounds(MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST));
        }

        public static MonitorBounds GetPrimaryMonitor()
        {
            return GetMonitorBounds(MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY));
        }

        /// <summary>
        /// Effective DPI scale (dpi/96) of a monitor. Win32/DWM coordinates are
        /// physical pixels; WPF works in DIPs. Returns 1.0 when unknown.
        /// </summary>
        public static double GetDpiScaleForMonitor(MonitorBounds monitor)
        {
            try
            {
                IntPtr h = monitor.Handle;
                if (h == IntPtr.Zero)
                    h = MonitorFromPoint(new POINT { X = monitor.Left + monitor.Width / 2, Y = monitor.Top + monitor.Height / 2 }, MONITOR_DEFAULTTONEAREST);
                if (h != IntPtr.Zero && GetDpiForMonitor(h, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                    return dpiX / 96.0;
            }
            catch (Exception ex) // EntryPointNotFoundException before Windows 8.1
            {
                Log.Error("Reading monitor DPI, assuming 100%", ex);
            }
            return 1.0;
        }

        /// <summary>Refresh interval of a monitor in ms (16.67 for 60Hz); 60Hz if unknown.</summary>
        public static double GetRefreshPeriodMs(MonitorBounds monitor)
        {
            try
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = string.Empty };
                if (monitor.Handle != IntPtr.Zero && GetMonitorInfoEx(monitor.Handle, ref info))
                {
                    var mode = new DEVMODE { dmDeviceName = string.Empty, dmFormName = string.Empty, dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                    // 0 or 1 means "hardware default", i.e. unknown.
                    if (EnumDisplaySettings(info.szDevice, ENUM_CURRENT_SETTINGS, ref mode) && mode.dmDisplayFrequency > 1)
                        return 1000.0 / mode.dmDisplayFrequency;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Reading the refresh rate, assuming 60 Hz", ex);
            }
            return 1000.0 / 60;
        }

        private static MonitorBounds GetMonitorBounds(IntPtr hMonitor)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor, ref info))
            {
                return new MonitorBounds
                {
                    Handle = hMonitor,
                    Left = info.rcMonitor.Left,
                    Top = info.rcMonitor.Top,
                    Width = info.rcMonitor.Width,
                    Height = info.rcMonitor.Height,
                    IsPrimary = (info.dwFlags & 0x1) != 0,
                    WorkArea = info.rcWork.Width > 0 && info.rcWork.Height > 0
                        ? new ThumbRect(info.rcWork.Left - info.rcMonitor.Left, info.rcWork.Top - info.rcMonitor.Top, info.rcWork.Width, info.rcWork.Height)
                        : new ThumbRect(0, 0, info.rcMonitor.Width, info.rcMonitor.Height),
                };
            }

            int w = (int)System.Windows.SystemParameters.PrimaryScreenWidth, h = (int)System.Windows.SystemParameters.PrimaryScreenHeight;
            return new MonitorBounds { Width = w, Height = h, IsPrimary = true, WorkArea = new ThumbRect(0, 0, w, h) };
        }

        /// <summary>Assign each window once, even when it straddles a monitor boundary.</summary>
        public static MonitorBounds? FindWindowMonitor(RECT frame, ICollection<MonitorBounds> monitors)
        {
            int cx = frame.Left + frame.Width / 2;
            int cy = frame.Top + frame.Height / 2;
            MonitorBounds? best = null;
            long largest = 0;
            foreach (var m in monitors)
            {
                if (cx >= m.Left && cx < m.Right && cy >= m.Top && cy < m.Bottom) return m;

                // With staggered displays the center can fall in a gap. Keep
                // the existing center-only rule for the cursor-only overview.
                if (monitors.Count == 1) continue;
                int width = Math.Min(frame.Right, m.Right) - Math.Max(frame.Left, m.Left);
                int height = Math.Min(frame.Bottom, m.Bottom) - Math.Max(frame.Top, m.Top);
                if (width <= 0 || height <= 0) continue;
                long area = (long)width * height;
                if (area > largest)
                {
                    best = m;
                    largest = area;
                }
            }
            return best;
        }
    }
}
