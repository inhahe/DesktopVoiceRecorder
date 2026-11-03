using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VoiceRecorder.App.Controls;

/// <summary>One entry of the name list: what it shows and the name it puts in the box.</summary>
public sealed record NameChoice(string Label, string Value, bool IsFresh = false);

/// <summary>
/// The file-name field. Typing offers the remembered names that start with what was typed; the ▾
/// button lists all of them, after a fresh timestamped name. Both exist because type-ahead only
/// prefix-matches, and is no help at all once the field is already filled in.
/// </summary>
public partial class NameBox : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(NameBox),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ChoicesProperty = DependencyProperty.Register(
        nameof(Choices), typeof(IEnumerable), typeof(NameBox), new PropertyMetadata(null));

    public static readonly DependencyProperty IsReadOnlyProperty = DependencyProperty.Register(
        nameof(IsReadOnly), typeof(bool), typeof(NameBox), new PropertyMetadata(false));

    /// <summary>Set while the box is being filled from the list, so that doesn't open type-ahead.</summary>
    private bool _picking;

    public NameBox()
    {
        InitializeComponent();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>The fresh-timestamp entry and the remembered names, as <see cref="NameChoice"/>s.</summary>
    public IEnumerable? Choices
    {
        get => (IEnumerable?)GetValue(ChoicesProperty);
        set => SetValue(ChoicesProperty, value);
    }

    public bool IsReadOnly
    {
        get => (bool)GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    public new void Focus()
    {
        Box.Focus();
        Box.SelectAll();
    }

    /// <summary>The full list is about to open: a chance to bring its fresh timestamp up to date.</summary>
    public event EventHandler? DropDownOpening;

    /// <summary>
    /// A name was picked from the list. Raised even when it is the text already in the box, which
    /// the <see cref="Text"/> binding can't report: the pick still makes it the user's choice.
    /// </summary>
    public event EventHandler<string>? Picked;

    private IEnumerable<NameChoice> AllChoices => Choices?.OfType<NameChoice>() ?? [];

    private void OnDropClick(object sender, RoutedEventArgs e)
    {
        if (DropPopup.IsOpen)
        {
            DropPopup.IsOpen = false;
            return;
        }
        ShowAll();
    }

    private void ShowAll()
    {
        DropDownOpening?.Invoke(this, EventArgs.Empty);
        Show(AllChoices.ToList());
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_picking || IsReadOnly || !Box.IsKeyboardFocusWithin) return;
        var typed = Box.Text.Trim();
        var matches = typed.Length == 0
            ? []
            : AllChoices.Where(c => !c.IsFresh && c.Value.StartsWith(typed, StringComparison.OrdinalIgnoreCase)
                                    && !c.Value.Equals(typed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) DropPopup.IsOpen = false;
        else Show(matches);
    }

    private void Show(IReadOnlyList<NameChoice> items)
    {
        if (items.Count == 0) return;
        List.ItemsSource = items;
        List.SelectedIndex = -1;
        DropPopup.IsOpen = true;
        DropButton.IsChecked = true;
    }

    private void Pick(NameChoice? choice)
    {
        DropPopup.IsOpen = false;
        if (choice is null) return;
        _picking = true;
        Text = choice.Value;
        Box.CaretIndex = Box.Text.Length;
        _picking = false;
        Picked?.Invoke(this, choice.Value);
        Box.Focus();
    }

    private void OnBoxKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down when DropPopup.IsOpen:
                List.SelectedIndex = 0;
                (List.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
                e.Handled = true;
                break;
            // With Alt held, WPF reports the key as Key.System and the real one in SystemKey.
            case Key.System when e.SystemKey == Key.Down:
            case Key.F4:
                ShowAll();
                e.Handled = true;
                break;
            case Key.Escape when DropPopup.IsOpen:
                DropPopup.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Pick(List.SelectedItem as NameChoice);
                e.Handled = true;
                break;
            case Key.Escape:
                DropPopup.IsOpen = false;
                Box.Focus();
                e.Handled = true;
                break;
            case Key.Up when List.SelectedIndex <= 0:
                Box.Focus();
                e.Handled = true;
                break;
        }
    }

    private void OnListClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListBoxItem item)
            Pick(item.DataContext as NameChoice);
    }

    private void OnBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is DependencyObject d && (IsInPopup(d) || ReferenceEquals(d, DropButton))) return;
        DropPopup.IsOpen = false;
    }

    private bool IsInPopup(DependencyObject d)
    {
        for (var p = d; p is not null; p = System.Windows.Media.VisualTreeHelper.GetParent(p) ?? LogicalTreeHelper.GetParent(p))
            if (ReferenceEquals(p, List)) return true;
        return false;
    }

    private void OnPopupClosed(object? sender, EventArgs e) => DropButton.IsChecked = false;
}
