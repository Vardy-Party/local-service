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
    /// <see cref="PhonePathBudget"/> waits (570s for eight chips). Below <see cref="PhonePathBudget.HostHttpTimeout"/>, so the
    /// relay still reads the answer.
    /// </summary>
    public TimeSpan RelayedLimit { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>A caller that asked for progress gets a line after this long without one.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a cancelled resolve gets to close its browser before the answer goes out without it. It keeps the
    /// one-resolve gate until it really ends.
    /// </summary>
    public TimeSpan UnwindGrace { get; init; } = TimeSpan.FromSeconds(5);

    public SemaphoreSlim Gate { get; init; } = V2ChromeWaitGate.OneResolve;
}

/// <summary>The wire shapes and the wait used by the time limit.</summary>
internal static class V2RequestLimit
{
    /// <summary>Sent as <c>1</c> by a caller that wants <c>progress</c> lines. Without it the stream carries none.</summary>
    public const string ProgressHeader = "X-Vardy-V2-Progress";

    public const string Reason = "time-limit";

    public const int StatusCode = StatusCodes.Status504GatewayTimeout;

    public const string QueuedError = "v2 time limit reached while waiting for another request to finish";

    public const string ResolvingError = "v2 time limit reached before the page was finished";

    public static bool WantsProgress(HttpRequest request) =>
        request.Headers[ProgressHeader].ToString().Trim() == "1";

    /// <summary>
    /// Waits for <paramref name="work"/>, calling <paramref name="progress"/> for every <paramref name="interval"/> it takes.
    /// When <paramref name="token"/> trips, the work gets <paramref name="unwindGrace"/> to end; work that ignores it is handed
    /// to <paramref name="abandon"/> and the wait throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<T> AwaitAsync<T>(
        Task<T> work,
        TimeSpan? interval,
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
            var delay = Task.Delay(interval ?? Timeout.InfiniteTimeSpan, tick.Token);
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
