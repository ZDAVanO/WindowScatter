using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WindowScatter;

// Lives on the existing click-through chrome. The normal hit target, ring and close button still apply.
internal sealed class MinimizedDecoration : Grid
{
    private readonly Image? icon;

    public MinimizedDecoration(WindowInfo window, bool placeholder)
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        if (placeholder)
        {
            icon = new Image { Width = 32, Height = 32, Margin = new Thickness(0, 0, 0, 5) };
            var content = new StackPanel { Width = 180 };
            content.Children.Add(icon);
            content.Children.Add(new TextBlock
            {
                Text = window.Title, Foreground = Brushes.White, FontSize = 14,
                TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(36, 36, 40)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(4),
                Child = new Viewbox { Child = content, StretchDirection = StretchDirection.DownOnly },
            });
        }
        if (!window.InMinimizedRow)
        {
            Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(5), CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(205, 24, 24, 26)),
                Child = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = "\uE921",
                    Foreground = Brushes.White, Margin = new Thickness(5), FontSize = 12,
                },
            });
        }
    }

    public void Position(double x, double y, double width, double height, ImageSource? source)
    {
        Canvas.SetLeft(this, x);
        Canvas.SetTop(this, y);
        Width = width;
        Height = height;
        if (icon != null)
            icon.Source = source ?? icon.Source ?? System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                System.Drawing.SystemIcons.Application.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
    }
}
