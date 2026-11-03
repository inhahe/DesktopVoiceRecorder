using System.Runtime.CompilerServices;

namespace VoiceRecorder.Tests;

internal static class TestSetup
{
    /// <summary>What the code under test logs goes to a scratch folder, not the user's own log.</summary>
    [ModuleInitializer]
    internal static void Init() => AppLog.Directory = Path.Combine(Path.GetTempPath(), "VoiceRecorder.Tests");
}
