using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace GrpcTester;

public partial class MainWindow
{
    private readonly DispatcherTimer _seasonalCalendar = new() { Interval = TimeSpan.FromMinutes(1) };
    private bool _showSeasonalEffects;

    private static bool IsNewYearSeason(DateOnly date) =>
        date is { Month: 12, Day: >= 17 } or { Month: 1, Day: <= 15 };

    private void InitializeSeasonalEffects()
    {
        SeasonalEffectsSwitch.IsChecked = _showSeasonalEffects;
        SeasonalEffectsSwitch.IsCheckedChanged += SeasonalEffects_Changed;
        SeasonalSnow.AnimationFrame += UpdateGarlandLights;
        _seasonalCalendar.Tick += (_, _) => UpdateSeasonalEffects();
        Opened += (_, _) => UpdateSeasonalEffects();
        Activated += (_, _) => UpdateSeasonalEffects();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) UpdateSeasonalEffects();
        };
        Closed += (_, _) =>
        {
            _seasonalCalendar.Stop();
            SeasonalSnow.SetSnowfall(false);
        };
    }

    private void UpdateGarlandLights(double elapsedSeconds)
    {
        var lights = SeasonalGarland.Children;
        for (var index = 0; index < lights.Count; index++)
        {
            var period = 4.8 + index % 3 * 0.8;
            var phase = Math.Tau * elapsedSeconds / period + index * 1.1;
            lights[index].Opacity = 0.86 + 0.14 * Math.Cos(phase);
        }
    }

    private void SeasonalEffects_Changed(object? sender, RoutedEventArgs e)
    {
        _showSeasonalEffects = SeasonalEffectsSwitch.IsChecked == true;
        UpdateSeasonalEffects();
        ScheduleStateSave();
    }

    private void UpdateSeasonalEffects()
    {
        var enabled = _showSeasonalEffects && IsVisible && !_isClosed;
        var inSeason = enabled && IsNewYearSeason(DateOnly.FromDateTime(DateTime.Now));
        SeasonalTree.IsVisible = inSeason;
        SeasonalSnow.SetSnowfall(inSeason && WindowState != WindowState.Minimized);
        if (enabled && !_seasonalCalendar.IsEnabled) _seasonalCalendar.Start();
        else if (!enabled) _seasonalCalendar.Stop();
    }
}
