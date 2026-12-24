using static WindowScatter.MonitorHelper;
using static WindowScatter.Win32Interop;

namespace WindowScatter.Tests;

public class OverviewTests
{
    private static readonly MonitorBounds Portrait = new() { Left = -1080, Top = -420, Width = 1080, Height = 1920 };
    private static readonly MonitorBounds Primary = new() { Width = 2560, Height = 1440 };

    [Theory]
    [InlineData(-800, -400, -200, -100, true)]
    [InlineData(-301, 100, 299, 700, true)]
    [InlineData(-300, 100, 300, 700, false)]
    [InlineData(0, 0, 2560, 1440, false)]
    public void Center_assigns_one_monitor_regardless_of_cursor_order(int left, int top, int right, int bottom, bool portrait)
    {
        var frame = new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
        var expected = portrait ? Portrait : Primary;
        Assert.Same(expected, FindWindowMonitor(frame, [Portrait, Primary]));
        Assert.Same(expected, FindWindowMonitor(frame, [Primary, Portrait]));
    }

    [Fact]
    public void Center_in_a_gap_uses_largest_visible_area_only_in_multi_monitor_mode()
    {
        var frame = new RECT { Left = -250, Top = -400, Right = 550, Bottom = 100 };
        Assert.Same(Portrait, FindWindowMonitor(frame, [Primary, Portrait]));
        Assert.Null(FindWindowMonitor(frame, [Portrait]));
        Assert.Null(FindWindowMonitor(frame, [Primary]));
    }

    [Fact]
    public void Fully_offscreen_window_is_excluded()
    {
        var frame = new RECT { Left = 10, Top = -400, Right = 550, Bottom = -10 };
        Assert.Null(FindWindowMonitor(frame, [Primary, Portrait]));
    }

    [Fact]
    public void Portrait_layout_uses_local_physical_pixels_on_a_scaled_monitor()
    {
        var frame = new RECT { Left = -1000, Top = -320, Right = -100, Bottom = 900 };
        var local = Portrait.ToLocal(frame);
        Assert.Equal((80, 100, 980, 1320), (local.Left, local.Top, local.Right, local.Bottom));
        var window = new WindowInfo { FrameRect = local };
        var area = new ThumbRect(0, 0, Portrait.Width, Portrait.Height - 60);
        var slot = Assert.Single(WindowLayoutCalculator.Calculate([window], area, 1.5, true));
        Assert.InRange(slot.X, 0, area.W - slot.Width);
        Assert.InRange(slot.Y, 0, area.H - slot.Height);
    }

    [Fact]
    public void Filtering_keeps_one_selection_and_prefers_the_cursor_monitor_for_a_replacement()
    {
        var current = new WindowThumb();
        var near = new WindowThumb();
        var far = new WindowThumb();
        Assert.Same(current, OverviewController.FilterSelection(current, [near], [current, far]));
        current.MatchesFilter = false;
        Assert.Same(near, OverviewController.FilterSelection(current, [near], [current, far]));
        near.MatchesFilter = false;
        Assert.Same(far, OverviewController.FilterSelection(current, [near], [current, far]));
        far.MatchesFilter = false;
        Assert.Null(OverviewController.FilterSelection(null, [near], [current, far]));
    }

    [Fact]
    public void Empty_monitor_has_no_layout()
    {
        Assert.Empty(WindowLayoutCalculator.Calculate([], new ThumbRect(0, 0, 1080, 1920), 1.5, true));
    }

    [Fact]
    public void Current_app_is_resolved_across_monitors_including_an_empty_display()
    {
        List<WindowInfo>[] groups =
        [
            [],
            [new WindowInfo { Handle = 1, ProcessName = "editor" }],
            [new WindowInfo { Handle = 2, ProcessName = "browser" }]
        ];
        var windows = groups.SelectMany(group => group);
        Assert.Equal("browser", OverviewController.ActiveAppProcess(windows, 2));
        Assert.Null(OverviewController.ActiveAppProcess(windows, 3));
    }
}
