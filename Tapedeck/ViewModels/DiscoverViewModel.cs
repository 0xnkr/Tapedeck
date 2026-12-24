using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Tapedeck.Core;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.Genres;
using Tapedeck.Core.Services;
using Tapedeck.Core.Settings;
using Tapedeck.Core.Spotify;
using Tapedeck.Resources;
using Tapedeck.Services;

namespace Tapedeck.ViewModels;

/// <summary>What the page shows in place of, or as, the stack.</summary>
public enum DiscoverStage
{
    /// <summary>Never used: what it does and what it asks which service.</summary>
    Intro,
    Loading,
    Cards,
    /// <summary>The stack is through.</summary>
    Finished,
    /// <summary>Nothing to recommend, e.g. no song has a MusicBrainz match.</summary>
    Empty,
}

public enum DiscoverList
{
    Queue,
    Dismissed,
}

/// <summary>
/// The Discover page: a stack of cards with songs the library does not have yet. Right takes a song, left never
/// recommends it again, down leaves it for later. Nothing is asked online before the user starts the first stack.
/// </summary>
public sealed partial class DiscoverViewModel(
    DiscoverCollector collector,
    DiscoverStarter starter,
    DiscoverFilterFinder filterFinder,
    IDiscoverRepository repository,
    DiscoverFinder finder,
    DiscoverPreviews previews,
    DiscoverDownloads downloads,
    CoverArtService covers,
    AppPaths paths,
    PlayerService player,
    SettingsStore settings,
    ILogger<DiscoverViewModel> log) : ViewModelBase
{
    // cards to prepare the cover for: the one on top and those that follow within seconds
    private const int PREPARED = 3;

    // cards below the top one to fetch the song for: a song takes about six seconds, a decision often less
    private const int PREVIEWS_AHEAD = 4;

    // per round in the background, with a break between them
    private const int BACKGROUND_SONGS = 40;
    private static readonly TimeSpan BACKGROUND_PAUSE = TimeSpan.FromSeconds(5);

    // about as loud as current pop is mastered, so excerpts are not louder than the leveled library
    private const double EXCERPT_LUFS = -9;

    // by release or video: cards of one album, and a card dealt again, share one download
    private readonly Dictionary<string, Task<string?>> coverFiles = new(StringComparer.Ordinal);

    private DiscoverDeck? deck;
    // what the stack is around and limited to, as the user typed it; null for the whole library
    private (string Text, DiscoverFilter Filter)? start;

    // recorded music begins about here
    private const int FIRST_YEAR = 1900;
    private bool loaded;
    private bool filling;
    private bool shown;
    private int wanted;
    // excerpts are no library tracks: negative ids for the player, a new one each
    private long excerptId;
    // a newer one, or a pause while loading, makes the waiting one void
    private int playAttempt;

    /// <summary>The view plays the swipe before the card goes; without a view it goes right away.</summary>
    public event Action<DiscoverVerdict>? SwipeRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIntro), nameof(IsLoading), nameof(HasCards), nameof(IsFinished), nameof(IsEmpty))]
    public partial DiscoverStage Stage { get; private set; } = DiscoverStage.Loading;

    public bool IsIntro => this.Stage == DiscoverStage.Intro;
    public bool IsLoading => this.Stage == DiscoverStage.Loading;
    public bool HasCards => this.Stage == DiscoverStage.Cards;
    public bool IsFinished => this.Stage == DiscoverStage.Finished;
    public bool IsEmpty => this.Stage == DiscoverStage.Empty;

    /// <summary>From 0 to 1 while the first stack is put together.</summary>
    [ObservableProperty]
    public partial double LoadingProgress { get; private set; }

    [ObservableProperty]
    public partial string LoadingText { get; private set; } = Strings.Discover_Loading;

    /// <summary>An artist or a song to deal the next stack around.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartFromCommand))]
    public partial string StartText { get; set; } = string.Empty;

    /// <summary>Years as typed; an empty field is no limit.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartFromCommand))]
    public partial string FromYear { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartFromCommand))]
    public partial string ToYear { get; set; } = string.Empty;

    /// <summary>A main genre, or <c>null</c> for all.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartFromCommand))]
    [NotifyPropertyChangedFor(nameof(GenreText))]
    public partial string? Genre { get; private set; }

    public string GenreText => this.Genre ?? Strings.Discover_AllGenres;

    private IReadOnlyList<MenuChoice>? genreChoices;

    public IReadOnlyList<MenuChoice> GenreChoices => this.genreChoices ??=
    [
        new MenuChoice(Strings.Discover_AllGenres, new RelayCommand(() => this.Genre = null)),
        .. GenreMap.ALL.Select(g => new MenuChoice(g.Name, new RelayCommand(() => this.Genre = g.Name))),
    ];

    /// <summary>What the stack is around, as it was understood; <c>null</c> for the whole library.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStart))]
    public partial string? StartName { get; private set; }

    public bool HasStart => this.StartName is not null;

    [ObservableProperty]
    public partial DiscoverCardViewModel? Card { get; private set; }

    /// <summary>The card below, visible while the top one is dragged.</summary>
    [ObservableProperty]
    public partial DiscoverCardViewModel? NextCard { get; private set; }

    [ObservableProperty]
    public partial string PositionText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double PositionProgress { get; private set; }

    [ObservableProperty]
    public partial string FinishedText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoCommand))]
    public partial bool CanUndo { get; private set; }

    [ObservableProperty]
    public partial bool IsPreviewLoading { get; private set; }

    [ObservableProperty]
    public partial bool IsPreviewPlaying { get; private set; }

    [ObservableProperty]
    public partial string? Notice { get; private set; }

    [ObservableProperty]
    public partial DiscoverList List { get; set; }

    [ObservableProperty]
    public partial bool AutoPlay { get; set; } = settings.Load().DiscoverAutoPlay ?? true;

    public DiscoverDownloads Downloads => downloads;

    public ObservableCollection<DiscoverDismissedViewModel> Dismissed { get; } = [];

    partial void OnAutoPlayChanged(bool value)
    {
        settings.Update(s => s with { DiscoverAutoPlay = value });
        if (value && !this.IsPreviewPlaying)
            _ = this.PreparePreviewsAsync();
    }

    /// <summary>The page is shown: the first time it reads what is stored, later it carries on where it was.</summary>
    public async Task ActivateAsync()
    {
        this.shown = true;
        if (this.loaded)
            return;
        this.loaded = true;
        downloads.Failed += message => this.Notice = message;
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PlayerService.IsPlaying) or nameof(PlayerService.CurrentTrackId))
                this.IsPreviewPlaying = player.IsPlaying && player.CurrentTrackId == this.excerptId && this.excerptId < 0;
        };
        try
        {
            await Task.Run(finder.CleanUp);
            await downloads.LoadAsync();
            await this.LoadDismissedAsync();
            if ((await repository.ListSimilarAsync()).Count == 0)
                this.Stage = DiscoverStage.Intro;
            else
                await this.DealAsync();
        }
        catch (Exception ex)
        {
            this.OnStackFailed(ex);
        }
    }

    /// <summary>The page is left: no excerpt keeps playing or loading.</summary>
    public void Deactivate()
    {
        this.shown = false;
        previews.KeepOnly();
        this.IsPreviewLoading = false;
        this.StopExcerpt();
    }

    /// <summary>Puts a new stack together; the first time it asks the web services about part of the library.</summary>
    [RelayCommand]
    private async Task StartAsync()
    {
        if (this.start is { } around)
        {
            await this.DealAroundAsync(around.Text, around.Filter);
            return;
        }
        this.Notice = null;
        this.LoadingText = Strings.Discover_Loading;
        this.LoadingProgress = 0;
        this.Stage = DiscoverStage.Loading;
        try
        {
            if ((await repository.ListSimilarAsync()).Count == 0)
            {
                var progress = new Progress<(int Done, int Total)>(p => this.LoadingProgress = p.Total == 0 ? 1 : (double)p.Done / p.Total);
                await Task.Run(() => collector.CollectAsync(DiscoverCollector.FIRST_SONGS, waitForAlbums: false, progress));
            }
            await this.DealAsync();
        }
        catch (Exception ex)
        {
            this.OnStackFailed(ex);
        }
    }

    private bool CanStartFrom => !string.IsNullOrWhiteSpace(this.StartText) || !string.IsNullOrWhiteSpace(this.FromYear)
        || !string.IsNullOrWhiteSpace(this.ToYear) || this.Genre is not null;

    /// <summary>A stack around the artist or song in the text field, limited to the years and the genre.</summary>
    [RelayCommand(CanExecute = nameof(CanStartFrom))]
    private async Task StartFromAsync()
    {
        if (!TryParseYear(this.FromYear, out var from) || !TryParseYear(this.ToYear, out var to))
        {
            this.Notice = Strings.Discover_YearInvalid;
            return;
        }
        // typed the wrong way round
        if (from > to)
            (from, to) = (to, from);
        await this.DealAroundAsync(this.StartText.Trim(), new DiscoverFilter(from, to, this.Genre));
    }

    private static bool TryParseYear(string text, out int? year)
    {
        year = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < FIRST_YEAR || value > DateTime.Now.Year)
            return false;
        year = value;
        return true;
    }

    /// <summary>"OneRepublic · Rock · 2010–2013", with the parts there are.</summary>
    private static string NameOf(string start, DiscoverFilter filter)
    {
        var years = filter switch
        {
            { FromYear: { } from, ToYear: { } to } => from == to ? $"{from}" : $"{from}–{to}",
            { FromYear: { } from } => string.Format(Strings.Discover_YearsFrom, from),
            { ToYear: { } to } => string.Format(Strings.Discover_YearsTo, to),
            _ => null,
        };
        return string.Join(" · ", new[] { start, filter.Genre, years }.Where(p => !string.IsNullOrEmpty(p)));
    }

    private async Task DealAroundAsync(string text, DiscoverFilter filter)
    {
        var name = NameOf(text, filter);
        var before = this.Stage;
        this.Notice = null;
        this.LoadingProgress = 0;
        this.LoadingText = string.Format(Strings.Discover_LoadingStart, name);
        this.Stage = DiscoverStage.Loading;
        try
        {
            var found = text.Length > 0 ? await starter.FindAsync(text) : null;
            if (found is not null)
                name = NameOf(found.Name, filter);
            IReadOnlyList<DiscoverCandidate> cards = [];
            var key = settings.Load().LastFmApiKey;
            if (!filter.IsEmpty && (found is not null || text.Length == 0))
            {
                var progress = new Progress<double>(p => this.LoadingProgress = p);
                cards = await Task.Run(() => filterFinder.FindAsync(filter, found, name, key, progress));
            }
            else if (found is not null)
                cards = await Task.Run(() => collector.RankStartAsync(found));
            if (cards.Count > 0)
            {
                this.start = (text, filter);
                this.StartName = found is null ? name : string.Format(Strings.Discover_StartedFrom, name);
                this.Deal(cards, found is null ? null : SpotifyAnalyzer.ArtistKey(found.Artist));
                if (filter.Genre is not null && (string.IsNullOrEmpty(key) || filterFinder.IsLastFmRefused))
                    this.Notice = Strings.Discover_GenreNoKey;
                return;
            }
            this.Notice = string.Format(filter.IsEmpty ? Strings.Discover_StartNotFound : Strings.Discover_FilterNotFound, name);
        }
        catch (Exception ex)
        {
            log.LogWarning("No stack around a start: {Error}", ex.Message);
            this.Notice = string.Format(Strings.Discover_LoadFailed, ex.Message);
        }
        // the stack from before is still there
        this.Stage = before;
    }

    /// <summary>Back to the whole library.</summary>
    [RelayCommand]
    private async Task ClearStartAsync()
    {
        this.start = null;
        this.StartName = null;
        this.StartText = this.FromYear = this.ToYear = string.Empty;
        this.Genre = null;
        this.Notice = null;
        // never asked ListenBrainz: that starts only with the button of the intro
        if ((await repository.ListSimilarAsync()).Count > 0)
        {
            await this.StartAsync();
            return;
        }
        this.StopExcerpt();
        previews.KeepOnly();
        this.deck = null;
        this.Card = this.NextCard = null;
        this.Stage = DiscoverStage.Intro;
    }

    private void OnStackFailed(Exception ex)
    {
        log.LogWarning(ex, "No stack of recommendations");
        this.Notice = string.Format(Strings.Discover_LoadFailed, ex.Message);
        this.Stage = DiscoverStage.Intro;
    }

    private async Task DealAsync()
    {
        var cards = await Task.Run(async () => await collector.RankAsync(await collector.LoadAsync()));
        this.Deal(cards);
        _ = this.FillAsync();
    }

    private void Deal(IReadOnlyList<DiscoverCandidate> cards, string? startArtist = null)
    {
        this.deck = new DiscoverDeck(cards, Random.Shared.Next(), startArtist: startArtist);
        this.wanted = 0;
        this.ShowTop();
    }

    /// <summary>Asks about the rest of the library little by little, so the next stacks know more of the taste.</summary>
    private async Task FillAsync()
    {
        if (this.filling)
            return;
        this.filling = true;
        try
        {
            while (await Task.Run(() => collector.CollectAsync(BACKGROUND_SONGS, waitForAlbums: true)))
                await Task.Delay(BACKGROUND_PAUSE);
        }
        catch (Exception ex)
        {
            // no notice: the stack is there, and the next one tries again
            log.LogWarning("Discover stopped asking in the background: {Error}", ex.Message);
        }
        finally
        {
            this.filling = false;
        }
    }

    [RelayCommand]
    private void Want() => this.RequestSwipe(DiscoverVerdict.Wanted);

    [RelayCommand]
    private void Never() => this.RequestSwipe(DiscoverVerdict.Never);

    [RelayCommand]
    private void Later() => this.RequestSwipe(DiscoverVerdict.Later);

    /// <summary>A button or key instead of a drag.</summary>
    public void RequestSwipe(DiscoverVerdict verdict)
    {
        if (this.Card is null || !this.HasCards)
            return;
        if (this.SwipeRequested is { } swipe)
            swipe(verdict);
        else
            _ = this.DecideAsync(verdict);
    }

    /// <summary>The top card is gone: remembers the decision and shows the next one.</summary>
    public async Task DecideAsync(DiscoverVerdict verdict)
    {
        if (this.deck?.Peek() is not { } card)
            return;
        this.deck.Decide(verdict);
        this.wanted += verdict == DiscoverVerdict.Wanted ? 1 : 0;
        this.Notice = null;
        this.ShowTop();
        try
        {
            await repository.DecideAsync(card, verdict);
            if (verdict == DiscoverVerdict.Wanted)
                downloads.Add(card);
            else if (verdict == DiscoverVerdict.Never)
                this.Dismissed.Insert(0, this.NewDismissed(card.Key, card.Song));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "A decision could not be stored");
            this.Notice = string.Format(Strings.Discover_SaveFailed, ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync()
    {
        if (this.deck?.Undo() is not { } card)
            return;
        this.Stage = DiscoverStage.Cards;
        if (this.Dismissed.FirstOrDefault(d => d.Key == card.Key && !d.IsArtist) is { } dismissed)
            this.Dismissed.Remove(dismissed);
        var wasWanted = downloads.Items.Any(i => i.Key == card.Key);
        this.wanted -= wasWanted ? 1 : 0;
        if (downloads.TryRemove(card.Key))
            await repository.ForgetAsync(card.Key);
        else
            this.Notice = string.Format(Strings.Discover_UndoAdded, card.Song.Title);
        this.ShowTop();
    }

    /// <summary>Never again anything by the artist of the top card.</summary>
    [RelayCommand]
    private async Task BlockArtistAsync()
    {
        if (this.deck is not { } current || current.Peek() is not { } card)
            return;
        await repository.BlockArtistAsync(card.ArtistKey, card.Song.Artist);
        this.Dismissed.Insert(0, this.NewDismissedArtist(card.ArtistKey, card.Song.Artist));
        current.RemoveArtist(card.ArtistKey);
        this.ShowTop();
    }

    /// <summary>Plays or pauses the song of the top card; while it loads, it then stays silent.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task TogglePreviewAsync()
    {
        if (this.IsPreviewLoading)
        {
            this.playAttempt++;
            this.IsPreviewLoading = false;
            return;
        }
        if (this.excerptId < 0 && player.CurrentTrackId == this.excerptId)
            player.TogglePauseCommand.Execute(null);
        else
            await this.PlayPreviewAsync();
    }

    private void ShowTop()
    {
        if (this.deck is not { } current)
            return;
        this.StopExcerpt();
        var top = current.Peek();
        this.Card = this.ToCard(top);
        this.NextCard = this.ToCard(current.Peek(1));
        this.PrepareCover(this.Card);
        for (var i = 1; i < PREPARED; i++)
            this.PrepareCover(i == 1 ? this.NextCard : this.ToCard(current.Peek(i)));

        this.CanUndo = current.Position > 0;
        this.PositionText = string.Format(Strings.Discover_Position, Math.Min(current.Position + 1, current.Count), current.Count);
        this.PositionProgress = current.Count == 0 ? 0 : (double)current.Position / current.Count;
        this.Stage = top is not null ? DiscoverStage.Cards : current.Position > 0 ? DiscoverStage.Finished : DiscoverStage.Empty;
        this.FinishedText = string.Format(Strings.Discover_FinishedText, this.wanted, current.Position);
        _ = this.PreparePreviewsAsync();
    }

    // the card below becomes the top one: keep it, so its cover does not flicker
    private DiscoverCardViewModel? ToCard(DiscoverCandidate? candidate) =>
        candidate is null ? null
        : this.NextCard?.Candidate.Key == candidate.Key ? this.NextCard
        : new DiscoverCardViewModel(candidate);

    private async void PrepareCover(DiscoverCardViewModel? card)
    {
        if (card is not { CoverPath: null, Candidate.Song: var song } || (song.ReleaseId ?? song.VideoId) is not { } release)
            return;
        // an album of the library: its cover is there already
        var own = Path.Combine(paths.CoversDir, $"{release}.jpg");
        if (File.Exists(own))
        {
            card.CoverPath = own;
            return;
        }
        try
        {
            if (!this.coverFiles.TryGetValue(release, out var file))
                this.coverFiles[release] = file = song.ReleaseId is null ? this.DownloadCoverAsync(song) : covers.DownloadAsync(release, null, folder: finder.Folder);
            card.CoverPath = await file;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            // the card shows its placeholder; dealt again, it tries again
            this.coverFiles.Remove(release);
            log.LogInformation("No cover for a recommended song: {Error}", ex.Message);
        }
    }

    private async Task<string?> DownloadCoverAsync(DiscoverSong song)
    {
        if (song is not { VideoId: { } video, CoverUrl: { } url })
            return null;
        Directory.CreateDirectory(finder.Folder);
        var target = Path.Combine(finder.Folder, $"yt-{video}.jpg");
        return File.Exists(target) || await covers.DownloadImageAsync(url, target) ? target : null;
    }

    /// <summary>With automatic excerpts: plays the top card's and fetches those of the next cards meanwhile.</summary>
    private async Task PreparePreviewsAsync()
    {
        var next = Enumerable.Range(1, PREVIEWS_AHEAD).Select(i => this.deck?.Peek(i)).OfType<DiscoverCandidate>().ToList();
        previews.KeepOnly([this.Card?.Candidate.Key, .. next.Select(c => c.Key)]);
        this.IsPreviewLoading = false;
        if (!this.AutoPlay || !this.shown || this.Card is null)
            return;
        var playing = this.PlayPreviewAsync();
        foreach (var card in next)
            _ = previews.GetAsync(card, isAhead: true);
        await playing;
    }

    private async Task PlayPreviewAsync()
    {
        if (this.Card is not { } card)
            return;
        var attempt = ++this.playAttempt;
        this.IsPreviewLoading = true;
        var preview = await previews.GetAsync(card.Candidate);
        if (this.Card != card || attempt != this.playAttempt)
            return;
        this.IsPreviewLoading = false;
        // left the page meanwhile, or no excerpt: the card works without
        if (preview is null || !this.shown)
            return;
        var id = --this.excerptId;
        await player.ToggleAsync(new PlayRequest(id, preview.FilePath, card.Title, card.Artist, card.CoverPath, preview.Duration ?? TimeSpan.Zero,
            settings.Load().LevelPlayback ?? true ? EXCERPT_LUFS : null));
        if (this.Card == card && player.CurrentTrackId == id)
            player.Seek(preview.Start);
    }

    private void StopExcerpt()
    {
        if (this.excerptId < 0)
            _ = player.StopIfLoadedAsync(this.excerptId);
    }

    private async Task LoadDismissedAsync()
    {
        this.Dismissed.Clear();
        foreach (var (key, name) in await repository.ListBlockedArtistsAsync())
            this.Dismissed.Add(this.NewDismissedArtist(key, name));
        foreach (var decision in (await repository.ListDecisionsAsync()).Where(d => d.Verdict == DiscoverVerdict.Never))
            this.Dismissed.Add(this.NewDismissed(decision.Key, decision.Song));
    }

    private DiscoverDismissedViewModel NewDismissed(string key, DiscoverSong song) => new(song.Title, song.Artist, key, false, this.RestoreAsync);

    private DiscoverDismissedViewModel NewDismissedArtist(string key, string name) => new(name, Strings.Discover_WholeArtist, key, true, this.RestoreAsync);

    private async Task RestoreAsync(DiscoverDismissedViewModel item)
    {
        if (item.IsArtist)
            await repository.UnblockArtistAsync(item.Key);
        else
            await repository.ForgetAsync(item.Key);
        this.Dismissed.Remove(item);
    }
}
