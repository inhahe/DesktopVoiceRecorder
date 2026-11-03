using Microsoft.Win32;

namespace VoiceRecorder.Capture;

/// <summary>Which of Windows' microphone privacy switches, if any, keeps this app from recording.</summary>
public enum MicrophoneAccess
{
    Allowed,

    /// <summary>"Microphone access" is off for the whole device.</summary>
    OffForDevice,

    /// <summary>"Let apps access your microphone" is off.</summary>
    OffForApps,

    /// <summary>"Let desktop apps access your microphone" is off.</summary>
    OffForDesktopApps,
}

/// <summary>
/// Reads Windows' microphone privacy settings, so the app can say which switch to turn on before
/// a recording fails rather than after. The capture stream's E_ACCESSDENIED is still the final word
/// (<see cref="MicrophoneAccessDeniedException"/>); this only gets there first.
/// </summary>
public static class MicrophonePrivacy
{
    private const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>The settings page holding all three switches.</summary>
    public const string SettingsUri = "ms-settings:privacy-microphone";

    public static MicrophoneAccess Check()
    {
        if (Denied(Registry.LocalMachine, ConsentStore)) return MicrophoneAccess.OffForDevice;
        if (Denied(Registry.CurrentUser, ConsentStore)) return MicrophoneAccess.OffForApps;
        if (Denied(Registry.CurrentUser, ConsentStore + @"\NonPackaged")) return MicrophoneAccess.OffForDesktopApps;
        return MicrophoneAccess.Allowed;
    }

    /// <summary>What to turn on, in the words of the Settings page.</summary>
    public static string Explain(MicrophoneAccess access) => access switch
    {
        MicrophoneAccess.OffForDevice => "Microphone access is turned off for this device. Turn on “Microphone access” in Settings › Privacy & security › Microphone.",
        MicrophoneAccess.OffForApps => "Apps aren't allowed to use the microphone. Turn on “Let apps access your microphone” in Settings › Privacy & security › Microphone.",
        MicrophoneAccess.OffForDesktopApps => "Desktop apps aren't allowed to use the microphone. Turn on “Let desktop apps access your microphone” in Settings › Privacy & security › Microphone.",
        _ => "",
    };

    private static bool Denied(RegistryKey root, string path)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return string.Equals(key?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
