namespace VoiceRecorder.App.Infrastructure;

/// <summary>Runs work that needs a single-threaded apartment (the Windows shell's file operations) off the UI thread.</summary>
internal static class StaThread
{
    /// <summary>Runs <paramref name="work"/> on a new STA thread of its own; the task completes with its result or exception.</summary>
    public static Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        })
        {
            Name = "shell-operation",
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
