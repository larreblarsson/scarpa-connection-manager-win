using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Threading.Tasks;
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

    private async void RememberCheck_Click(object sender, RoutedEventArgs e)
    {
        if (RememberCheck.IsChecked != true)
            return;

        try
        {
            bool accepted = await ShowRememberWarningWindowAsync();
            if (!accepted)
            {
                RememberCheck.IsChecked = false;
            }
        }
        catch
        {
            RememberCheck.IsChecked = false;
        }
    }

    private Task<bool> ShowRememberWarningWindowAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool result = false;
        bool isClosing = false;

        var warnWindow = new Window
        {
            Title = "Security Warning"
        };

        var iconGlyph = new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 24,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.Orange),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var messageStack = new StackPanel { Spacing = 8 };
        messageStack.Children.Add(new TextBlock
        {
            Text = "Remember master passphrase?",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        messageStack.Children.Add(new TextBlock
        {
            Text = "Enabling this option stores an encrypted copy of your master passphrase locally (protected by your Windows account) so the vault unlocks automatically.\n\n" +
                   "Anyone with access to your unlocked Windows session or user profile could still access your saved credentials. " +
                   "Only enable this on a trusted, personal computer.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.9
        });

        var contentGrid = new Grid { ColumnSpacing = 14 };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(iconGlyph, 0);
        Grid.SetColumn(messageStack, 1);
        contentGrid.Children.Add(iconGlyph);
        contentGrid.Children.Add(messageStack);

        var acceptButton = new Button
        {
            Content = "Enable Anyway",
            MinWidth = 120
        };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentObj) && accentObj is Style accentStyle)
        {
            acceptButton.Style = accentStyle;
        }

        var cancelButton = new Button
        {
            Content = "Cancel",
            MinWidth = 100
        };

        void CloseWarning(bool accepted)
        {
            if (isClosing) return;
            isClosing = true;
            result = accepted;
            acceptButton.IsEnabled = false;
            cancelButton.IsEnabled = false;

            warnWindow.DispatcherQueue.TryEnqueue(() =>
            {
                try { warnWindow.Close(); } catch { }
            });
        }

        acceptButton.Click += (_, _) => CloseWarning(true);
        cancelButton.Click += (_, _) => CloseWarning(false);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Children = { acceptButton, cancelButton }
        };

        var rootGrid = new Grid
        {
            Padding = new Thickness(20),
            RowSpacing = 18,
            RequestedTheme = this.RequestedTheme
        };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(contentGrid, 0);
        Grid.SetRow(buttonPanel, 1);
        rootGrid.Children.Add(contentGrid);
        rootGrid.Children.Add(buttonPanel);

        warnWindow.Content = rootGrid;
        warnWindow.Closed += (_, _) => tcs.TrySetResult(result);
        warnWindow.Activate();

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(warnWindow);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

        string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets\\scarpa_icon.ico");
        if (System.IO.File.Exists(iconPath))
            appWindow.SetIcon(iconPath);

        if (appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, true);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        double scale = rootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        const double targetWidthDip = 480;
        rootGrid.Measure(new Windows.Foundation.Size(targetWidthDip, double.PositiveInfinity));

        int clientWidth = (int)Math.Ceiling(targetWidthDip * scale);
        int clientHeight = (int)Math.Ceiling((rootGrid.DesiredSize.Height + 12) * scale);
        appWindow.ResizeClient(new Windows.Graphics.SizeInt32(clientWidth, clientHeight));

        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            windowId,
            Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        int x = displayArea.WorkArea.X + (displayArea.WorkArea.Width - appWindow.Size.Width) / 2;
        int y = displayArea.WorkArea.Y + (displayArea.WorkArea.Height - appWindow.Size.Height) / 2;
        appWindow.Move(new Windows.Graphics.PointInt32(x, y));

        return tcs.Task;
    }
}