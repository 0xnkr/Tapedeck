using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tapedeck.Core.Audio;
using Tapedeck.Core.Lyrics;
using Tapedeck.Core.Models;

namespace Tapedeck.Core.Services;

/// <summary>
/// Downloads a track as Opus into the flat library: first into the temp folder under its video ID,
/// then renamed to <c>Artist - Title.opus</c> and tagged.
/// </summary>
public sealed class DownloadService(
    ITrackRepository repository,
    IToolHost tools,
    TagWriter tagWriter,
    LoudnessMeter loudness,
    AudioFeatureExtractor sound,
    AppPaths paths,
    ILogger<DownloadService>? logger = null)
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    public const string FORMAT = "opus";

    // measured: about one download in four is refused, mostly not twice in a row
    private static readonly TimeSpan[] RETRY_DELAYS = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6)];

    // choosing a free file name and taking it is one step for all downloads of the app
    private static readonly SemaphoreSlim NAMING = new(1, 1);

    public async Task DownloadAsync(long trackId, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var track = await repository.GetDisplayAsync(trackId)
                    ?? throw new InvalidOperationException($"Track {trackId} does not exist.");

        this.log.LogInformation("Downloading {VideoId} ({Artist} - {Title})", track.VideoId, track.Artist, track.Title);
        var watch = Stopwatch.StartNew();
        await repository.UpdateDownloadStateAsync(trackId, DownloadStatus.Downloading);
        Directory.CreateDirectory(paths.TempDir);
        Directory.CreateDirectory(paths.LibraryDir);

        try
        {
            var downloaded = await this.FetchAsync(track, progress, ct);

            string fileName;
            // parallel downloads of two songs with the same name must not pick the same free name
            await NAMING.WaitAsync(ct);
            try
            {
                fileName = FileNaming.ChooseForTrack(track.FilePath, track.Artist, track.Title, track.VideoId, FORMAT,
                    name => File.Exists(paths.ToLibraryPath(name)));
                // overwrite only ever hits the track's own file from an earlier download
                File.Move(downloaded, paths.ToLibraryPath(fileName), overwrite: true);
                // a correction since the last download gave the file a new name; drop the outdated copy
                if (track.FilePath is { } oldFile && !string.Equals(oldFile, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(paths.ToLibraryPath(oldFile));
                    // writing the tags below puts a new one next to the new name
                    LrcSidecar.DeleteOwn(paths.ToLibraryPath(oldFile));
                }
            }
            finally
            {
                NAMING.Release();
            }

            await repository.UpdateDownloadStateAsync(trackId, DownloadStatus.Downloading, fileName, FORMAT);
            await this.MeasureLoudnessAsync(trackId, fileName, ct);
            await this.MeasureSoundAsync(trackId, fileName, ct);
            await tagWriter.WriteTagsAsync(trackId);
            await repository.UpdateDownloadStateAsync(trackId, DownloadStatus.Done);
            this.log.LogInformation("Downloaded {VideoId} as {File} ({Megabytes:0.0} MB in {Seconds:0.0} s)", track.VideoId,
                fileName, new FileInfo(paths.ToLibraryPath(fileName)).Length / 1048576.0, watch.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            // a cancelled repeat download leaves the earlier file in place
            var hadFile = track.FilePath is { } file && File.Exists(paths.ToLibraryPath(file));
            this.log.LogInformation("Download of {VideoId} cancelled", track.VideoId);
            await repository.UpdateDownloadStateAsync(trackId, hadFile ? DownloadStatus.Done : DownloadStatus.Pending);
            this.CleanTemp(track.VideoId);
            throw;
        }
        catch (Exception ex)
        {
            this.log.LogError(ex, "Download of {VideoId} failed", track.VideoId);
            await repository.UpdateDownloadStateAsync(trackId, DownloadStatus.Error, errorMsg: ex.Message);
            this.CleanTemp(track.VideoId);
            throw;
        }
    }

    /// <summary>Downloads the audio; a refusal of YouTube that has nothing to do with the video is tried again.</summary>
    private async Task<string> FetchAsync(TrackDisplay track, IProgress<double>? progress, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await YtDlpDownload.RunAsync(tools, track.Url, Path.Combine(paths.TempDir, $"{track.VideoId}.%(ext)s"), FORMAT,
                    progress, ct, this.log);
            }
            catch (InvalidOperationException ex) when (attempt < RETRY_DELAYS.Length && YtDlpDownload.IsRandomRefusal(ex.Message))
            {
                this.log.LogInformation("YouTube refused {VideoId}, trying again in {Seconds} s", track.VideoId, RETRY_DELAYS[attempt].TotalSeconds);
                this.CleanTemp(track.VideoId);
                progress?.Report(0);
                await Task.Delay(RETRY_DELAYS[attempt], ct);
            }
        }
    }

    /// <summary>
    /// Measures the new file, so its track gain goes into the tags right away. A failed measurement does not
    /// fail the download: the track then simply has no gain, like before.
    /// </summary>
    private async Task MeasureLoudnessAsync(long trackId, string fileName, CancellationToken ct)
    {
        try
        {
            await repository.SetLoudnessAsync(trackId, await loudness.MeasureAsync(paths.ToLibraryPath(fileName), ct));
        }
        catch (InvalidOperationException ex)
        {
            // the background measurement (LoudnessQueue in the app) tries it again later
            this.log.LogWarning("Could not measure the loudness of {File}: {Error}", fileName, ex.Message);
        }
    }

    /// <summary>
    /// Measures how the new file sounds for the phone's recommendations. A failed measurement does not fail the
    /// download; the background queue (AudioFeatureQueue in the app) tries it again later.
    /// </summary>
    private async Task MeasureSoundAsync(long trackId, string fileName, CancellationToken ct)
    {
        try
        {
            var features = await sound.ExtractAsync(paths.ToLibraryPath(fileName), ct);
            await repository.SetAudioFeaturesAsync(trackId, features?.Format(), AudioAnalysis.VERSION);
        }
        catch (InvalidOperationException ex)
        {
            this.log.LogWarning("Could not measure the sound of {File}: {Error}", fileName, ex.Message);
        }
    }

    private void CleanTemp(string videoId)
    {
        foreach (var file in Directory.EnumerateFiles(paths.TempDir, $"{videoId}.*"))
        {
            try { File.Delete(file); }
            catch (IOException) { /* file still locked, will be overwritten on the next run */ }
        }
    }
}
