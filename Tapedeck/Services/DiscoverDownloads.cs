using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Tapedeck.Core;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.Models;
using Tapedeck.Core.Services;
using Tapedeck.Core.Spotify;
using Tapedeck.Resources;
using Tapedeck.ViewModels;

namespace Tapedeck.Services;

/// <summary>
/// Brings the wanted songs into the library in the background, one search after the other: find it on YouTube, add it,
/// download it. Only a certain match is taken without asking. The list is stored, so songs not found yet are searched after a restart; a download cut off by closing
/// the app waits in the library like any other.
/// </summary>
public sealed partial class DiscoverDownloads(
    IDiscoverRepository repository,
    DiscoverFinder finder,
    TrackImportService importer,
    LibraryViewModel library,
    ToolSetup toolSetup,
    ILogger<DiscoverDownloads> log) : ObservableObject
{
    private const int MAX_SHOWN = 50;
    private const int PARALLEL_DOWNLOADS = 2;

    /// <summary>How long to leave YouTube alone after it refused.</summary>
    public static readonly TimeSpan THROTTLE_PAUSE = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim downloads = new(PARALLEL_DOWNLOADS);
    private bool running;
    private DateTime pausedUntil = DateTime.MinValue;

    /// <summary>Wanted songs, newest first.</summary>
    public ObservableCollection<DiscoverItemViewModel> Items { get; } = [];

    /// <summary>Songs whose search or download went wrong.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFailed), nameof(RetryFailedText))]
    public partial int FailedCount { get; private set; }

    public bool HasFailed => this.FailedCount > 0;

    public string RetryFailedText => string.Format(Strings.Discover_RetryFailed, this.FailedCount);

    // the library built its rows anew
    private void TakeRows()
    {
        foreach (var item in this.Items)
        {
            if (item.TrackId is { } id)
                item.Row = library.RowFor(id);
        }
        this.CountFailed();
    }

    private void CountFailed() => this.FailedCount = this.Items.Count(i => i.IsFailed);

    /// <summary>Tries everything again that went wrong.</summary>
    [RelayCommand]
    private async Task RetryFailedAsync()
    {
        // oldest first, like the queue
        foreach (var item in this.Items.Where(i => i.IsFailed).Reverse().ToList())
            await this.RetryAsync(item);
    }

    /// <summary>YouTube refuses for now; neither searches nor excerpts until then.</summary>
    public bool IsPaused => DateTime.UtcNow < this.pausedUntil;

    /// <summary>A problem worth telling, for the page's notice.</summary>
    public event Action<string>? Failed;

    public void PauseForThrottling()
    {
        if (this.IsPaused)
            return;
        this.pausedUntil = DateTime.UtcNow + THROTTLE_PAUSE;
        this.Failed?.Invoke(string.Format(Strings.Discover_Throttled, (int)THROTTLE_PAUSE.TotalMinutes));
        _ = ResumeLaterAsync();

        async Task ResumeLaterAsync()
        {
            await Task.Delay(THROTTLE_PAUSE);
            this.Run();
        }
    }

    /// <summary>Reads the stored list and carries on with what is still waiting.</summary>
    public async Task LoadAsync()
    {
        library.Reloaded -= this.TakeRows;
        library.Reloaded += this.TakeRows;
        foreach (var item in this.Items)
            item.Row = null;
        this.Items.Clear();
        foreach (var decision in (await repository.ListDecisionsAsync()).Where(d => d.Verdict == DiscoverVerdict.Wanted)
                     // an added song whose track was removed from the library needs no place here
                     .Where(d => d.State != DiscoverState.Added || d.TrackId is not null)
                     .OrderBy(d => d.State == DiscoverState.Added)
                     .Take(MAX_SHOWN))
        {
            var item = this.NewItem(decision.Key, decision.Song);
            item.State = decision.State;
            item.TrackId = decision.TrackId;
            item.Row = decision.TrackId is { } id ? library.RowFor(id) : null;
            this.Items.Add(item);
        }
        this.CountFailed();
        this.Run();

        // the found video is not part of the decision, but the search behind it is stored
        foreach (var item in this.Items.Where(i => i.IsUnsure).ToList())
        {
            try
            {
                item.Suggestion = await finder.StoredSuggestionAsync(item.Song);
            }
            catch (Exception ex)
            {
                log.LogWarning("The suggestion for a recommended song could not be read: {Error}", ex.Message);
            }
        }
    }

    /// <summary>Puts a song whose decision is stored already in the queue.</summary>
    public void Add(DiscoverCandidate card)
    {
        this.Items.Insert(0, this.NewItem(card.Key, card.Song));
        this.Run();
    }

    /// <summary>Takes a song out of the queue again.</summary>
    /// <returns><c>false</c> when it is in the library already.</returns>
    public bool TryRemove(string key)
    {
        if (this.Items.FirstOrDefault(i => i.Key == key) is not { } item)
            return true;
        if (!item.CanRemove)
            return false;
        this.Items.Remove(item);
        this.CountFailed();
        return true;
    }

    private DiscoverItemViewModel NewItem(string key, DiscoverSong song) =>
        this.Watched(new DiscoverItemViewModel(key, song, this.AcceptAsync, this.RetryAsync, this.RemoveAsync));

    private DiscoverItemViewModel Watched(DiscoverItemViewModel item)
    {
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DiscoverItemViewModel.IsFailed))
                this.CountFailed();
        };
        return item;
    }

    private async Task RemoveAsync(DiscoverItemViewModel item)
    {
        // not wanted after all, but it was not disliked either
        if (this.TryRemove(item.Key))
            await repository.ForgetAsync(item.Key);
    }

    private async Task RetryAsync(DiscoverItemViewModel item)
    {
        // found and added already, only the file is missing
        if (item.Row is { } row)
        {
            // waits for its turn; also keeps a second click from starting it twice
            row.Status = DownloadStatus.Pending;
            _ = this.DownloadAsync(row);
            return;
        }
        item.State = DiscoverState.Queued;
        await repository.SetStateAsync(item.Key, DiscoverState.Queued);
        this.Run();
    }

    /// <summary>The user takes the best of the uncertain videos.</summary>
    private async Task AcceptAsync(DiscoverItemViewModel item)
    {
        try
        {
            if ((await finder.FindAsync(item.Song)).Best is { } best)
                await this.AddToLibraryAsync(item, best.Video.VideoId);
        }
        catch (Exception ex)
        {
            await this.FailAsync(item, ex);
        }
    }

    private void Run()
    {
        if (!this.running && !this.IsPaused)
            _ = this.RunAsync();
    }

    private async Task RunAsync()
    {
        this.running = true;
        try
        {
            // oldest first; songs added meanwhile are picked up as well
            while (!this.IsPaused && this.Items.LastOrDefault(i => i.State == DiscoverState.Queued) is { } item)
            {
                item.IsSearching = true;
                try
                {
                    await toolSetup.EnsureAsync();
                    var match = await finder.FindAsync(item.Song);
                    // taken off the list while it was searched
                    if (!this.Items.Contains(item))
                        continue;
                    if (match is { State: SpotifyMatchState.Sure, Best: { } best })
                    {
                        await this.AddToLibraryAsync(item, best.Video.VideoId);
                        continue;
                    }
                    item.Suggestion = match.Best?.Video.Title;
                    item.State = match.Best is null ? DiscoverState.NotFound : DiscoverState.Unsure;
                    await repository.SetStateAsync(item.Key, item.State);
                }
                catch (YtThrottledException)
                {
                    this.PauseForThrottling();
                }
                catch (Exception ex)
                {
                    await this.FailAsync(item, ex);
                }
                finally
                {
                    item.IsSearching = false;
                }
            }
        }
        finally
        {
            this.running = false;
        }
    }

    private async Task AddToLibraryAsync(DiscoverItemViewModel item, string videoId)
    {
        var id = await importer.AddAsync(VideoId.WatchUrl(videoId));
        await library.AddNewTracksAsync();
        item.State = DiscoverState.Added;
        item.TrackId = id;
        item.Row = library.RowFor(id);
        await repository.SetStateAsync(item.Key, DiscoverState.Added, id);
        if (item.Row is { } row && row.Status != DownloadStatus.Done)
            _ = this.DownloadAsync(row);
    }

    // the next search need not wait for the download; a failed one shows in the row's status
    private async Task DownloadAsync(TrackRowViewModel row)
    {
        await this.downloads.WaitAsync();
        try
        {
            await library.DownloadTracksAsync([row]);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Download of recommended track {TrackId} failed", row.Id);
        }
        finally
        {
            this.downloads.Release();
        }
    }

    private async Task FailAsync(DiscoverItemViewModel item, Exception ex)
    {
        log.LogWarning("A recommended song could not be added: {Error}", ex.Message);
        item.State = DiscoverState.Failed;
        await repository.SetStateAsync(item.Key, DiscoverState.Failed);
    }
}
