using System.Collections.Concurrent;
using VoiceRecorder.App.Infrastructure;

namespace VoiceRecorder.Tests;

/// <summary><see cref="BackgroundQuery"/>: one query at a time, the latest one answered.</summary>
public class BackgroundQueryTests
{
    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition never held.");
            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// While a query is stuck (a dropped share), requests don't pile up on the thread pool: only
    /// the latest of those made meanwhile runs after it, and only its result is applied.
    /// </summary>
    [Fact]
    public void A_stuck_query_holds_one_thread_and_only_the_latest_request_runs_after_it()
    {
        var query = new BackgroundQuery("test");
        using var gate = new ManualResetEventSlim();
        var ran = new ConcurrentQueue<int>();
        var applied = new ConcurrentQueue<int>();
        var running = 0;
        var mostAtOnce = 0;
        void Ask(int n) => query.Run(() =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref mostAtOnce, now);
            ran.Enqueue(n);
            if (n == 1) gate.Wait(TimeSpan.FromSeconds(10));
            Interlocked.Decrement(ref running);
            return n;
        }, applied.Enqueue);

        Ask(1);
        WaitUntil(() => ran.Count == 1);
        Ask(2);
        Ask(3);
        Ask(4);
        Thread.Sleep(50);
        Assert.Single(ran); // the others wait for the stuck one rather than taking threads of their own
        gate.Set();
        WaitUntil(() => !applied.IsEmpty);
        Thread.Sleep(50);
        Assert.Equal([1, 4], ran);
        Assert.Equal([4], applied); // 1 was overtaken by a newer request before it finished
        Assert.Equal(1, mostAtOnce);
    }

    [Fact]
    public void A_failing_query_is_logged_and_the_next_one_still_runs()
    {
        var query = new BackgroundQuery("Testing a failing query");
        var applied = new ConcurrentQueue<int>();
        var marker = Guid.NewGuid().ToString("N");
        query.Run<int>(() => throw new IOException($"the share is gone {marker}"), applied.Enqueue);
        WaitUntil(() => File.Exists(AppLog.FilePath) && File.ReadAllText(AppLog.FilePath).Contains(marker));
        query.Run(() => 7, applied.Enqueue);
        WaitUntil(() => !applied.IsEmpty);
        Assert.Equal([7], applied);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }
}
