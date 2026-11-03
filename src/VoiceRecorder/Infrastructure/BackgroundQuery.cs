namespace VoiceRecorder.App.Infrastructure;

/// <summary>
/// Runs a query that may block on a drive off the UI thread, and applies its result back on it.
/// A folder on a network share that has dropped blocks every file-system call for the OS's
/// timeout (tens of seconds), so the window must never wait on one.
/// </summary>
/// <remarks>
/// One query runs at a time. A request made while one is running waits for it, and of the
/// requests that waited only the latest runs: a stuck drive holds one pool thread, however often
/// the query is asked for (the name preview asks on every keystroke). A result is applied only if
/// no newer request was made meanwhile, so what is shown always answers the latest question.
/// </remarks>
/// <param name="what">What the query does, for the log when it fails.</param>
public sealed class BackgroundQuery(string what)
{
    private readonly Lock _gate = new();
    private Func<Action>? _next; // guarded by _gate
    private bool _running;       // guarded by _gate

    /// <summary>
    /// Asks for <paramref name="query"/> to run, replacing any request still waiting.
    /// </summary>
    /// <param name="query">The lookup, on the thread pool. Capture its inputs before the call, on the calling thread.</param>
    /// <param name="apply">Shows the result, on the calling thread; skipped when a newer request was made meanwhile.</param>
    public void Run<T>(Func<T> query, Action<T> apply)
    {
        lock (_gate)
        {
            _next = () =>
            {
                var result = query();
                return () => apply(result);
            };
            if (_running) return;
            _running = true;
        }
        _ = Drain();
    }

    /// <summary>Runs requests until none is waiting. Failures are logged; the next request still runs.</summary>
    private async Task Drain()
    {
        while (true)
        {
            Func<Action> next;
            lock (_gate)
            {
                if (_next is null)
                {
                    _running = false;
                    return;
                }
                next = _next;
                _next = null;
            }
            try
            {
                var apply = await Task.Run(next);
                bool superseded;
                lock (_gate) superseded = _next is not null;
                if (!superseded) apply();
            }
            catch (Exception e)
            {
                AppLog.Error($"{what} failed", e);
            }
        }
    }
}
