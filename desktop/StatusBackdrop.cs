using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ClaudeSplit;

public sealed class StatusBackdrop : Control
{
    private static readonly IBrush Surface = Brush.Parse("#151018");
    private static readonly (double X, double Y, double Size, double Tilt)[] Plates = [
        (.51, .67, 19, -.22), (.57, .34, 24, -.25), (.63, .73, 26, -.28),
        (.69, .37, 34, -.32), (.75, .70, 27, -.30), (.81, .31, 23, -.28)
    ];
    private IBrush glow = Brushes.Transparent;
    private IBrush plate = Brushes.Transparent;
    private Pen rim = new(Brushes.Transparent);

    internal void SetPalette(Color accent, Color light)
    {
        glow = new RadialGradientBrush {
            Center = new RelativePoint(.69, .70, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(.69, .70, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(.47, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(1.05, RelativeUnit.Relative),
            GradientStops = new GradientStops {
                new(Alpha(light, 66), 0), new(Alpha(accent, 25), .5), new(Alpha(accent, 0), 1)
            }
        };
        plate = new LinearGradientBrush {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops {
                new(Alpha(accent, 55), 0), new(Alpha(accent, 12), 1)
            }
        };
        rim = new Pen(new SolidColorBrush(Alpha(accent, 88)), 1);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.DrawRectangle(Surface, null, bounds, 9, 9);
        context.DrawRectangle(glow, null, bounds, 9, 9);
        if (bounds.Width < 550 || bounds.Height < 54) return;

        foreach (var (x, y, size, tilt) in Plates) {
            double half = Math.Min(size * .5, bounds.Height * .2);
            using var transform = context.PushTransform(Matrix.CreateRotation(tilt) *
                Matrix.CreateTranslation(bounds.Width * x, bounds.Height * y));
            context.DrawRectangle(plate, rim, new Rect(-half, -half, half * 2, half * 2), 5, 5);
        }
    }

    private static Color Alpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
}
