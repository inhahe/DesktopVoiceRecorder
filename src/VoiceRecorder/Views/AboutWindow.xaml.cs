using System.IO;
using System.Windows;

namespace VoiceRecorder.App.Views;

/// <summary>Version, licence, and the notices of the bundled libraries (embedded in the assembly).</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        Version.Text = $"Version {typeof(AboutWindow).Assembly.GetName().Version?.ToString(3)}";
        Notices.Text = Read("LICENSE.txt") + Environment.NewLine + Environment.NewLine + Read("THIRD-PARTY-NOTICES.txt");
    }

    private static string Read(string name)
    {
        using var stream = typeof(AboutWindow).Assembly.GetManifestResourceStream(name);
        if (stream is null) return $"({name} is missing from this build.)";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
