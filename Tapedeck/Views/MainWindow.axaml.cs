using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Tapedeck.Core.Discovery;
using Tapedeck.ViewModels;

namespace Tapedeck.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        this.InitializeComponent();
        // macOS keeps its traffic lights only with the full decorations; they sit on top of the extended title bar
        if (System.OperatingSystem.IsMacOS())
            this.WindowDecorations = WindowDecorations.Full;
        // Tunnel so the mouse back button works wherever the pointer is
        this.AddHandler(PointerPressedEvent, this.OnPointerPressed, RoutingStrategies.Tunnel);
        this.AddHandler(KeyDownEvent, this.OnKeyDown, RoutingStrategies.Bubble);
        this.AddHandler(KeyDownEvent, this.OnDiscoverKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Space pauses and resumes; on a track's details the left and right arrows go to the previous and next track.
    /// Not while a text field, a button or the slider has the key for itself.
    /// </summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right && e.KeyModifiers == KeyModifiers.None && !e.Handled
            && e.Source is not (TextBox or Slider)
            && this.DataContext is MainViewModel { Navigation.Current: TrackDetailViewModel detail })
        {
            var command = e.Key == Key.Left ? detail.PreviousCommand : detail.NextCommand;
            if (command.CanExecute(null))
                command.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None || e.Handled
            || e.Source is TextBox or Button or ToggleButton or Slider
            || this.DataContext is not MainViewModel { Player.HasTrack: true } main)
            return;
        main.TogglePlayback();
        e.Handled = true;
    }

    /// <summary>
    /// Discover: the arrows swipe the top card, Ctrl+Z brings the last one back, space pauses. Before the controls see the key,
    /// or an arrow would switch the page in the navigation, which has the focus after a click, and space would press
    /// the last button again.
    /// </summary>
    private void OnDiscoverKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Source is not (TextBox or Slider)
            && this.DataContext is MainViewModel { Navigation.Current: DiscoverViewModel discover, Dialogs.Current: null })
            e.Handled = SwipeByKey(discover, e);
    }

    private static bool SwipeByKey(DiscoverViewModel discover, KeyEventArgs e)
    {
        if (e is { Key: Key.Z, KeyModifiers: KeyModifiers.Control or KeyModifiers.Meta })
        {
            if (discover.UndoCommand.CanExecute(null))
                discover.UndoCommand.Execute(null);
            return true;
        }
        if (e is { Key: Key.Space, KeyModifiers: KeyModifiers.None } && discover.HasCards)
        {
            discover.TogglePreviewCommand.Execute(null);
            return true;
        }
        DiscoverVerdict? verdict = e.KeyModifiers != KeyModifiers.None ? null : e.Key switch
        {
            Key.Right => DiscoverVerdict.Wanted,
            Key.Left => DiscoverVerdict.Never,
            Key.Down => DiscoverVerdict.Later,
            _ => null,
        };
        if (verdict is not { } said || !discover.HasCards)
            return false;
        discover.RequestSwipe(said);
        return true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsXButton1Pressed || this.DataContext is not MainViewModel main)
            return;
        main.BackCommand.Execute(null);
        e.Handled = true;
    }
}
