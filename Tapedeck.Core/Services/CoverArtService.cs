namespace Tapedeck.Core.Services;

/// <summary>
/// Downloads the square front cover of a release from the Cover Art Archive into the app data folder.
/// Tracks of the same release share the file.
/// </summary>
public sealed class CoverArtService(AppPaths paths, HttpClient http)
{
    private const string BASE_URL = "https://coverartarchive.org/";

    /// <summary>500 px is plenty for a phone and keeps the files small; tagged into every track of the album.</summary>
    private const string SIZE = "front-500";

    /// <returns>Local path, or <c>null</c> when neither the release nor its release group has a front cover.</returns>
    /// <param name="folder">Where to keep the file; <c>null</c> for the covers of the library.</param>
    public async Task<string?> DownloadAsync(string releaseId, string? releaseGroupId, CancellationToken ct = default, string? folder = null)
    {
        folder ??= paths.CoversDir;
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, $"{releaseId}.jpg");
        if (File.Exists(target))
            return target;

        var sources = new List<string> { $"{BASE_URL}release/{releaseId}/{SIZE}" };
        // another edition of the album often has the cover this one lacks
        if (!string.IsNullOrEmpty(releaseGroupId))
            sources.Add($"{BASE_URL}release-group/{releaseGroupId}/{SIZE}");

        foreach (var url in sources)
        {
            if (await this.DownloadImageAsync(url, target, ct))
                return target;
        }

        return null;
    }

    /// <summary>Any image from the web, e.g. a cover YouTube Music names.</summary>
    /// <returns><c>false</c> when the server does not have it.</returns>
    public async Task<bool> DownloadImageAsync(string url, string target, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
            return false;

        // write to a temp file first, so a cancelled download never leaves half an image behind
        var temp = target + ".tmp";
        await using (var file = File.Create(temp))
            await response.Content.CopyToAsync(file, ct);
        File.Move(temp, target, overwrite: true);
        return true;
    }
}
