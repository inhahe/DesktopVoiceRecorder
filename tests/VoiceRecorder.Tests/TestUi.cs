using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace VoiceRecorder.Tests;

/// <summary>View models that await, run as the app runs them: on a UI thread with a dispatcher going.</summary>
internal static class TestUi
{
    /// <summary>Runs <paramref name="body"/> on an STA thread with a running dispatcher, as the app's UI thread is.</summary>
    public static void Run(Func<Dispatcher, Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await body(dispatcher);
                }
                catch (Exception e)
                {
                    failure = e;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true; // a body that hangs fails its test without keeping the test host alive
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "the test's UI thread didn't finish");
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>Lets the dispatcher run what was posted to it (the player's events arrive that way) until <paramref name="done"/>.</summary>
    public static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "timed out");
    }
}
