using System;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.Models;
using Tapedeck.Resources;

namespace Tapedeck.ViewModels;

/// <summary>A wanted song on its way into the library.</summary>
public sealed partial class DiscoverItemViewModel(string key, DiscoverSong song, Func<DiscoverItemViewModel, Task> onAccept,
    Func<DiscoverItemViewModel, Task> onRetry, Func<DiscoverItemViewModel, Task> onRemove) : ViewModelBase
{
    public string Key => key;

    public DiscoverSong Song => song;

    public string Title => song.Title;

    public string Artist => song.Artist;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(IsUnsure), nameof(IsFailed), nameof(CanRetry), nameof(CanRemove), nameof(ShowsState))]
    public partial DiscoverState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsSearching { get; set; }

    /// <summary>The library's track once the song is added.</summary>
    public long? TrackId { get; set; }

    /// <summary>The library's row once the song is added, with the status of its download.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsState), nameof(IsFailed), nameof(CanRetry))]
    public partial TrackRowViewModel? Row { get; set; }

    partial void OnRowChanged(TrackRowViewModel? oldValue, TrackRowViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= this.OnRowPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += this.OnRowPropertyChanged;
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TrackRowViewModel.Status))
            return;
        this.OnPropertyChanged(nameof(this.IsFailed));
        this.OnPropertyChanged(nameof(this.CanRetry));
    }

    /// <summary>The search or the download went wrong, so another try may help.</summary>
    public bool IsFailed => this.Row is { } row ? row.Status == DownloadStatus.Error : this.State == DiscoverState.Failed;

    /// <summary>For an uncertain match: the title of the best video found.</summary>
    [ObservableProperty]
    public partial string? Suggestion { get; set; }

    public bool ShowsState => this.Row is null;

    public bool IsUnsure => this.State == DiscoverState.Unsure;

    public bool CanRetry => this.IsFailed || this.State == DiscoverState.NotFound;

    public bool CanRemove => this.State != DiscoverState.Added;

    public string StateText => this.State switch
    {
        DiscoverState.Queued when this.IsSearching => Strings.Discover_StateSearching,
        DiscoverState.Queued => Strings.Discover_StateQueued,
        DiscoverState.Unsure => Strings.Discover_StateUnsure,
        DiscoverState.NotFound => Strings.Discover_StateNotFound,
        DiscoverState.Failed => Strings.Discover_StateFailed,
        _ => Strings.Discover_StateAdded,
    };

    [RelayCommand]
    private Task AcceptAsync() => onAccept(this);

    [RelayCommand]
    private Task RetryAsync() => onRetry(this);

    [RelayCommand]
    private Task RemoveAsync() => onRemove(this);
}

/// <summary>A song or artist the user does not want recommended.</summary>
public sealed partial class DiscoverDismissedViewModel(string title, string subtitle, string key, bool isArtist,
    Func<DiscoverDismissedViewModel, Task> onRestore) : ViewModelBase
{
    public string Title => title;

    public string Subtitle => subtitle;

    public string Key => key;

    public bool IsArtist => isArtist;

    [RelayCommand]
    private Task RestoreAsync() => onRestore(this);
}
