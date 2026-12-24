using System.Text.Json;
using static WindowScatter.Win32Interop;

namespace WindowScatter.Tests;

public class MinimizedWindowTests
{
    [Fact]
    public void Old_settings_exclude_minimized_windows()
    {
        var settings = AppSettings.Parse("{}")!.Normalize();
        Assert.False(settings.IncludeMinimizedWindows);
        Assert.False(settings.ShowMinimizedWindowsInSeparateRow);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Row_preference_survives_but_requires_inclusion(bool include, bool row)
    {
        var settings = new AppSettings
        {
            IncludeMinimizedWindows = include,
            ShowMinimizedWindowsInSeparateRow = row,
        };
        var loaded = AppSettings.Parse(JsonSerializer.Serialize(settings))!.Normalize();
        Assert.Equal(include, loaded.IncludeMinimizedWindows);
        Assert.Equal(row, loaded.ShowMinimizedWindowsInSeparateRow);
        Assert.Equal(include && row, loaded.UseMinimizedRow);
    }

    private static readonly MonitorHelper.MonitorBounds Portrait = new()
    {
        Left = -1080, Top = -400, Width = 1080, Height = 1920,
        WorkArea = new ThumbRect(60, 48, 1020, 1872),
    };

    [Theory]
    [InlineData(false, -940, -252)]
    [InlineData(true, -1000, -300)]
    public void Restore_coordinates_respect_workspace_offsets(bool tool, int x, int y)
    {
        var normal = new RECT { Left = -1000, Top = -300, Right = -200, Bottom = 600 };
        var frame = MinimizedPlacement.ScreenFrame(normal, Portrait, tool);
        Assert.Equal((x, y, 800, 900), (frame.Left, frame.Top, frame.Width, frame.Height));
    }

    [Fact]
    public void Missing_placement_uses_the_assigned_work_area()
    {
        var frame = MinimizedPlacement.ScreenFrame(default, Portrait, false);
        Assert.Same(Portrait, MonitorHelper.FindWindowMonitor(frame, new[] { Portrait }));
        Assert.True(frame.Width > 0 && frame.Height > 0);
    }

    private static WindowInfo Minimized(int index) => new()
    {
        Handle = new IntPtr(index + 1), IsMinimized = true,
        FrameRect = new RECT { Left = index, Right = index + 800, Bottom = 500 },
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preview_shape_wins_without_moving_the_restore_frame(bool separateRow)
    {
        var window = Minimized(0);
        window.FrameRect = new RECT { Left = 100, Top = 50, Right = 1300, Bottom = 950 };
        window.SourceRect = new RECT { Right = 1920, Bottom = 1080 };
        var area = new ThumbRect(0, 0, 1920, 1032);
        var slots = separateRow
            ? MinimizedRow.Calculate([window], area, 1, true, null)
            : WindowLayoutCalculator.Calculate([window], area, 1, true);
        var slot = Assert.Single(slots);
        Assert.Equal(16.0 / 9, slot.Width / slot.Height, 6);
        Assert.Equal((100, 50, 1200, 900), (window.FrameRect.Left, window.FrameRect.Top,
            window.FrameRect.Width, window.FrameRect.Height));
    }

    [Theory]
    [InlineData(true, 0, 1080)]
    [InlineData(true, 1920, 0)]
    [InlineData(false, 1920, 1080)]
    public void Missing_preview_or_regular_window_uses_frame_size(bool minimized, int width, int height)
    {
        var window = Minimized(0);
        window.IsMinimized = minimized;
        window.SourceRect = new RECT { Right = width, Bottom = height };
        Assert.Equal((800, 500), (window.Width, window.Height));
    }

    [Fact]
    public void Regular_windows_keep_priority_at_capacity()
    {
        var regular = Enumerable.Range(0, 28).Select(_ => new WindowInfo()).ToList();
        var minimized = Enumerable.Range(0, 30).Select(Minimized).ToList();
        WindowEnumerator.AppendMinimized(regular, minimized);
        Assert.Equal(WindowEnumerator.MaxWindows, regular.Count);
        Assert.Equal(minimized.Take(2), regular.Where(w => w.IsMinimized));
    }

    [Fact]
    public void Each_monitor_has_its_own_capacity_and_row()
    {
        var primary = Enumerable.Range(0, 29).Select(_ => new WindowInfo()).ToList();
        var secondary = new List<WindowInfo>();
        WindowEnumerator.AppendMinimized(primary, [Minimized(0), Minimized(1)]);
        WindowEnumerator.AppendMinimized(secondary, [Minimized(2), Minimized(3)]);
        var landscape = new ThumbRect(0, 0, 1920, 1032);
        var portrait = Portrait.WorkArea;
        var first = MinimizedRow.Arrange(primary.FindAll(w => w.IsMinimized), ref landscape, 1, true);
        var second = MinimizedRow.Arrange(secondary, ref portrait, 1.5, true);
        Assert.Single(first);
        Assert.Equal(2, second.Count);
        Assert.True(first[0].Y < 1032);
        Assert.True(second[0].Y > 1032);
        Assert.True(landscape.H < portrait.H);
    }

    [Fact]
    public void Empty_row_reserves_nothing()
    {
        var area = Portrait.WorkArea;
        Assert.Empty(MinimizedRow.Arrange([], ref area, 1.5, true));
        Assert.Equal(Portrait.WorkArea, area);
    }

    [Theory]
    [InlineData(1, 1.0, true)]
    [InlineData(6, 1.5, false)]
    [InlineData(30, 2.0, true)]
    public void Minimized_only_row_stays_centered_and_clear_of_taskbar(int count, double dpi, bool titles)
    {
        var area = Portrait.WorkArea;
        var windows = Enumerable.Range(0, count).Select(Minimized).ToList();
        var slots = MinimizedRow.Calculate(windows, area, dpi, titles, null);
        Assert.Equal(count, slots.Count);
        Assert.Equal(area.CenterX, (slots[0].X + slots[^1].X + slots[^1].Width) / 2, 6);
        double end = area.X;
        foreach (var slot in slots)
        {
            Assert.True(slot.X >= end && slot.Width > 0 && slot.Height > 0);
            Assert.Equal(1.6, slot.Width / slot.Height, 6);
            Assert.Equal(slots[0].Y, slot.Y, 6);
            Assert.True(slot.Y > area.CenterY);
            Assert.True(slot.Y + slot.Height + (titles && slot.Width >= 110 * dpi ? 38 : 0) * dpi <= area.Y + area.H);
            end = slot.X + slot.Width;
        }
        Assert.True(end <= area.X + area.W);
    }

    [Fact]
    public void Regular_windows_stay_above_the_row()
    {
        var regular = new WindowInfo { FrameRect = new RECT { Right = 1600, Bottom = 900 } };
        var layouts = MinimizedRow.Calculate([regular, Minimized(0)], new ThumbRect(0, 0, 1920, 1032), 1, true, regular);
        Assert.Equal(2, layouts.Count);
        Assert.True(layouts[0].Y + layouts[0].Height + 38 < layouts[1].Y);
    }
}
