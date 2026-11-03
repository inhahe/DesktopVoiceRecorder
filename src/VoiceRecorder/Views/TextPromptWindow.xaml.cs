using System.Windows;

namespace VoiceRecorder.App.Views;

/// <summary>Asks for one line of text, checking it as it is typed.</summary>
public partial class TextPromptWindow : Window
{
    private readonly Func<string, string?> _validate;

    /// <param name="validate">Returns why the text can't be used, or null when it can.</param>
    public TextPromptWindow(string title, string message, string initial, Func<string, string?> validate)
    {
        InitializeComponent();
        _validate = validate;
        Title = title;
        Message.Text = message;
        Input.Text = initial;
        Loaded += (_, _) =>
        {
            Input.Focus();
            Input.SelectAll();
        };
    }

    public string Value => Input.Text.Trim();

    private void OnTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        var problem = _validate(Input.Text);
        Problem.Text = problem ?? "";
        Problem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        OkButton.IsEnabled = problem is null;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(Input.Text) is not null) return;
        DialogResult = true;
    }
}
