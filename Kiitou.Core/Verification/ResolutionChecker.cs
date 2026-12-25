using System.Diagnostics;
using Kiitou.Hosts;
using Kiitou.Network;

namespace Kiitou.Verification;

/// <summary>How a pass ended: how many lines got a result, and why the rest did not.</summary>
public sealed record ResolutionPassSummary(int Checked, int NotChecked, bool StoppedByBudget, bool Cancelled);

/// <summary>
/// Asks Windows about Kiitou's lines, within fixed bounds: one lookup per name and family however
/// many lines mention it, a few at a time, each with a time limit, and the whole pass within a
/// budget. Results are reported one by one as they arrive. Never runs on the caller's thread.
/// </summary>
public sealed class ResolutionChecker
{
    private readonly ISystemResolver _resolver;
    private readonly Func<DateTime> _utcNow;

    public ResolutionChecker(ISystemResolver resolver, Func<DateTime>? utcNow = null)
    {
        _resolver = resolver;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public int Concurrency { get; init; } = 4;
    public TimeSpan LookupTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>After this, no new lookup is started; what is left stays "not checked".</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Starts a pass in the background and returns at once. <paramref name="onResult"/> is called
    /// from background threads, once per key that got an answer or failed; a key the pass did not
    /// reach (budget or cancellation) gets no result.
    /// </summary>
    public Task<ResolutionPassSummary> RunAsync(
        IReadOnlyList<ResolutionKey> keys, Action<ResolutionResult> onResult, CancellationToken cancellationToken) =>
        Task.Run(() => RunCoreAsync([.. keys], onResult, cancellationToken), CancellationToken.None);

    private async Task<ResolutionPassSummary> RunCoreAsync(
        List<ResolutionKey> keys, Action<ResolutionResult> onResult, CancellationToken cancellationToken)
    {
        var groups = keys.GroupBy(k => (k.Hostname, k.Family)).ToList();
        var clock = Stopwatch.StartNew();
        using var gate = new SemaphoreSlim(Math.Max(1, Concurrency));
        var running = new List<Task<int>>();
        int notChecked = 0;
        bool stoppedByBudget = false;

        foreach (var group in groups)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                notChecked += group.Count();
                continue;
            }
            try
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                notChecked += group.Count();
                continue;
            }
            if (clock.Elapsed >= Budget)
            {
                gate.Release();
                stoppedByBudget = true;
                notChecked += group.Count();
                continue;
            }
            List<ResolutionKey> members = [.. group];
            running.Add(LookupAsync(group.Key.Hostname, group.Key.Family, members, onResult, gate, cancellationToken));
        }

        int[] reported = await Task.WhenAll(running).ConfigureAwait(false);
        int checkedCount = reported.Sum();
        notChecked = keys.Count - checkedCount;
        return new ResolutionPassSummary(checkedCount, notChecked, stoppedByBudget, cancellationToken.IsCancellationRequested);
    }

    /// <summary>One lookup, reported for every key that shares its name and family. Returns how many keys got a result.</summary>
    private async Task<int> LookupAsync(string hostname, IpFamily family, List<ResolutionKey> keys,
        Action<ResolutionResult> onResult, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<string>? returned = null;
            string? error = null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(LookupTimeout);
            try
            {
                Task<IReadOnlyList<string>> lookup = _resolver.ResolveAsync(hostname, family, limit.Token);
                // A resolver that ignores cancellation must not hold the pass: the limit is enforced here too.
                Task timer = Task.Delay(LookupTimeout, cancellationToken);
                Task first = await Task.WhenAny(lookup, timer).ConfigureAwait(false);
                if (first == lookup)
                {
                    returned = await lookup.ConfigureAwait(false);
                }
                else
                {
                    _ = lookup.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    if (cancellationToken.IsCancellationRequested) return 0;
                    error = $"Windows did not answer within {LookupTimeout.TotalSeconds:0.#} seconds.";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            catch (OperationCanceledException)
            {
                error = $"Windows did not answer within {LookupTimeout.TotalSeconds:0.#} seconds.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            if (cancellationToken.IsCancellationRequested) return 0;

            DateTime now = _utcNow();
            foreach (ResolutionKey key in keys)
            {
                ResolutionOutcome outcome = returned is null
                    ? ResolutionOutcome.Unavailable
                    : ResolutionRules.Classify(key.ExpectedAddress, returned);
                onResult(new ResolutionResult(key, outcome, returned ?? [], now, error));
            }
            return keys.Count;
        }
        finally
        {
            gate.Release();
        }
    }
}
