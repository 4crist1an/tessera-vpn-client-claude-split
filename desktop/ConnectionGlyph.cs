using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ClaudeSplit;

public sealed class ConnectionGlyph : Control
{
    internal enum Phase { Off, Waiting, Ready, Error }

    private static readonly IBrush Frame = Brush.Parse("#241824");
    private static readonly Pen Outline = new(Brush.Parse("#583248"), 1);
    private static readonly Color Ember = Color.Parse("#FF6E78");
    private Color accent = Color.Parse("#F06B9B"), shine = Color.Parse("#FFC0D6");
    private Phase phase;
    private bool animation = true, queued;
    private TimeSpan? start;
    private TimeSpan previous;
    private double elapsed;

    internal void Update(Phase next)
    {
        if (phase != next) {
            phase = next;
            Reset();
        }
        Schedule();
    }

    internal void SetAnimation(bool enabled)
    {
        animation = enabled;
        Reset();
        Schedule();
    }

    internal void SetAccent(Color color, Color highlight)
    {
        if (accent == color && shine == highlight) return;
        accent = color;
        shine = highlight;
        InvalidateVisual();
    }

    private void Reset()
    {
        start = null;
        elapsed = 0;
        InvalidateVisual();
    }

    private void Schedule()
    {
        if (queued || !animation || phase == Phase.Off ||
            (phase != Phase.Waiting && elapsed >= 1.5) ||
            TopLevel.GetTopLevel(this) is not Window { IsVisible: true, WindowState: not WindowState.Minimized } window)
            return;

        queued = true;
        window.RequestAnimationFrame(FrameTick);
    }

    private void FrameTick(TimeSpan timestamp)
    {
        queued = false;
        if (!animation) return;
        start ??= timestamp;
        if (timestamp - previous >= TimeSpan.FromMilliseconds(30)) {
            previous = timestamp;
            elapsed = (timestamp - start.Value).TotalSeconds;
            InvalidateVisual();
        }
        Schedule();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double originX = (Bounds.Width - 38) / 2;
        double originY = (Bounds.Height - 38) / 2;
        context.DrawRectangle(Frame, Outline, new Rect(originX, originY, 38, 38), 10, 10);
        for (int tile = 0; tile < 4; tile++) {
            int column = tile is 1 or 2 ? 1 : 0;
            int row = tile >= 2 ? 1 : 0;
            double pulse = animation ? Math.Max(0, Math.Sin((elapsed * 5 - tile * .7))) : 0;
            if (phase != Phase.Waiting) pulse *= Math.Max(0, 1 - elapsed / 1.5);
            if (phase == Phase.Off) pulse = 0;

            var center = new Point(originX + 13.5 + column * 11, originY + 13.5 + row * 11);
            double radius = 4 + pulse * .85;
            double intensity = phase switch {
                Phase.Ready => .66 + (tile == 2 ? .27 : 0),
                Phase.Waiting => .31,
                Phase.Error => tile == 2 ? .92 : .24,
                _ => .21
            };
            Color color = phase == Phase.Error ? Ember : tile == 2 ? shine : accent;
            byte opacity = (byte)(Math.Min(1, intensity + pulse * .33) * 255);
            var brush = new SolidColorBrush(Color.FromArgb(opacity, color.R, color.G, color.B));
            context.DrawRectangle(brush, null,
                new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2), 2, 2);
        }
    }
}
