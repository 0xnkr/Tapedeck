using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Tapedeck.Core;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.ListenBrainz;
using Tapedeck.Core.MusicBrainz;
using Tapedeck.Data;

namespace Tapedeck.Services;

/// <summary>
/// <c>--discover-report &lt;folder&gt;</c>: writes <c>discover-report.md</c> with a stack of recommendations and exits
/// without opening a window. Works on a copy of the database in that folder, which also keeps the answers of the web
/// services; the library's own database is only read. Each run asks a bit more, like the app does in the background.
/// </summary>
public static class DiscoverReportCommand
{
    public const string REPORT_NAME = "discover-report.md";
    public const string DATABASE_NAME = "discover.db";

    /// <returns>The written report.</returns>
    public static async Task<string> RunAsync(string folder, ILoggerFactory? logging)
    {
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, DATABASE_NAME);
        if (!File.Exists(copy))
            await CopyDatabaseAsync(Path.Combine(AppPaths.DefaultDataDir(), "tapedeck.db"), copy);

        var factory = new SqliteConnectionFactory(copy);
        await new Migrator(factory).MigrateAsync();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var collector = new DiscoverCollector(new TrackRepository(factory), new DiscoverRepository(factory),
            new ListenBrainzClient(http, logging?.CreateLogger<ListenBrainzClient>()),
            new MbClient(http, logging?.CreateLogger<MbClient>()),
            logging?.CreateLogger<DiscoverCollector>());
        await collector.CollectAsync(DiscoverCollector.FIRST_SONGS, waitForAlbums: false);

        var data = await collector.LoadAsync();
        var candidates = await collector.RankAsync(data);
        var report = Path.Combine(folder, REPORT_NAME);
        await File.WriteAllTextAsync(report, DiscoverReport.ToMarkdown(data, candidates, new DiscoverDeck(candidates, seed: 1)));
        logging?.CreateLogger("DiscoverReport").LogInformation("Discover report written, {Candidates} candidates", candidates.Count);
        return report;
    }

    private static async Task CopyDatabaseAsync(string database, string copy)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy }.ToString());
        await source.OpenAsync();
        await target.OpenAsync();
        source.BackupDatabase(target);
    }
}
