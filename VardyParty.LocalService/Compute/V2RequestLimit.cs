namespace VardyParty.LocalService.Compute;

/// <summary>
/// The overall time limit of a <c>POST /v2</c> request and the progress lines a caller can ask for
/// (local-service #99, docs/V2_PROTOCOL.md "Time limit and progress").
/// </summary>
internal sealed record V2RequestSettings
{
    /// <summary>
    /// A request from a Client on the LAN, queueing included. The Client gives up on <c>/v2</c> after 330s, so this leaves
    /// 30s for the request to arrive and the answer to get back: it reads the reason instead of only timing out.
    /// </summary>
    public TimeSpan DirectLimit { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>
    /// A request relayed for a paired phone, whose page loads over the phone's network with the longer
    /// <see cref="PhonePathBudget"/> waits (570s for eight chips), and below <see cref="PhonePathBudget.HostHttpTimeout"/>.
    /// </summary>
    public TimeSpan RelayedLimit { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>
    /// A resolve cut at the limit is reported to scrape health as a failure only if it had at least this long, about one
    /// pass of the default chip, playlist and segment waits.
    /// </summary>
    public TimeSpan MinimumTryToReport { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A caller that asked for progress gets a line after this long without one.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a cancelled resolve gets to close its browser before the answer goes out without it. It keeps the
    /// one-resolve gate until it really ends.
    /// </summary>
    public TimeSpan UnwindGrace { get; init; } = TimeSpan.FromSeconds(5);

    public SemaphoreSlim Gate { get; init; } = V2ChromeWaitGate.OneResolve;
}

/// <summary>Where a <c>/v2</c> request is when its limit runs out.</summary>
internal enum V2Phase
{
    CheckingVpn,
    Queued,
    Resolving,
}

/// <summary>The wire shapes and the waits used by the time limit.</summary>
internal static class V2RequestLimit
{
    /// <summary>Sent as <c>1</c> by a caller that wants <c>progress</c> lines. Without it the stream carries none.</summary>
    public const string ProgressHeader = "X-Vardy-V2-Progress";

    public const string Reason = "time-limit";

    public const int StatusCode = StatusCodes.Status504GatewayTimeout;

    public const string QueuedError = "v2 time limit reached while waiting for another request to finish";

    public const string ResolvingError = "v2 time limit reached before the page was finished";

    public const string CheckingVpnError = "v2 time limit reached while checking the VPN exit";

    public static string ErrorFor(V2Phase phase) => phase switch
    {
        V2Phase.CheckingVpn => CheckingVpnError,
        V2Phase.Queued => QueuedError,
        _ => ResolvingError,
    };

    /// <summary>How long until the next progress line is due, counted from the last line written; null when none were asked for.</summary>
    public static TimeSpan? UntilNextLine(TimeSpan? interval, TimeSpan sinceLastLine) =>
        interval is not { } every ? null
        : sinceLastLine >= every ? TimeSpan.Zero
        : every - sinceLastLine;

    /// <summary>
    /// True for the line after which the caller has its whole answer: <c>done</c>, <c>error</c>, and for a list-only request
    /// the <c>chips</c> list, which no <c>done</c> follows (local-service #101).
    /// </summary>
    public static bool IsLastLine(string? type, bool listOnly) =>
        type is "done" or "error" || (listOnly && type == "chips");

    /// <summary>
    /// Whether a failure is only the cleanup's, to be logged and left out of the answer: the last line has been written, so
    /// neither the limit, a caller that left, nor the plugin itself can change it. A cancellation from a service stop still wins,
    /// so the Client sees the stop as a failure.
    /// </summary>
    public static bool IsCleanupOnly(Exception failure, bool lastLineWritten, bool serviceStopping) =>
        lastLineWritten && !(serviceStopping && failure is OperationCanceledException);

    /// <summary>
    /// Whether a resolve cut at <paramref name="limit"/> had <paramref name="minimum"/> to work in. Counted up to the limit, not
    /// to when the failure is handled, which can be an unwind later.
    /// </summary>
    public static bool TriedLongEnough(TimeSpan limit, TimeSpan resolvingFrom, TimeSpan minimum) =>
        limit - resolvingFrom >= minimum;

    public static bool WantsProgress(HttpRequest request) =>
        request.Headers[ProgressHeader].ToString().Trim() == "1";

    /// <summary>
    /// Waits for <paramref name="work"/> until <paramref name="token"/> trips and then for <paramref name="grace"/> more.
    /// False means it is still running. Its failure is left for the caller to observe.
    /// </summary>
    public static async Task<bool> EndsWithinAsync(Task work, TimeSpan grace, CancellationToken token)
    {
        if (!work.IsCompleted)
        {
            await Task.WhenAny(work, Task.Delay(Timeout.InfiniteTimeSpan, token)).ConfigureAwait(false);
            if (!work.IsCompleted)
            {
                await Task.WhenAny(work, Task.Delay(grace, CancellationToken.None)).ConfigureAwait(false);
            }
        }

        return work.IsCompleted;
    }

    /// <summary>
    /// Waits for <paramref name="work"/>, calling <paramref name="progress"/> each time <paramref name="untilProgress"/> runs out.
    /// When <paramref name="token"/> trips, the work gets <paramref name="unwindGrace"/> to end; work that ignores it is handed
    /// to <paramref name="abandon"/> and the wait throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<T> AwaitAsync<T>(
        Task<T> work,
        Func<TimeSpan?> untilProgress,
        Func<Task> progress,
        TimeSpan unwindGrace,
        Action<Task> abandon,
        CancellationToken token)
    {
        while (!work.IsCompleted)
        {
            if (token.IsCancellationRequested)
            {
                await Task.WhenAny(work, Task.Delay(unwindGrace, CancellationToken.None)).ConfigureAwait(false);
                if (!work.IsCompleted)
                {
                    abandon(work);
                    throw new OperationCanceledException(token);
                }

                break;
            }

            using var tick = CancellationTokenSource.CreateLinkedTokenSource(token);
            var delay = Task.Delay(untilProgress() ?? Timeout.InfiniteTimeSpan, tick.Token);
            var first = await Task.WhenAny(work, delay).ConfigureAwait(false);
            await tick.CancelAsync().ConfigureAwait(false);
            if (first == delay && !work.IsCompleted && !token.IsCancellationRequested)
            {
                await progress().ConfigureAwait(false);
            }
        }

        return await work.ConfigureAwait(false);
    }
}
