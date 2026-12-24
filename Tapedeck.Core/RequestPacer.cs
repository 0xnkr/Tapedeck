namespace Tapedeck.Core;

/// <summary>Spaces the starts of the requests to one web service, however many callers there are.</summary>
public sealed class RequestPacer(TimeSpan interval)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTime last = DateTime.MinValue;

    public async Task WaitAsync(CancellationToken ct = default)
    {
        await this.gate.WaitAsync(ct);
        try
        {
            var wait = this.last + interval - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            this.last = DateTime.UtcNow;
        }
        finally
        {
            this.gate.Release();
        }
    }
}
