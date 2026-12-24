using Data;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Worker;

/// <summary>
/// The portal session shared by all jobs of this process. When it expires, the first job that
/// notices logs in; the others wait and use the new session.
/// </summary>
public sealed class PortalSession(
    BrowserHost browsers, IOptions<PortalOptions> portal, IOptions<WorkerOptions> worker, ILogger<PortalSession> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _statePath = Path.GetFullPath(worker.Value.StorageStatePath);

    /// <summary>How many times this process has logged in. It also identifies the current session.</summary>
    public int Logins { get; private set; }

    /// <summary>Opens a browser context with the saved session, if there is one.</summary>
    public async Task<(IBrowserContext Context, int Session)> OpenContextAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct); // waits for a login in progress, so its result is used
        try
        {
            return (await RestoreContextAsync(ct), Logins);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Logs in, unless another job already did so after <paramref name="expiredSession"/>.</summary>
    public async Task RefreshAsync(int expiredSession, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (Logins != expiredSession)
            {
                return;
            }

            await Telemetry.StepAsync("log in", async () =>
            {
                await LogInAsync(ct);
                return true;
            });
            Logins++;
            logger.LogInformation("Logged in to the portal");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IBrowserContext> RestoreContextAsync(CancellationToken ct)
    {
        var browser = await browsers.GetAsync(ct);
        if (!File.Exists(_statePath))
        {
            return await NewContextAsync(browser, statePath: null);
        }

        try
        {
            return await NewContextAsync(browser, _statePath);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // In the same browser: if that one died, this fails too and the job is tried again. A new
            // browser would open without the session, although nothing is wrong with it.
            var context = await NewContextAsync(browser, statePath: null);
            // Only the type: the message can quote the file, and the file holds cookies.
            logger.LogWarning("The saved session cannot be used ({Error}), a new login follows", e.GetType().Name);
            return context;
        }
    }

    private async Task LogInAsync(CancellationToken ct)
    {
        await using var context = await NewContextAsync(await browsers.GetAsync(ct), statePath: null);
        await using var cancellation = context.CloseOn(ct);

        var page = await context.NewPageAsync(ct);
        await page.OpenAsync("/login");
        await page.WaitForAnyAsync("page-login");
        await FillCredentialsAsync(page, ct);
        await page.SubmitAsync(await page.ButtonAsync("Log in"));

        // A rejected login shows the login page again.
        if (await page.WaitForAnyAsync("page-orders", "page-login") == "page-login")
        {
            throw new PortalException(ErrorType.SessionError, "The portal rejected the login.");
        }

        await SaveStateAsync(await context.StorageStateAsync());
    }

    /// <summary>Playwright puts the typed text in its error messages, so those must not leave this method.</summary>
    private async Task FillCredentialsAsync(IPage page, CancellationToken ct)
    {
        try
        {
            await page.FillFieldAsync("Email", portal.Value.Email);
            await page.FillFieldAsync("Password", portal.Value.Password);
        }
        catch (Exception e) when (e is not PortalException)
        {
            ct.ThrowIfCancellationRequested();
            var type = PortalErrors.Classify(e) == ErrorType.Transient ? ErrorType.Transient : ErrorType.SessionError;
            throw new PortalException(type, "The login form could not be filled in.");
        }
    }

    /// <summary>Writes and renames, so nobody reads a half-written file. Another worker may do the same.</summary>
    private async Task SaveStateAsync(string state)
    {
        var temporaryPath = $"{_statePath}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        try
        {
            await using (var writer = new StreamWriter(temporaryPath, options))
            {
                await writer.WriteAsync(state);
            }

            File.Move(temporaryPath, _statePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private async Task<IBrowserContext> NewContextAsync(IBrowser browser, string? statePath)
    {
        var context = await browser.NewContextAsync(new() { BaseURL = portal.Value.BaseUrl, StorageStatePath = statePath });
        context.SetDefaultTimeout(worker.Value.PageTimeoutSeconds * 1000);
        return context;
    }
}
