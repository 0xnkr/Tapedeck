using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Tapedeck.Core.LastFm;
using Tapedeck.Core.Settings;
using Tapedeck.Resources;

namespace Tapedeck.Services;

/// <summary>
/// Asks Last.fm in the background for the genres of tracks MusicBrainz has none for. Runs only with the user's own
/// API key and waits for a running MusicBrainz lookup, which may still find genres of its own.
/// </summary>
public sealed partial class LastFmQueue(
    LastFmGenreService service,
    SettingsStore store,
    MusicBrainzQueue musicBrainz,
    ActivityService activity,
    ILogger<LastFmQueue> log) : ObservableObject
{
    private bool checkAgain;

    // failed in this run of the app: every change of the library would only fail again
    private bool paused;

    /// <summary>Tracks got genres from Last.fm; their tags are outdated now.</summary>
    public event Action<IReadOnlyList<long>>? Tagged;

    /// <summary>Last.fm refused the key or failed; the message is for a notice.</summary>
    public event Action<string>? Failed;

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    /// <summary>Last.fm answers only for accounts with a paid subscription, and the key's has none.</summary>
    [ObservableProperty]
    public partial bool IsProRequired { get; private set; }

    public bool HasKey => !string.IsNullOrWhiteSpace(store.Load().LastFmApiKey);

    /// <summary>Starts asking for all tracks without genres, unless a run is going already, there is no key or the last run failed.</summary>
    public void EnqueueMissing()
    {
        if (!this.paused)
            this.Enqueue();
    }

    /// <summary>Asks now, also after a failure.</summary>
    public void EnqueueNow()
    {
        this.Resume();
        this.Enqueue();
    }

    /// <summary>Forgets an earlier failure, e.g. because the key changed.</summary>
    public void Resume()
    {
        this.paused = false;
        this.IsProRequired = false;
    }

    private void Enqueue()
    {
        if (this.IsRunning)
        {
            this.checkAgain = true;
            return;
        }
        if (!this.HasKey || musicBrainz.IsRunning)
            return;
        _ = this.RunAsync();
    }

    private async Task RunAsync()
    {
        this.IsRunning = true;
        try
        {
            do
            {
                this.checkAgain = false;
                if (store.Load().LastFmApiKey?.Trim() is not { Length: > 0 } key || await service.CountPendingAsync() == 0)
                    break;

                LastFmSummary summary;
                using (var progress = activity.Begin(string.Format(Strings.Activity_LastFmGenres, 0, 0)))
                {
                    summary = await service.FetchAsync(key, new Progress<(int Done, int Total)>(p =>
                        progress.Update(string.Format(Strings.Activity_LastFmGenres, p.Done, p.Total))));
                }

                if (summary.Tagged.Count > 0)
                    this.Tagged?.Invoke(summary.Tagged);
                // the settings tell it; no notice at every start for something that will not change by itself
                if (summary.ProRequired)
                {
                    this.paused = this.IsProRequired = true;
                    break;
                }
                if (summary.InvalidKey)
                {
                    this.paused = true;
                    this.Failed?.Invoke(Strings.Notice_LastFmInvalidKey);
                    break;
                }
                if (summary.Failed > 0)
                {
                    this.paused = true;
                    this.Failed?.Invoke(string.Format(Strings.Notice_LastFmSomeFailed, summary.Failed));
                    break;
                }
            }
            while (this.checkAgain);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Last.fm genres stopped");
            this.paused = true;
            this.Failed?.Invoke(string.Format(Strings.Notice_LastFmFailed, ex.Message));
        }
        finally
        {
            this.IsRunning = false;
        }
    }
}
