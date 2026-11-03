namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// Runs a query that may block on a drive off the UI thread, and applies its result back on it.
/// A folder on a network share that has dropped blocks every file-system call for the OS's
/// timeout (tens of seconds), so the window must never wait on one.
/// </summary>
/// <remarks>
/// <para>One query runs at a time. A request made while one is running waits for it, and of the
/// requests that waited only the latest runs: a stuck drive holds one pool thread, however often
/// the query is asked for (the name preview asks on every keystroke).</para>
/// <para>Each request names the question it asks (its key: the name looked up, the folder
/// listed). A result is dropped only when a request for a different question was made meanwhile,
/// so what is shown never answers an old question. A repeat of the same question doesn't drop it:
/// the answer in hand is applied, and the repeat runs after it, in case something changed since
/// the query started. So a poll slower than its interval (free space on a dead share) still shows
/// each answer, and a folder whose contents keep changing still gets listed.</para>
/// </remarks>
/// <param name="what">What the query does, for the log when it fails.</param>
/// <param name="onError">Where failures go; the app's log by default.</param>
public sealed class BackgroundQuery(string what, Action<string, Exception>? onError = null)
{
    private readonly Action<string, Exception> _onError = onError ?? ((message, e) => AppLog.Error(message, e));
    private readonly Lock _gate = new();
    private (object? Key, Func<Action> Run)? _next; // guarded by _gate
    private bool _running;                           // guarded by _gate

    /// <summary>Asks for <paramref name="query"/> to run, replacing any request still waiting.</summary>
    /// <param name="key">The question asked, compared with <see cref="object.Equals(object, object)"/>.</param>
    /// <param name="query">The lookup, on the thread pool. Capture its inputs before the call, on the calling thread.</param>
    /// <param name="apply">Shows the result, on the calling thread; skipped when a different question was asked meanwhile.</param>
    public void Run<T>(object? key, Func<T> query, Action<T> apply)
    {
        lock (_gate)
        {
            _next = (key, () =>
            {
                var result = query();
                return () => apply(result);
            });
            if (_running) return;
            _running = true;
        }
        _ = Drain();
    }

    /// <summary>Runs requests until none is waiting. Failures are reported; the next request still runs.</summary>
    private async Task Drain()
    {
        while (true)
        {
            object? key;
            Func<Action> run;
            lock (_gate)
            {
                if (_next is not { } next)
                {
                    _running = false;
                    return;
                }
                (key, run) = next;
                _next = null;
            }
            try
            {
                var apply = await Task.Run(run);
                bool superseded;
                lock (_gate) superseded = _next is { } waiting && !Equals(waiting.Key, key);
                if (!superseded) apply();
            }
            catch (Exception e)
            {
                _onError($"{what} failed", e);
            }
        }
    }
}
