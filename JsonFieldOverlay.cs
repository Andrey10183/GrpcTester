using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace GrpcTester;

public sealed class JsonFieldOverlay : Control
{
    public enum BadgeKind { Timestamp, Duration, Any, Enum, Boolean, OptionalBoolean, Oneof, Repeated, Map, CollectionCount, JsonPreview, Bytes, Cron }
    public sealed record Annotation(int Offset, string Text, string Path, BadgeKind Kind, int Length, string? Label = null, bool CanManage = false);
    public sealed record BadgeEdit(Annotation Annotation, Rect Bounds, bool ManageCollection = false);
    private const double CollectionActionsWidth = 18;
    public event EventHandler<BadgeEdit>? EditRequested;
    private readonly List<(Rect Bounds, Annotation Annotation)> _visibleBadges = [];

    public static readonly AttachedProperty<IReadOnlyList<Annotation>?> AnnotationsProperty =
        AvaloniaProperty.RegisterAttached<JsonFieldOverlay, Control, IReadOnlyList<Annotation>?>("Annotations");
    public static readonly StyledProperty<JsonTextPresenter?> PresenterProperty =
        AvaloniaProperty.Register<JsonFieldOverlay, JsonTextPresenter?>(nameof(Presenter));
    public static readonly StyledProperty<ScrollViewer?> ScrollProperty =
        AvaloniaProperty.Register<JsonFieldOverlay, ScrollViewer?>(nameof(Scroll));

    public JsonTextPresenter? Presenter { get => GetValue(PresenterProperty); set => SetValue(PresenterProperty, value); }
    public ScrollViewer? Scroll { get => GetValue(ScrollProperty); set => SetValue(ScrollProperty, value); }
    public static IReadOnlyList<Annotation>? GetAnnotations(Control control) => control.GetValue(AnnotationsProperty);
    public static void SetAnnotations(Control control, IReadOnlyList<Annotation>? value) => control.SetValue(AnnotationsProperty, value);

    static JsonFieldOverlay() => AffectsRender<JsonFieldOverlay>(AnnotationsProperty, PresenterProperty, ScrollProperty);

