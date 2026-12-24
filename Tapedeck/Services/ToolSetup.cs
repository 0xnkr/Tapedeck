using System;
using System.Threading.Tasks;
using Tapedeck.Core.Services;
using Tapedeck.Resources;

namespace Tapedeck.Services;

/// <summary>Gets yt-dlp, ffmpeg and the JS runtime ready once on first use, with the activity toast; shared by all pages that call yt-dlp.</summary>
public sealed class ToolSetup(IToolHost tools, ActivityService activity)
{
    private Task? ready;

    public async Task EnsureAsync()
    {
        try
        {
            if (tools.IsReady)
                return;
            // the phone only unpacks what ships with the app, the desktop downloads it
            using (activity.Begin(OperatingSystem.IsAndroid() ? Strings.Activity_PreparingTools : Strings.Activity_InstallingTools))
            {
                // one setup for all that ask meanwhile; a finished one is over, a tool may have gone since
                if (this.ready is null or { IsCompleted: true })
                    this.ready = tools.SetupAsync();
                await this.ready;
            }
        }
        catch
        {
            this.ready = null;
            throw;
        }
    }
}
