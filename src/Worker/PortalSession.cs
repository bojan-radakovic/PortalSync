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

            await LogInAsync(ct);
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
        if (File.Exists(_statePath))
        {
            try
            {
                return await NewContextAsync(_statePath, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && PortalErrors.Classify(e) != ErrorType.Transient)
            {
                // A crashed browser says nothing about the session, so that error goes on to the retry.
                // Only the type: the message can quote the file, and the file holds cookies.
                logger.LogWarning("The saved session cannot be used ({Error}), a new login follows", e.GetType().Name);
            }
        }

        return await NewContextAsync(statePath: null, ct);
    }

    private async Task LogInAsync(CancellationToken ct)
    {
        await using var context = await NewContextAsync(statePath: null, ct);
        await using var cancellation = context.CloseOn(ct);

        var page = await context.NewPageAsync(ct);
        await page.OpenAsync("/login");
        await page.WaitForAnyAsync("page-login");
        await FillCredentialsAsync(await page.FieldAsync("Email"), await page.FieldAsync("Password"), ct);
        await page.SubmitAsync(await page.ButtonAsync("Log in"));

        // A rejected login shows the login page again.
        if (await page.WaitForAnyAsync("page-orders", "page-login") == "page-login")
        {
            throw new PortalException(ErrorType.SessionError, "The portal rejected the login.");
        }

        await SaveStateAsync(await context.StorageStateAsync());
    }

    /// <summary>Playwright puts the typed text in its error messages, so those must not leave this method.</summary>
    private async Task FillCredentialsAsync(ILocator email, ILocator password, CancellationToken ct)
    {
        try
        {
            await email.FillAsync(portal.Value.Email);
            await password.FillAsync(portal.Value.Password);
        }
        catch (Exception e)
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

    private async Task<IBrowserContext> NewContextAsync(string? statePath, CancellationToken ct)
    {
        var browser = await browsers.GetAsync(ct);
        var context = await browser.NewContextAsync(new() { BaseURL = portal.Value.BaseUrl, StorageStatePath = statePath });
        context.SetDefaultTimeout(worker.Value.PageTimeoutSeconds * 1000);
        return context;
    }
}
