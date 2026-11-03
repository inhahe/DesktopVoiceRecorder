using System.Windows;

namespace VoiceRecorder.App.Views;

/// <summary>The first-run question: where do recordings go?</summary>
public partial class FirstRunWindow : Window
{
    public enum Answer
    {
        None,
        Default,
        Choose,
    }

    public FirstRunWindow(string defaultFolder)
    {
        InitializeComponent();
        DefaultFolder.Text = defaultFolder;
    }

    public Answer Choice { get; private set; }

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        Choice = Answer.Choose;
        Close();
    }

    private void OnDefault(object sender, RoutedEventArgs e)
    {
        Choice = Answer.Default;
        Close();
    }
}
