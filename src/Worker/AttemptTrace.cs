using Microsoft.Playwright;

namespace Worker;

/// <summary>
/// Records one attempt with Playwright tracing. The files hold session cookies and page data, so only
/// the user can open their folder. Closing the context discards the trace, which is why this class
/// also closes it when the job is cancelled: it saves first.
/// </summary>
internal sealed class AttemptTrace : IAsyncDisposable
{
    private const int ScreenshotTimeoutMs = 2000;
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(5);

    private readonly IBrowserContext _context;
    private readonly string _path;
    private readonly ILogger _logger;
    private readonly Lazy<Task> _save;
    private CancellationTokenRegistration _cancellation;

    private AttemptTrace(IBrowserContext context, string path, ILogger logger)
    {
        (_context, _path, _logger) = (context, Path.GetFullPath(path), logger);
        _save = new Lazy<Task>(WriteAsync);
    }

    /// <param name="path">Where <see cref="SaveAsync"/> writes the trace. The screenshot goes next to it.</param>
    public static async Task<AttemptTrace> StartAsync(
        IBrowserContext context, string path, ILogger logger, CancellationToken ct)
    {
        await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true });
        var trace = new AttemptTrace(context, path, logger);
        trace._cancellation = ct.Register(() => _ = trace.SaveAndCloseAsync());
        return trace;
    }

    /// <summary>Saves the trace, once. A failure here is only logged: it must not hide the one we record.</summary>
    public Task SaveAsync() => _save.Value;

    /// <summary>Never throws: a file that stays behind must not change the result of a job.</summary>
    public static void Delete(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
            File.Delete(ScreenshotPath(path));
        }
        catch (DirectoryNotFoundException)
        {
            // No attempt of this run has saved a trace.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete an old trace: {Error}", e.Message);
        }
    }

    private static string ScreenshotPath(string path) => Path.ChangeExtension(path, ".png");

    private async Task SaveAndCloseAsync()
    {
        await SaveAsync();
        await _context.CloseAsync();
    }

    private async Task WriteAsync()
    {
        try
        {
            CreatePrivateFolder(Path.GetDirectoryName(_path)!);
            if (_context.Pages.LastOrDefault() is { } page)
            {
                try
                {
                    await page.ScreenshotAsync(new() { Path = ScreenshotPath(_path), Timeout = ScreenshotTimeoutMs });
                }
                catch (Exception e)
                {
                    _logger.LogWarning("No screenshot of the failure: {Error}", e.Message);
                }
            }

            await _context.Tracing.StopAsync(new() { Path = _path }).WaitAsync(SaveTimeout);
        }
        catch (Exception e)
        {
            _logger.LogWarning("No trace of the failure: {Error}", e.Message);
        }
    }

    private static void CreatePrivateFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            const UnixFileMode user = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!, user); // the mode does not apply to parents
            Directory.CreateDirectory(folder, user);
        }
    }

    public ValueTask DisposeAsync() => _cancellation.DisposeAsync();
}
