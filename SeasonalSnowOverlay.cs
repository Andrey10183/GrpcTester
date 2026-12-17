using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace GrpcTester;

internal sealed class SeasonalSnowOverlay : Control
{
    private sealed record Flake(double StartX, double StartY, double Speed, double Radius, double Phase);

    private static readonly IBrush LightSnow = new SolidColorBrush(Color.FromArgb(65, 75, 135, 186));
    private static readonly IBrush DarkSnow = new SolidColorBrush(Color.FromArgb(105, 220, 239, 255));
    private readonly Flake[] _flakes = Enumerable.Range(0, 52).Select(index => new Flake(
        Random.Shared.NextDouble(), Random.Shared.NextDouble(),
        15 + Random.Shared.NextDouble() * 22, index % 8 == 0 ? 2.2 : 0.9 + Random.Shared.NextDouble(),
        Random.Shared.NextDouble() * Math.Tau)).ToArray();
    private readonly Stopwatch _motion = new();
    private readonly DispatcherTimer _frames = new() { Interval = TimeSpan.FromMilliseconds(33) };
    public event Action<double>? AnimationFrame;

    public SeasonalSnowOverlay()
    {
        _frames.Tick += (_, _) => AdvanceFrame();
        Unloaded += (_, _) => SetSnowfall(false);
    }

    public void SetSnowfall(bool active)
    {
        IsVisible = active;
        if (active == _frames.IsEnabled) return;
        if (active)
        {
            _motion.Start();
            _frames.Start();
            AdvanceFrame();
        }
        else
        {
            _frames.Stop();
            _motion.Stop();
        }
    }

    private void AdvanceFrame()
    {
        AnimationFrame?.Invoke(_motion.Elapsed.TotalSeconds);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var (width, height) = Bounds.Size;
        if (!_frames.IsEnabled || width <= 0 || height <= 0) return;
        var seconds = _motion.Elapsed.TotalSeconds;
        var brush = ActualThemeVariant == ThemeVariant.Dark ? DarkSnow : LightSnow;
        var travel = height + 12;

        foreach (var flake in _flakes)
        {
            var x = flake.StartX * width + Math.Sin(seconds * 0.7 + flake.Phase) * 11;
            var y = (flake.StartY * travel + seconds * flake.Speed) % travel - 6;
            context.DrawEllipse(brush, null, new Point(x, y), flake.Radius, flake.Radius);
        }
    }
}