    public JsonFieldOverlay()
    {
        JsonTextPresenter? presenter = null;
        ScrollViewer? scroll = null;
        TextBox? editor = null;
        Loaded += (_, _) =>
        {
            presenter = Presenter;
            scroll = Scroll;
            editor = TemplatedParent as TextBox;
            editor?.AddHandler(PointerPressedEvent, BadgePressed, RoutingStrategies.Tunnel);
            if (presenter is not null)
            {
                presenter.PointerMoved += PresenterPointerMoved;
                presenter.PointerExited += PresenterPointerExited;
                presenter.PropertyChanged += LayoutChanged;
            }
            if (scroll is not null) scroll.ScrollChanged += ScrollChanged;
        };
        Unloaded += (_, _) =>
        {
            if (presenter is not null)
            {
                presenter.PointerMoved -= PresenterPointerMoved;
                presenter.PointerExited -= PresenterPointerExited;
                presenter.PropertyChanged -= LayoutChanged;
                ToolTip.SetTip(presenter, null);
            }
            if (scroll is not null) scroll.ScrollChanged -= ScrollChanged;
            editor?.RemoveHandler(PointerPressedEvent, BadgePressed);
        };
        SizeChanged += (_, _) => InvalidateVisual();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private void LayoutChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty || e.Property == JsonTextPresenter.PreeditTextProperty)
            InvalidateVisual();
    }

    private void ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        _visibleBadges.Clear();
        if (Presenter is { } presenter) ToolTip.SetTip(presenter, null);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _visibleBadges.Clear();
        if (Presenter is not { } presenter || Scroll is not { } scroll || GetAnnotations(this) is not { Count: > 0 } annotations
            || !string.IsNullOrEmpty(presenter.PreeditText)) return;
        var viewport = scroll.Viewport;
        var foreground = FindBrush("SecondaryTextBrush");
        var background = FindBrush("PanelBrush");
        var border = new Pen(FindBrush("BorderBrush"));
        var chevron = new Pen(foreground, 1.25);
        var layout = presenter.TextLayout;
        using var clip = context.PushClip(new Rect(viewport));
        foreach (var group in annotations.GroupBy(annotation => layout.GetLineIndexFromCharacterIndex(annotation.Offset, false)))
        {
            var line = layout.TextLines[group.Key];
            var location = layout.HitTestTextPosition(line.FirstTextSourceIndex);
            var y = location.Y - scroll.Offset.Y;
            if (y + line.Height <= 0 || y >= viewport.Height) continue;

            var x = line.WidthIncludingTrailingWhitespace + 8 - scroll.Offset.X;
            var badgePlaced = false;
            foreach (var annotation in group)
            {
                var dropDown = annotation.CanManage || annotation.Kind is BadgeKind.Enum or BadgeKind.OptionalBoolean or BadgeKind.Oneof;
                var cron = annotation.Kind == BadgeKind.Cron;
                var available = Math.Min(230, viewport.Width - Math.Max(0, x) - 12);
                var caption = cron && available < 30 ? "Cron" : annotation.Label;
                using var label = caption is { } text
                    ? new TextLayout(text, new Typeface(FontFamily.Default), 10, foreground,
                        textTrimming: cron ? TextTrimming.CharacterEllipsis : TextTrimming.None,
                        maxWidth: cron && available >= 30 ? available : double.PositiveInfinity)
                    : null;
                var arrowWidth = annotation.CanManage ? CollectionActionsWidth : dropDown ? (label is null ? 20 : 10) : 0;
                var width = (label is null ? 0 : label.Width + 10) + arrowWidth;
                var badgeX = x;
                if (!badgePlaced && annotation.Kind is BadgeKind.JsonPreview or BadgeKind.Bytes or BadgeKind.Cron)
                    badgeX = Math.Clamp(x, 0, Math.Max(0, viewport.Width - width - 2));
                if (badgeX < 0 || badgeX + width + 1 > viewport.Width) continue;
                var height = label is null ? 14 : label.Height + 2;
                var top = y + (line.Height - height) / 2;
                var bounds = new Rect(badgeX, top, width, height);
                context.DrawRectangle(background, border, bounds, 3, 3);
                _visibleBadges.Add((bounds, annotation));
                if (label is not null) label.Draw(context, new Point(badgeX + 5, top + 1));
                if (dropDown)
                {
                    if (annotation.CanManage)
                        context.DrawLine(border, new Point(bounds.Right - CollectionActionsWidth, bounds.Y + 2),
                            new Point(bounds.Right - CollectionActionsWidth, bounds.Bottom - 2));
                    var center = new Point(bounds.Right - (annotation.CanManage ? CollectionActionsWidth / 2 : label is null ? 10 : 8), bounds.Center.Y);
                    var tip = new Point(center.X, center.Y + 2);
                    context.DrawLine(chevron, new Point(center.X - 3, center.Y - 1), tip);
                    context.DrawLine(chevron, tip, new Point(center.X + 3, center.Y - 1));
                }
                badgePlaced = true;
                x = bounds.Right + 4;
            }
        }
    }

    private IBrush FindBrush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    private void BadgePressed(object? sender, PointerPressedEventArgs e)
    {
        if (TemplatedParent is not TextBox { IsEnabled: true } editor
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(this);
        if (Scroll is not { } scroll || !new Rect(scroll.Viewport).Contains(point)
            || Presenter is not { } presenter || !string.IsNullOrEmpty(presenter.PreeditText)) return;
        foreach (var (bounds, annotation) in _visibleBadges)
        {
            if (editor.IsReadOnly && annotation.Kind is not (BadgeKind.JsonPreview or BadgeKind.Bytes)) continue;
            if (!bounds.Contains(point) || GetAnnotations(editor)?.Contains(annotation) != true) continue;
            e.Handled = true;
            ToolTip.SetTip(presenter, null);
            EditRequested?.Invoke(this, new(annotation, bounds, annotation.CanManage && point.X >= bounds.Right - CollectionActionsWidth));
            return;
        }
    }

    private void PresenterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not JsonTextPresenter presenter || GetAnnotations(this) is not { Count: > 0 } annotations
            || !string.IsNullOrEmpty(presenter.PreeditText)) return;
        var layout = presenter.TextLayout;
        var point = e.GetPosition(presenter);
        var hit = layout.HitTestPoint(point).CharacterHit;
        var row = layout.GetLineIndexFromCharacterIndex(hit.FirstCharacterIndex, false);
        var line = layout.HitTestTextPosition(layout.TextLines[row].FirstTextSourceIndex);
        var tip = point.Y >= line.Y && point.Y < line.Bottom
            ? string.Join("\n", annotations.Where(item => layout.GetLineIndexFromCharacterIndex(item.Offset, false) == row).Select(item => item.Text))
            : "";
        var value = tip.Length == 0 ? null : tip;
        if (!Equals(ToolTip.GetTip(presenter), value)) ToolTip.SetTip(presenter, value);
    }

    private void PresenterPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is JsonTextPresenter presenter) ToolTip.SetTip(presenter, null);
    }
}
