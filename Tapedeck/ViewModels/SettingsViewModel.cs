using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapedeck.Core;
using Tapedeck.Core.Apple;
using Tapedeck.Core.LastFm;
using Tapedeck.Core.Lyrics;
using Tapedeck.Core.Playlists;
using Tapedeck.Core.Services;
using Tapedeck.Core.Settings;
using Tapedeck.Core.Updates;
using Tapedeck.Resources;
using Tapedeck.Services;
using Tapedeck.Theme;

namespace Tapedeck.ViewModels;

/// <summary>UI languages offered in the settings.</summary>
public enum LanguageChoice
{
    System,
    English,
    German,
}

/// <summary>One accent swatch in the settings.</summary>
public partial class AccentOptionViewModel(string hex, Action<string> select) : ViewModelBase
{
    public string Hex { get; } = hex;

    public string Label => string.Format(Strings.Settings_AccentPreset, this.Hex);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => select(this.Hex);
}

/// <summary>One open source project in the credits; opens its website or its license text.</summary>
public partial class CreditViewModel(Credit credit, IPlatformService platform, Func<Credit, Task> showLicense) : ViewModelBase
{
    public string Name => credit.Name;

    public string Purpose => credit.Purpose;

    public string License => credit.License;

    public string OpenLabel => string.Format(Strings.Settings_CreditOpen, credit.Name);

    public string LicenseLabel => string.Format(Strings.Settings_CreditLicense, credit.License, credit.Name);

    [RelayCommand]
    private Task OpenAsync() => platform.OpenUrlAsync(credit.Url);

    [RelayCommand]
    private Task ShowLicenseAsync() => showLicense(credit);
}

/// <summary>Settings page: library folder, language, accent, the bundled tools and the open source credits.</summary>
public partial class SettingsViewModel : ViewModelBase
{
    private readonly SettingsStore store;
    private readonly AppPaths paths;
    private readonly LibraryMover mover;
    private readonly IToolHost tools;
    private readonly IAccentService accent;
    private readonly ActivityService activity;
    private readonly IPlatformService platform;
    private readonly PlaylistSync playlistSync;
    private readonly DialogService dialogs;
    private readonly PlayerService player;
    private readonly LastFmQueue lastFm;
    private readonly LastFmGenreService lastFmGenres;
    private readonly ITrackRepository repository;
    private readonly LibraryViewModel library;
    private readonly LyricsQueue lyrics;
    private readonly LyricsService lyricsService;
    private readonly UpdateChecker updates;
    private readonly AppleExportQueue apple;
    // GitHub is asked once per start, when the settings are first shown
    private bool updateChecked;

    private const string LASTFM_KEY_URL = "https://www.last.fm/api/account/create";

    // encoding one track to AAC with ffmpeg, for the estimate when switching to Apple
    private const double APPLE_SECONDS_PER_TRACK = 1.5;

