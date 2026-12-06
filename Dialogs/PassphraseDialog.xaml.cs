using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace scarpa_connection_manager_win.Dialogs;

public sealed partial class PassphraseDialog : ContentDialog
{
    private readonly bool _requireConfirm;

    public string Passphrase => PassBox.Password;
    public bool RememberMe => RememberCheck.IsChecked == true;
    public bool IsSuccess { get; private set; } = false;

    public PassphraseDialog(
        string title,
        string message,
        bool requireConfirm = false,
        bool showRemember = false,
        bool rememberChecked = false,
        string defaultPassword = "")
    {
        this.InitializeComponent();

        _requireConfirm = requireConfirm;

        if (!string.IsNullOrWhiteSpace(title))
            this.Title = title;

        MessageText.Text = message ?? string.Empty;
        PassBox.Password = defaultPassword ?? string.Empty;

        if (_requireConfirm)
        {
            ConfirmPassBox.Visibility = Visibility.Visible;
            ConfirmPassBox.Password = defaultPassword ?? string.Empty;
        }

        if (showRemember)
        {
            RememberCheck.Visibility = Visibility.Visible;
            RememberCheck.IsChecked = rememberChecked;
        }

        this.Opened += (_, _) =>
        {
            PassBox.Focus(FocusState.Programmatic);
        };
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(PassBox.Password))
        {
            ShowValidationError("Passphrase cannot be empty.");
            args.Cancel = true;
            PassBox.Focus(FocusState.Programmatic);
            return;
        }

        if (_requireConfirm && PassBox.Password != ConfirmPassBox.Password)
        {
            ShowValidationError("Passphrases do not match.");
            args.Cancel = true;
            ConfirmPassBox.Focus(FocusState.Programmatic);
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        IsSuccess = true;
    }

    private void PassBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ErrorText.Visibility == Visibility.Visible)
        {
            ErrorText.Visibility = Visibility.Collapsed;
        }
    }

    private void PassBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && _requireConfirm && sender == PassBox)
        {
            e.Handled = true;
            ConfirmPassBox.Focus(FocusState.Programmatic);
        }
    }

    private void ShowValidationError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}