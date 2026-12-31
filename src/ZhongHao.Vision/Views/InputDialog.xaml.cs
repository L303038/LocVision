using System.Windows;
using System.Windows.Input;

namespace ZhongHao.Vision.Views;

public partial class InputDialog : Window
{
    public string Value { get; private set; } = string.Empty;

    private readonly Func<string, string?>? _validate;

    public InputDialog(string title, string prompt, string defaultValue = "", Func<string, string?>? validate = null)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        ValueTextBox.Text = defaultValue;
        _validate = validate;
        if (_validate != null)
        {
            ValueTextBox.TextChanged += (_, _) => ValidateValue();
            ValidateValue();
        }
        ValueTextBox.Focus();
        ValueTextBox.SelectAll();
        ValueTextBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Confirm();
            if (e.Key == Key.Escape) DialogResult = false;
        };
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => Confirm();
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private bool ValidateValue()
    {
        string? error = _validate?.Invoke(ValueTextBox.Text.Trim());
        ValidationMessage.Text = error ?? "";
        // Reserve one line so the buttons stay under the pointer as typing completes.
        ValidationMessage.Visibility = error != null ? Visibility.Visible :
            _validate != null ? Visibility.Hidden : Visibility.Collapsed;
        ConfirmButton.IsEnabled = error == null;
        return ConfirmButton.IsEnabled;
    }

    private void Confirm()
    {
        if (!ValidateValue()) return;
        Value = ValueTextBox.Text.Trim();
        DialogResult = true;
    }

    public static string? Show(Window owner, string title, string prompt, string defaultValue = "")
    {
        var dialog = new InputDialog(title, prompt, defaultValue) { Owner = owner, Topmost = false };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }
}