    public SettingsViewModel(SettingsStore store, AppPaths paths, LibraryMover mover, IToolHost tools,
        IAccentService accent, ActivityService activity, IPlatformService platform, PlaylistSync playlistSync,
        DialogService dialogs, PlayerService player, LastFmQueue lastFm, LastFmGenreService lastFmGenres,
        ITrackRepository repository, LibraryViewModel library, LyricsQueue lyrics, LyricsService lyricsService,
        UpdateChecker updates, AppleExportQueue apple)
    {
        this.updates = updates;
        this.apple = apple;
        this.TargetSystemChoices = Enum.GetValues<TargetSystem>()
            .Select(t => new MenuChoice(SystemName(t), new RelayCommand(() => this.TargetSystem = t)))
            .ToList();
        this.lyrics = lyrics;
        this.lyricsService = lyricsService;
        this.repository = repository;
        this.library = library;
        this.TargetPlayerChoices = Enum.GetValues<TargetPlayer>()
            .Select(p => new MenuChoice(PlayerName(p), new RelayCommand(() => this.TargetPlayer = p)))
            .ToList();
        this.player = player;
        this.lastFm = lastFm;
        this.lastFmGenres = lastFmGenres;
        this.store = store;
        this.paths = paths;
        this.mover = mover;
        this.tools = tools;
        this.accent = accent;
        this.activity = activity;
        this.platform = platform;
        this.playlistSync = playlistSync;
        this.dialogs = dialogs;

        this.Accents = accent.PresetHexes.Select(hex => new AccentOptionViewModel(hex, this.SelectAccent)).ToList();
        this.OwnCredit = this.NewCredit(Tapedeck.Credits.TAPEDECK);
        this.Credits = Tapedeck.Credits.ALL.Select(this.NewCredit).ToList();
        this.AlsoIncluded = Tapedeck.Credits.ALSO_INCLUDED.Select(this.NewCredit).ToList();
        var settings = store.Load();
        this.Language = FromCode(settings.Language);
        this.MusicBrainzAuto = settings.MusicBrainzAuto ?? true;
        this.AskBeforeKeep = settings.KeepDeletesFiles is null;
        this.LevelPlayback = settings.LevelPlayback ?? true;
        this.LastFmApiKey = settings.LastFmApiKey ?? string.Empty;
        lastFm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LastFmQueue.IsRunning) && !lastFm.IsRunning)
                _ = this.CountLastFmPendingAsync();
            if (e.PropertyName == nameof(LastFmQueue.IsProRequired))
                this.OnPropertyChanged(nameof(this.IsLastFmProRequired));
        };
        this.ParallelDownloads = Math.Clamp(settings.ParallelDownloads ?? AppSettings.DEFAULT_PARALLEL_DOWNLOADS, 1, AppSettings.MAX_PARALLEL_DOWNLOADS);
        this.TargetPlayer = TargetPlayerCode.Parse(settings.TargetPlayer);
        this.LyricsAuto = settings.LyricsAuto ?? true;
        lyrics.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LyricsQueue.IsRunning) && !lyrics.IsRunning)
                _ = this.CountLyricsPendingAsync();
        };
        this.TargetSystem = TargetSystemCode.Parse(settings.TargetSystem);
        this.LibraryDir = paths.LibraryDir;
        this.AppleExportDir = paths.AppleExportDir;
        this.MarkSelectedAccent();
        activity.PropertyChanged += this.OnActivityChanged;
    }

    public IReadOnlyList<AccentOptionViewModel> Accents { get; }

    /// <summary>Tapedeck's own license, above the credits.</summary>
    public CreditViewModel OwnCredit { get; }

    public IReadOnlyList<CreditViewModel> Credits { get; }

    /// <summary>Libraries that come along with the credited ones.</summary>
    public IReadOnlyList<CreditViewModel> AlsoIncluded { get; }

    [ObservableProperty]
    public partial LanguageChoice Language { get; set; }

    [ObservableProperty]
    public partial string CustomAccent { get; set; } = string.Empty;

    /// <summary>Look up new tracks on MusicBrainz after an import.</summary>
    [ObservableProperty]
    public partial bool MusicBrainzAuto { get; set; }

    /// <summary>The player plays all tracks equally loud, from the next track on.</summary>
    [ObservableProperty]
    public partial bool LevelPlayback { get; set; }

    /// <summary>"Keep this one" asks before removing duplicates; switched off by "don't ask again" in that dialog.</summary>
    [ObservableProperty]
    public partial bool AskBeforeKeep { get; set; }

    [ObservableProperty]
    public partial string LibraryDir { get; private set; }

    /// <summary>On the computer the folder is copied to the phone; on the phone the players find it right where it is.</summary>
    public string LibraryHint { get; } = OperatingSystem.IsAndroid() ? Strings.Settings_LibraryHintPhone : Strings.Settings_LibraryHint;

    /// <summary>Version and build of the running app, e.g. <c>1.0.0 · 2e02d19</c>.</summary>
    public string AppVersion => AppInfo.DISPLAY;

    /// <summary>A newer release on GitHub; <c>null</c> while up to date or not asked yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateLabel))]
    public partial AvailableUpdate? Update { get; private set; }

    public string UpdateLabel => this.Update is { } update ? string.Format(Strings.Settings_UpdateAvailable, update.Version) : string.Empty;

    /// <summary>
    /// The phone downloads the new APK right away (installed from the notification), the computer opens the release
    /// page with its notes and the new .exe.
    /// </summary>
    [RelayCommand]
    private Task OpenUpdateAsync() => this.Update is not { } update ? Task.CompletedTask
        : this.platform.OpenUrlAsync(OperatingSystem.IsAndroid() && update.ApkUrl is { } apk ? apk : update.PageUrl);

    /// <summary>The log can be opened; without write access to the app data folder there is none.</summary>
    public bool HasLog => FileLog.Current is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateYtDlpCommand))]
    public partial string? YtDlpVersion { get; private set; }

    /// <summary>A tool is missing or does not start.</summary>
    [ObservableProperty]
    public partial bool NeedsTools { get; private set; }

    [ObservableProperty]
    public partial string? FFmpegVersion { get; private set; }

    [ObservableProperty]
    public partial string? JsRuntimeVersion { get; private set; }

    /// <summary>The JS runtime yt-dlp uses on this platform, e.g. Deno.</summary>
    public string JsRuntimeName => this.tools.JsRuntimeName;

    /// <summary>The user's own Last.fm API key; empty turns Last.fm off.</summary>
    [ObservableProperty]
    public partial string LastFmApiKey { get; set; } = string.Empty;

    public bool IsLastFmProRequired => this.lastFm.IsProRequired;

    /// <summary>Tracks without genres that Last.fm was not asked for yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastFmFetchLabel))]
    [NotifyCanExecuteChangedFor(nameof(FetchLastFmCommand))]
    public partial int LastFmPending { get; private set; }

    public string LastFmFetchLabel => string.Format(Strings.Settings_LastFmFetch, this.LastFmPending);

    private bool CanFetchLastFm => this.LastFmPending > 0 && this.LastFmApiKey.Trim().Length > 0;

    /// <summary>Last error, shown below the header.</summary>
    [ObservableProperty]
    public partial string? Notice { get; private set; }

    /// <summary>Reads the tool versions; called whenever the page is shown.</summary>
    [RelayCommand]
    private async Task LoadAsync()
    {
        // the duplicate dialog may have been told not to ask again meanwhile
        this.AskBeforeKeep = this.store.Load().KeepDeletesFiles is null;
        var versions = await this.tools.GetVersionsAsync();
        this.YtDlpVersion = versions.YtDlp;
        this.FFmpegVersion = versions.FFmpeg;
        this.JsRuntimeVersion = versions.JsRuntime;
        this.NeedsTools = versions.YtDlp is null || versions.FFmpeg is null || versions.JsRuntime is null;
        await this.CountLastFmPendingAsync();
        await this.CountLyricsPendingAsync();
        await this.apple.UpdateCountsAsync();
        if (!this.updateChecked)
        {
            this.updateChecked = true;
            this.Update = await this.updates.CheckAsync(AppInfo.VERSION);
        }
    }

    private async Task CountLastFmPendingAsync() => this.LastFmPending = await this.lastFmGenres.CountPendingAsync();

    /// <summary>Ask LRCLIB in the background for the lyrics of downloaded tracks.</summary>
    [ObservableProperty]
    public partial bool LyricsAuto { get; set; }

    partial void OnLyricsAutoChanged(bool value)
    {
        // also reached when the constructor shows the stored choice
        if ((this.store.Load().LyricsAuto ?? true) == value)
            return;
        this.store.Update(s => s with { LyricsAuto = value });
        if (value)
            this.lyrics.EnqueueMissing();
    }

    /// <summary>Downloaded tracks LRCLIB was not asked for yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LyricsFetchLabel))]
    [NotifyCanExecuteChangedFor(nameof(FetchLyricsCommand))]
    public partial int LyricsPending { get; private set; }

    public string LyricsFetchLabel => string.Format(Strings.Settings_LyricsFetch, this.LyricsPending);

    private bool CanFetchLyrics => this.LyricsPending > 0;

    private async Task CountLyricsPendingAsync() => this.LyricsPending = await this.lyricsService.CountPendingAsync();

    /// <summary>Asks LRCLIB for the lyrics of all tracks that have none yet, also when automatic lookups are off.</summary>
    [RelayCommand(CanExecute = nameof(CanFetchLyrics))]
    private void FetchLyrics() => this.lyrics.EnqueueNow();

    partial void OnLastFmApiKeyChanged(string value)
    {
        var key = value.Trim();
        this.store.Update(s => s with { LastFmApiKey = key.Length > 0 ? key : null });
        this.lastFm.Resume();
        this.FetchLastFmCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Asks Last.fm for the genres of all tracks that have none yet.</summary>
    [RelayCommand(CanExecute = nameof(CanFetchLastFm))]
    private void FetchLastFm() => this.lastFm.EnqueueNow();

    [RelayCommand]
    private Task OpenLastFmKeyPageAsync() => this.platform.OpenUrlAsync(LASTFM_KEY_URL);

    partial void OnLanguageChanged(LanguageChoice value) =>
        this.store.Update(s => s with { Language = ToCode(value) });

    /// <summary>How many tracks a batch downloads at once.</summary>
    [ObservableProperty]
    public partial int ParallelDownloads { get; set; }

    // the default is stored as null, so it keeps following the platform (a phone takes fewer) instead of being frozen
    // the first time the settings are opened
    partial void OnParallelDownloadsChanged(int value) =>
        this.store.Update(s => s with { ParallelDownloads = value == AppSettings.DEFAULT_PARALLEL_DOWNLOADS ? null : value });

    /// <summary>The phone player the tags are written for.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetPlayerText))]
    public partial TargetPlayer TargetPlayer { get; set; }

    public string TargetPlayerText => PlayerName(this.TargetPlayer);

    public IReadOnlyList<MenuChoice> TargetPlayerChoices { get; }

    partial void OnTargetPlayerChanged(TargetPlayer value) => _ = this.ChangeTargetPlayerAsync(value);

    /// <summary>
    /// Stores the new player and marks the tagged files as outdated, so "Write tags (N)" adds or removes the
    /// fields this player needs.
    /// </summary>
    private async Task ChangeTargetPlayerAsync(TargetPlayer value)
    {
        var code = TargetPlayerCode.Of(value);
        // also reached when the constructor shows the stored player
        if (this.store.Load().TargetPlayer == code)
            return;

        this.store.Update(s => s with { TargetPlayer = code });
        try
        {
            var ids = await this.repository.MarkGainTagsOutdatedAsync();
            await this.library.RefreshRowsAsync(ids);
            if (ids.Count > 0)
                this.activity.Confirm(ids.Count == 1
                    ? Strings.Confirm_TargetPlayerChanged_One
                    : string.Format(Strings.Confirm_TargetPlayerChanged_Other, ids.Count));
        }
        catch (Exception ex)
        {
            this.Notice = string.Format(Strings.Notice_TargetPlayerFailed, ex.Message);
        }
    }

    /// <summary>A phone only plays its own library; the choice is for the computer.</summary>
    public bool ShowTargetSystem { get; } = !OperatingSystem.IsAndroid();

    /// <summary>Google keeps the Opus library as it is, Apple also gets the .m4a copies.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetSystemText), nameof(IsApple), nameof(ShowTargetPlayer))]
    public partial TargetSystem TargetSystem { get; set; }

    public string TargetSystemText => SystemName(this.TargetSystem);

    public IReadOnlyList<MenuChoice> TargetSystemChoices { get; }

    public bool IsApple => this.TargetSystem == TargetSystem.Apple;

    /// <summary>The phone player only matters for the Opus files on Android.</summary>
    public bool ShowTargetPlayer => !this.IsApple;

    /// <summary>The Apple export, for its state and folder.</summary>
    public AppleExportQueue AppleExport => this.apple;

    [ObservableProperty]
    public partial string AppleExportDir { get; private set; } = string.Empty;

    partial void OnTargetSystemChanged(TargetSystem value) => _ = this.ChangeTargetSystemAsync(value);

    /// <summary>
    /// Stores the new target system. Switching to Apple first tells how many copies are made and how long it takes;
    /// cancelling stays with Google.
    /// </summary>
    private async Task ChangeTargetSystemAsync(TargetSystem value)
    {
        // also reached when the constructor shows the stored choice, and when a cancelled switch goes back
        if (TargetSystemCode.Parse(this.store.Load().TargetSystem) == value)
            return;

        if (value == TargetSystem.Apple)
        {
            var counts = await this.CountAppleAsync();
            var minutes = Math.Max(1, (int)Math.Ceiling(counts.Pending * APPLE_SECONDS_PER_TRACK / 60));
            var answer = counts.Pending == 0 ? new ConfirmResult(false) : await this.dialogs.ConfirmAsync(new ConfirmRequest(
                Strings.AppleSwitch_Title,
                string.Format(Strings.AppleSwitch_Message, counts.Pending, this.paths.AppleExportDir, minutes),
                Strings.AppleSwitch_Confirm));
            if (answer is null)
            {
                this.TargetSystem = TargetSystem.Google;
                return;
            }
        }

        this.store.Update(s => s with { TargetSystem = TargetSystemCode.Of(value) });
        await this.apple.ApplySettingsAsync();
    }

    private async Task<AppleExportCounts> CountAppleAsync()
    {
        await this.apple.UpdateCountsAsync();
        return this.apple.Counts;
    }

    [RelayCommand]
    private void ExportAppleNow() => this.apple.ExportNow();

    [RelayCommand]
    private Task OpenAppleFolderAsync()
    {
        Directory.CreateDirectory(this.paths.AppleExportDir);
        return this.platform.OpenFolderAsync(this.paths.AppleExportDir);
    }

    /// <summary>
    /// Picks another Apple folder. It must not overlap the library, whose Opus files and playlists go to the phone.
    /// The copies in the old folder are deleted and written anew into the new one.
    /// </summary>
    [RelayCommand]
    private async Task ChangeAppleFolderAsync()
    {
        this.Notice = null;
        if (!this.apple.CanChangeFolder)
            return;
        try
        {
            var folder = await this.platform.PickFolderAsync(Strings.Settings_ChooseFolder, this.paths.AppleExportDir);
            if (folder is null || IsSameOrInside(folder, this.paths.AppleExportDir) && IsSameOrInside(this.paths.AppleExportDir, folder))
                return;
            if (IsSameOrInside(folder, this.paths.LibraryDir) || IsSameOrInside(this.paths.LibraryDir, folder))
            {
                this.Notice = Strings.AppleFolder_InsideLibrary;
                return;
            }

            // fails early when the folder cannot be written, before the old copies are gone
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".tapedeck-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, string.Empty);
            File.Delete(probe);

            await this.apple.ChangeFolderAsync(folder);
            this.AppleExportDir = folder;
        }
        catch (Exception ex)
        {
            this.Notice = string.Format(Strings.Notice_AppleFolderFailed, ex.Message);
        }
    }

    private static bool IsSameOrInside(string folder, string parent)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar;
        return a.StartsWith(b, comparison);
    }

    private static string SystemName(TargetSystem system) => system switch
    {
        TargetSystem.Apple => Strings.Settings_TargetSystemApple,
        _ => Strings.Settings_TargetSystemGoogle,
    };

    private static string PlayerName(TargetPlayer player) => player switch
    {
        TargetPlayer.PixelPlayer => Strings.Settings_TargetPlayerPixelPlayer,
        _ => Strings.Settings_TargetPlayerStandard,
    };

    partial void OnMusicBrainzAutoChanged(bool value) =>
        this.store.Update(s => s with { MusicBrainzAuto = value });

    partial void OnLevelPlaybackChanged(bool value) =>
        this.store.Update(s => s with { LevelPlayback = value });

    // without asking, the copies' files go too, as the dialog suggests
    partial void OnAskBeforeKeepChanged(bool value) =>
        this.store.Update(s => s with { KeepDeletesFiles = value ? null : s.KeepDeletesFiles ?? true });

    [RelayCommand]
    private void ApplyCustomAccent()
    {
        if (this.CustomAccent.Trim().Length == 0)
            return;
        this.SelectAccent(this.CustomAccent);
    }

    private CreditViewModel NewCredit(Credit credit) => new(credit, this.platform, this.ShowLicenseAsync);

    private Task ShowLicenseAsync(Credit credit) =>
        this.dialogs.ShowLicenseAsync(new LicenseDialogViewModel(credit, this.platform, this.activity));

    private void SelectAccent(string hex)
    {
        if (!this.accent.TryApply(hex))
        {
            this.Notice = string.Format(Strings.Settings_AccentInvalid, hex);
            return;
        }

        this.Notice = null;
        this.store.Update(s => s with { Accent = this.accent.AccentHex });
        this.MarkSelectedAccent();
    }

    private void MarkSelectedAccent()
    {
        var current = this.accent.AccentHex;
        foreach (var option in this.Accents)
            option.IsSelected = string.Equals(option.Hex, current, StringComparison.OrdinalIgnoreCase);
        this.CustomAccent = this.Accents.Any(o => o.IsSelected) ? string.Empty : current;
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ChangeLibraryAsync()
    {
        this.Notice = null;
        string? folder;
        try
        {
            folder = await this.platform.PickFolderAsync(Strings.Settings_ChooseFolder, this.paths.LibraryDir);
        }
        catch (Exception ex)
        {
            // the command would swallow it, and the tap would seem to do nothing
            this.Notice = string.Format(Strings.Notice_MoveFailed, ex.Message);
            return;
        }
        if (folder is null)
            return;

        var check = await this.mover.CheckAsync(folder);
        if (!check.IsOk)
        {
            this.Notice = check.Problem switch
            {
                MoveProblem.SameFolder => Strings.Move_SameFolder,
                MoveProblem.InsideCurrentFolder => Strings.Move_InsideCurrentFolder,
                MoveProblem.NotWritable => Strings.Move_NotWritable,
                _ => string.Format(Strings.Move_NameTaken, check.FileName),
            };
            return;
        }

        try
        {
            // the playing file moves too, so it has to be closed first
            await this.player.StopAsync();
            int moved;
            var oldDir = this.paths.LibraryDir;
            using (var progress = this.activity.Begin(string.Format(Strings.Activity_MovingLibrary, 0, "…")))
            {
                moved = await this.mover.MoveAsync(folder, new Progress<(int Done, int Total)>(p =>
                    progress.Update(string.Format(Strings.Activity_MovingLibrary, p.Done, p.Total))));
            }

            this.store.Update(s => s with { LibraryDir = folder });
            // the .m3u8 files are written anew next to the moved tracks
            this.playlistSync.RemoveExported(oldDir);
            await this.playlistSync.SyncNowAsync();
            this.LibraryDir = folder;
            this.activity.Confirm(string.Format(Strings.Confirm_LibraryMoved, moved));
        }
        catch (Exception ex)
        {
            this.Notice = string.Format(Strings.Notice_MoveFailed, ex.Message);
        }
    }

    /// <summary>Opens <c>log.txt</c> in the text editor, e.g. to attach it to a bug report.</summary>
    [RelayCommand]
    private Task OpenLogAsync() =>
        FileLog.Current is { } log ? this.platform.OpenFileAsync(log.Path) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanUpdateYtDlp))]
    private async Task UpdateYtDlpAsync()
    {
        this.Notice = null;
        try
        {
            using (this.activity.Begin(Strings.Activity_UpdatingYtDlp))
                await this.tools.UpdateYtDlpAsync();
            await this.LoadAsync();
            this.activity.Confirm(string.Format(Strings.Confirm_YtDlpUpdated, this.YtDlpVersion));
        }
        catch (Exception ex)
        {
            this.Notice = string.Format(Strings.Notice_UpdateFailed, ex.Message);
        }
    }

    /// <summary>Downloads the tools that are missing or do not start.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task InstallToolsAsync()
    {
        this.Notice = null;
        try
        {
            using (this.activity.Begin(OperatingSystem.IsAndroid() ? Strings.Activity_PreparingTools : Strings.Activity_InstallingTools))
                await Task.Run(this.tools.RepairAsync);
            await this.LoadAsync();
            if (this.NeedsTools)
                this.Notice = Strings.Notice_ToolsDoNotStart;
            else
                this.activity.Confirm(Strings.Confirm_ToolsInstalled);
        }
        catch (Exception ex)
        {
            this.Notice = string.Format(Strings.Notice_ToolsFailed, ex.Message);
        }
    }

    private bool IsIdle() => !this.activity.IsBusy;

    private bool CanUpdateYtDlp() => this.YtDlpVersion is not null && this.IsIdle();

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ActivityService.IsBusy))
            return;
        this.ChangeLibraryCommand.NotifyCanExecuteChanged();
        this.UpdateYtDlpCommand.NotifyCanExecuteChanged();
        this.InstallToolsCommand.NotifyCanExecuteChanged();
    }

    private static LanguageChoice FromCode(string? code) => code switch
    {
        "en" => LanguageChoice.English,
        "de" => LanguageChoice.German,
        _ => LanguageChoice.System,
    };

    private static string? ToCode(LanguageChoice choice) => choice switch
    {
        LanguageChoice.English => "en",
        LanguageChoice.German => "de",
        _ => null,
    };
}
