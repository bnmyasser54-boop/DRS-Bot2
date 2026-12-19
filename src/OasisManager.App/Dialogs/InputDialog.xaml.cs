using System.Windows;
using System.Windows.Input;

namespace OasisManager.App.Dialogs;

public partial class InputDialog : Window
{
    public string Value { get; private set; } = "";

    public InputDialog(string title, string prompt, string initialValue, string okText)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        ValueBox.Text = initialValue ?? "";
        OkButton.Content = string.IsNullOrWhiteSpace(okText) ? "OK" : okText;
        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    /// <summary>Shows the dialog and returns the trimmed value, or null when cancelled.</summary>
    public static string Show(Window owner, string title, string prompt, string initialValue, string okText)
    {
        var dialog = new InputDialog(title, prompt, initialValue, okText);
        if (owner != null && owner.IsLoaded)
            dialog.Owner = owner;
        dialog.WindowStartupLocation = owner != null && owner.IsLoaded ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    private void OnOkClick(object sender, RoutedEventArgs e) => Accept();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnValueKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Accept();
        }
    }

    private void Accept()
    {
        var text = (ValueBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            ErrorText.Text = "Please type a name first.";
            ErrorText.Visibility = Visibility.Visible;
            ValueBox.Focus();
            return;
        }
        if (text.Length > 50)
            text = text.Substring(0, 50).Trim();

        Value = text;
        DialogResult = true;
        Close();
    }
}
