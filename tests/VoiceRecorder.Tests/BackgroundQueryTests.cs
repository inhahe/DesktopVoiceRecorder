using System.Collections.Concurrent;
using VoiceRecorder.App.Infrastructure;

namespace VoiceRecorder.Tests;

/// <summary><see cref="BackgroundQuery"/>: one query at a time, the latest question answered.</summary>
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

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    /// <summary>
    /// While a query is stuck (a dropped share), requests don't pile up on the thread pool: only
    /// the latest of those made meanwhile runs after it, and as it asks a different question (a new
    /// name typed), the stuck one's answer is dropped.
    /// </summary>
    [Fact]
    public void A_stuck_query_holds_one_thread_and_only_the_latest_question_is_answered()
    {
        var query = new BackgroundQuery("test");
        using var gate = new ManualResetEventSlim();
        var ran = new ConcurrentQueue<int>();
        var applied = new ConcurrentQueue<int>();
        var running = 0;
        var mostAtOnce = 0;
        void Ask(int n) => query.Run(n, () =>
        {
            InterlockedMax(ref mostAtOnce, Interlocked.Increment(ref running));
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
        Assert.Equal([4], applied); // 1 answered an old question
        Assert.Equal(1, mostAtOnce);
    }

    /// <summary>
    /// A poll slower than its interval (free space on a dead share) still shows each answer: asking
    /// the same question again doesn't drop the one in hand, it runs once more after it.
    /// </summary>
    [Fact]
    public void Asking_the_same_question_again_keeps_the_answer_in_hand()
    {
        var query = new BackgroundQuery("test");
        using var gate = new ManualResetEventSlim();
        var calls = 0;
        var applied = new ConcurrentQueue<int>();
        void Poll() => query.Run("D:/share", () =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) gate.Wait(TimeSpan.FromSeconds(10));
            return call;
        }, applied.Enqueue);

        Poll();
        WaitUntil(() => Volatile.Read(ref calls) == 1);
        Poll();
        Poll();
        gate.Set();
        WaitUntil(() => applied.Count == 2);
        Thread.Sleep(50);
        Assert.Equal([1, 2], applied); // the stuck answer, then one more for the polls made meanwhile
    }

    /// <summary>A sink that throws (the log can't be written) doesn't leave the queries stuck.</summary>
    [Fact]
    public void A_throwing_error_sink_doesnt_stop_the_queries()
    {
        var query = new BackgroundQuery("test", (_, _) => throw new IOException("the log is locked"));
        var applied = new ConcurrentQueue<int>();
        var failed = 0;
        query.Run<int>(1, () =>
        {
            Interlocked.Increment(ref failed);
            throw new IOException("the share is gone");
        }, applied.Enqueue);
        WaitUntil(() => Volatile.Read(ref failed) == 1);
        Thread.Sleep(50);
        query.Run(2, () => 7, applied.Enqueue);
        WaitUntil(() => !applied.IsEmpty);
        Assert.Equal([7], applied);
    }

    /// <summary>A failure showing the result is the caller's own, not reported as the query's.</summary>
    [Fact]
    public void A_failure_applying_the_result_is_told_apart_from_the_querys()
    {
        var errors = new ConcurrentQueue<string>();
        var query = new BackgroundQuery("Listing", (message, e) => errors.Enqueue(message));
        query.Run<int>(1, () => 1, _ => throw new InvalidOperationException("a bug in the view"));
        WaitUntil(() => !errors.IsEmpty);
        Assert.Equal(["Listing: showing the result failed"], errors);
    }

    [Fact]
    public void A_failing_query_is_reported_and_the_next_one_still_runs()
    {
        var errors = new ConcurrentQueue<string>();
        var query = new BackgroundQuery("Reading the share", (message, e) => errors.Enqueue($"{message}: {e.Message}"));
        var applied = new ConcurrentQueue<int>();
        query.Run<int>(1, () => throw new IOException("the share is gone"), applied.Enqueue);
        WaitUntil(() => !errors.IsEmpty);
        query.Run(2, () => 7, applied.Enqueue);
        WaitUntil(() => !applied.IsEmpty);
        Assert.Equal(["Reading the share failed: the share is gone"], errors);
        Assert.Equal([7], applied);
    }
}
