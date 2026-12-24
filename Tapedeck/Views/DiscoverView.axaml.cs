using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Tapedeck.Core.Discovery;
using Tapedeck.ViewModels;

namespace Tapedeck.Views;

/// <summary>The stack of cards: the top one follows the pointer and flies off to the side it is swiped to.</summary>
public partial class DiscoverView : UserControl
{
    // far enough to be meant, short enough for a thumb
    private const double SWIPE_DISTANCE = 110;
    // a tap, even with a trembling finger
    private const double TAP_DISTANCE = 6;
    private const double FLY_DISTANCE = 620;
    private const double DEGREES_PER_PIXEL = 0.05;
    private static readonly TimeSpan FLY_TIME = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan BACK_TIME = TimeSpan.FromMilliseconds(140);

    private readonly TranslateTransform move = new();
    private readonly RotateTransform turn = new();
    private Point? start;
    private bool flying;
    private DiscoverViewModel? listening;

    public DiscoverView()
    {
        this.InitializeComponent();
        this.Top.RenderTransform = new TransformGroup { Children = { this.turn, this.move } };
        this.Top.PointerPressed += this.OnPressed;
        this.Top.PointerMoved += this.OnMoved;
        this.Top.PointerReleased += this.OnReleased;
        this.Top.PointerCaptureLost += (_, _) => this.LetGo();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (this.DataContext is not DiscoverViewModel discover)
            return;
        this.listening = discover;
        discover.SwipeRequested += this.OnSwipeRequested;
        _ = discover.ActivateAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (this.listening is not { } discover)
            return;
        discover.SwipeRequested -= this.OnSwipeRequested;
        discover.Deactivate();
        this.listening = null;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (this.flying || !e.GetCurrentPoint(this.Top).Properties.IsLeftButtonPressed)
            return;
        this.start = e.GetPosition(this);
        e.Pointer.Capture(this.Top);
        // or the page would scroll along with a finger
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (this.start is { } from && !this.flying)
        {
            var offset = e.GetPosition(this) - from;
            this.Place(offset.X, offset.Y);
        }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (this.start is null || this.flying)
            return;
        this.start = null;
        e.Pointer.Capture(null);
        if (Math.Abs(this.move.X) < TAP_DISTANCE && Math.Abs(this.move.Y) < TAP_DISTANCE)
        {
            this.Place(0, 0);
            this.listening?.TogglePreviewCommand.Execute(null);
        }
        else if (VerdictAt(this.move.X, this.move.Y) is { } verdict)
            _ = this.SwipeAsync(verdict);
        else
            _ = this.GlideAsync(0, 0, BACK_TIME);
    }

    // the system took the pointer away, e.g. for its back gesture
    private void LetGo()
    {
        if (this.start is null || this.flying)
            return;
        this.start = null;
        _ = this.GlideAsync(0, 0, BACK_TIME);
    }

    private void OnSwipeRequested(DiscoverVerdict verdict)
    {
        if (!this.flying)
            _ = this.SwipeAsync(verdict);
    }

    private async Task SwipeAsync(DiscoverVerdict verdict)
    {
        if (this.DataContext is not DiscoverViewModel discover)
            return;
        this.flying = true;
        try
        {
            var (x, y) = verdict switch
            {
                DiscoverVerdict.Wanted => (FLY_DISTANCE, this.move.Y),
                DiscoverVerdict.Never => (-FLY_DISTANCE, this.move.Y),
                _ => (this.move.X, FLY_DISTANCE),
            };
            await this.GlideAsync(x, y, FLY_TIME);
            var decided = discover.DecideAsync(verdict);
            this.Place(0, 0);
            this.flying = false;
            await decided;
        }
        finally
        {
            this.flying = false;
        }
    }

    private static DiscoverVerdict? VerdictAt(double x, double y)
    {
        if (y > SWIPE_DISTANCE && y > Math.Abs(x))
            return DiscoverVerdict.Later;
        return Math.Abs(x) < SWIPE_DISTANCE ? null : x > 0 ? DiscoverVerdict.Wanted : DiscoverVerdict.Never;
    }

    private void Place(double x, double y)
    {
        (this.move.X, this.move.Y) = (x, y);
        this.turn.Angle = Math.Clamp(x * DEGREES_PER_PIXEL, -20, 20);
        var down = y > Math.Abs(x);
        this.WantMark.Opacity = down ? 0 : Math.Clamp(x / SWIPE_DISTANCE, 0, 1);
        this.NeverMark.Opacity = down ? 0 : Math.Clamp(-x / SWIPE_DISTANCE, 0, 1);
        this.LaterMark.Opacity = down ? Math.Clamp(y / SWIPE_DISTANCE, 0, 1) : 0;
    }

    /// <summary>Moves the card there, fast at first and slowing down.</summary>
    private async Task GlideAsync(double x, double y, TimeSpan time)
    {
        var (fromX, fromY) = (this.move.X, this.move.Y);
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            this.Place(x, y);
            return;
        }
        var done = new TaskCompletionSource();
        TimeSpan? begin = null;

        void Step(TimeSpan now)
        {
            begin ??= now;
            var share = Math.Min(1, (now - begin.Value) / time);
            var eased = 1 - Math.Pow(1 - share, 2);
            // grabbed again on its way back
            if (this.start is not null)
            {
                done.TrySetResult();
                return;
            }
            this.Place(fromX + (x - fromX) * eased, fromY + (y - fromY) * eased);
            if (share < 1 && this.listening is not null)
                top.RequestAnimationFrame(Step);
            else
                done.TrySetResult();
        }

        top.RequestAnimationFrame(Step);
        await done.Task;
    }
}
