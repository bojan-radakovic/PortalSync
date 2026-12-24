using Microsoft.Playwright;

namespace Worker;

/// <summary>One Chromium per worker process, started on first use and again if it crashed.</summary>
public sealed class BrowserHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public async Task<IBrowser> GetAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_browser is not { IsConnected: true })
            {
                // Start over with a new driver too: when that process dies, the old object never works again.
                _playwright?.Dispose();
                _playwright = null;
                _playwright = await Playwright.CreateAsync();
                _browser = await _playwright.Chromium.LaunchAsync();
            }

            return _browser;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }

        _playwright?.Dispose();
        _lock.Dispose();
    }
}
