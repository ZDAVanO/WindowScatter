namespace WindowScatter;

internal static class MinimizedRow
{
    internal const double LabelWidth = 110;

    public static List<WindowLayout> Calculate(List<WindowInfo> windows, ThumbRect area, double dpi,
        bool titles, WindowInfo? center)
    {
        var row = windows.Where(w => w.IsMinimized).OrderBy(w => w.FrameRect.Left).ToList();
        var slots = Arrange(row, ref area, dpi, titles);
        var regular = windows.FindAll(w => !w.IsMinimized);
        var result = WindowLayoutCalculator.Calculate(regular, area, dpi, titles, center);
        result.AddRange(slots);
        return result;
    }

    // All dimensions are monitor-local physical pixels. Return the remaining area to the scatter.
    internal static List<WindowLayout> Arrange(List<WindowInfo> row, ref ThumbRect area, double dpi, bool titles)
    {
        var slots = new List<WindowLayout>();
        if (row.Count == 0) return slots;

        double margin = 18 * dpi;
        double cell = (area.W - 2 * margin) / row.Count;
        double gap = Math.Min(24 * dpi, cell * 0.3);
        double width = Math.Min(240 * dpi, cell - gap);
        double height = Math.Min(160 * dpi, area.H * 0.16);
        height = Math.Min(height, row.Max(w => width * w.Height / w.Width));
        double bottom = titles && width >= LabelWidth * dpi ? 46 * dpi : margin;
        double x = area.CenterX - (row.Count * (width + gap) - gap) / 2;
        double y = area.Y + area.H - bottom - height;
        foreach (var win in row)
        {
            win.InMinimizedRow = true;
            double scale = Math.Min(width / win.Width, height / win.Height);
            double w = win.Width * scale, h = win.Height * scale;
            slots.Add(new WindowLayout
            {
                Window = win, Width = w, Height = h,
                X = x + (width - w) / 2, Y = y + (height - h) / 2,
            });
            x += width + gap;
        }
        area.H = y - area.Y - 22 * dpi;
        return slots;
    }
}
