using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.Services;

namespace Tapedeck.Services;

/// <summary>
/// Fetches the songs to listen to, for the card on top and ahead for those below it, so a swipe is followed by sound right
/// away. Cards swiped away before their song is there cancel it.
/// </summary>
public sealed class DiscoverPreviews(DiscoverFinder finder, DiscoverDownloads downloads, ToolSetup toolSetup, ILogger<DiscoverPreviews> log)
{
    // ahead of time; the card on top never waits for these
    private const int PARALLEL_AHEAD = 2;

    private readonly SemaphoreSlim ahead = new(PARALLEL_AHEAD);
    private readonly Dictionary<string, (Task<DiscoverPreview?> Task, CancellationTokenSource Stop)> running = new(StringComparer.Ordinal);

    /// <summary>Cancels everything but the given cards.</summary>
    public void KeepOnly(params ReadOnlySpan<string?> keys)
    {
        foreach (var key in this.running.Keys.ToList())
        {
            if (keys.Contains(key))
                continue;
            this.running[key].Stop.Cancel();
            this.running.Remove(key);
        }
    }

    /// <param name="isAhead">For a card further down: takes its turn.</param>
    /// <returns>The song; <c>null</c> when there is none or the card was swiped away.</returns>
    public Task<DiscoverPreview?> GetAsync(DiscoverCandidate card, bool isAhead = false)
    {
        if (!this.running.TryGetValue(card.Key, out var entry))
        {
            var stop = new CancellationTokenSource();
            this.running[card.Key] = entry = (isAhead ? this.FetchAheadAsync(card, stop.Token) : this.FetchAsync(card, stop.Token), stop);
        }
        return entry.Task;
    }

    private async Task<DiscoverPreview?> FetchAheadAsync(DiscoverCandidate card, CancellationToken ct)
    {
        try
        {
            await this.ahead.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        try
        {
            return await this.FetchAsync(card, ct);
        }
        finally
        {
            this.ahead.Release();
        }
    }

    private async Task<DiscoverPreview?> FetchAsync(DiscoverCandidate card, CancellationToken ct)
    {
        if (downloads.IsPaused)
            return null;
        try
        {
            await toolSetup.EnsureAsync();
            ct.ThrowIfCancellationRequested();
            return await finder.GetPreviewAsync(card.Song, ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (YtThrottledException)
        {
            downloads.PauseForThrottling();
            return null;
        }
        catch (Exception ex)
        {
            log.LogWarning("A recommended song could not be fetched to listen to: {Error}", ex.Message);
            // tried again with the next swipe or when the user presses play
            this.running.Remove(card.Key);
            return null;
        }
    }
}
