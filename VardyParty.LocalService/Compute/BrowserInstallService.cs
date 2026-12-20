using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Runs the Playwright browser install off the startup path, so the service listens and answers
/// <c>/health</c> while the ~620 MB download runs. <see cref="BrowserReadiness"/> says
/// <see cref="BrowserState.Installing"/> until it ends. A host with both builds present, or with the install
/// switched off, never leaves <see cref="BrowserState.Ready"/>.
/// </summary>
public sealed class BrowserInstallService(
    string browsersPath,
    Func<string[], int> install,
    BrowserReadiness readiness,
    ILogger<BrowserInstallService> logger) : IHostedService
{
    private Task _running = Task.CompletedTask;

    internal Task Running => _running;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!PlaywrightBrowsers.NeedsInstall(browsersPath))
        {
            readiness.Set(BrowserState.Ready);
            return Task.CompletedTask;
        }

        // Set before returning so the very first request already sees it.
        readiness.Set(BrowserState.Installing);
        logger.LogInformation("Playwright browsers are missing: installing in the background. /health reports browserReady=false and /play and /v2 answer 503 until it finishes.");

        // The installer is synchronous and cannot be cancelled; a dedicated background thread never keeps
        // the process alive, so stopping the host during the download exits cleanly.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = done.Task;
        var thread = new Thread(() =>
        {
            try
            {
                PlaywrightBrowsers.EnsureInstalled(browsersPath, install, Console.Out, Console.Error);
                var usable = !PlaywrightBrowsers.NeedsInstall(browsersPath);
                readiness.Set(usable ? BrowserState.Ready : BrowserState.Failed);
                if (usable)
                {
                    logger.LogInformation("Playwright browsers are ready.");
                }
                else
                {
                    logger.LogError("Playwright browser install ended without a usable browser; /play and /v2 will fail until one is installed.");
                }
            }
            catch (Exception ex)
            {
                readiness.Set(BrowserState.Failed);
                logger.LogError(ex, "Playwright browser install crashed.");
            }
            finally
            {
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "playwright-browser-install",
        };
        thread.Start();
        return Task.CompletedTask;
    }

    /// <summary>Returns at once: the install thread is a background thread and dies with the process.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
