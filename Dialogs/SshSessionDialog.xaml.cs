using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using scarpa_connection_manager_win.Controls;
using ScarpaConnectionManager.Models;
using ScarpaConnectionManager.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace scarpa_connection_manager_win.Dialogs;

public sealed partial class SshSessionWindow : Window
{
    private TerminalControl? _termControl;
    private IDisposable? _jumpTunnel;
    private readonly ServerConfig _initialConfig;
    private readonly string? _logPath;
    private readonly List<ServerConfig>? _allServers;
    private readonly CancellationTokenSource _connectCts = new();
    private bool _isClosed;

    public SshSessionWindow(ServerConfig cfg, string? logPath, List<ServerConfig>? allServers = null, IDisposable? jumpTunnel = null)
    {
        this.InitializeComponent();

        _initialConfig = cfg;
        _logPath = logPath;
        _allServers = allServers;
        _jumpTunnel = jumpTunnel;

        // --- CUSTOM TITLE BAR SETUP ---
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        string initialTitle = $"{_initialConfig.Name} - SSH Terminal (Connecting...)";
        AppTitleText.Text = initialTitle;
        this.Title = initialTitle; 

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

        appWindow.Resize(new Windows.Graphics.SizeInt32(1050, 750));
        string iconPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets\\scarpa_icon.ico");
        appWindow.SetIcon(iconPath);

        // Calculate exact width needed to prevent drawing over the Minimize/Maximize/Close buttons
        RightPaddingGrid.Width = appWindow.TitleBar.RightInset;

        this.Closed += SshSessionWindow_Closed;

        // Run session/tunnel preparation in background without blocking UI
        _ = InitializeSessionAsync();
    }

    private async Task InitializeSessionAsync()
    {
        ServerConfig targetConfig = _initialConfig;

        if (_jumpTunnel == null && _allServers != null)
        {
            var (routedConfig, tunnel, errorMessage) = await JumpServerService.TryPrepareConnectionAsync(
                _initialConfig,
                _allServers,
                PromptForJumpSecret,
                _connectCts.Token);

            if (_isClosed)
            {
                tunnel?.Dispose();
                return;
            }

            if (!string.IsNullOrEmpty(errorMessage))
            {
                string failedTitle = $"{_initialConfig.Name} - SSH Terminal (Tunnel Failed)";
                AppTitleText.Text = failedTitle;
                this.Title = failedTitle;

                TerminalGrid.Children.Add(new TextBlock
                {
                    Text = $"Jump tunnel failed:\n{errorMessage}",
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(16)
                });
                return;
            }

            targetConfig = routedConfig;
            _jumpTunnel = tunnel;
        }

        if (_isClosed)
            return;

        string connectedTitle = $"{_initialConfig.Name} - SSH Terminal";
        AppTitleText.Text = connectedTitle;
        this.Title = connectedTitle;

        _termControl = new TerminalControl(targetConfig, _logPath);
        TerminalGrid.Children.Add(_termControl);
    }

    private string? PromptForJumpSecret(ServerConfig hop, string promptRequest)
    {
        if (_isClosed)
            return null;

        var tcs = new TaskCompletionSource<string?>();

        this.DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosed || this.Content?.XamlRoot == null)
            {
                tcs.TrySetResult(null);
                return;
            }

            try
            {
                var passBox = new PasswordBox { PlaceholderText = "Password / Response" };
                passBox.Loaded += (_, _) => passBox.Focus(FocusState.Programmatic);

                string label = string.IsNullOrWhiteSpace(promptRequest)
                    ? $"Enter password for {hop.Username}@{hop.Host}:"
                    : $"{hop.Username}@{hop.Host} — {promptRequest.Trim()}";

                var dialog = new ContentDialog
                {
                    Title = $"Jump Host Authentication ({hop.Host})",
                    Content = new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                            passBox
                        }
                    },
                    PrimaryButtonText = "OK",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.Content.XamlRoot
                };

                var result = await dialog.ShowAsync();
                tcs.TrySetResult(result == ContentDialogResult.Primary ? passBox.Password : null);
            }
            catch
            {
                tcs.TrySetResult(null);
            }
        });

        return tcs.Task.GetAwaiter().GetResult();
    }

    private void SshSessionWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _connectCts.Cancel();
        _connectCts.Dispose();
        _termControl?.CloseSession();
        _jumpTunnel?.Dispose();
    }

    private async void EditConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        var folders = _allServers?.Select(s => s.Folder).Where(f => !string.IsNullOrEmpty(f)).Distinct().ToList() ?? new List<string>();

        var dialog = new ServerDialog(_initialConfig, folders, _initialConfig.Folder);

        if (await dialog.ShowModalAsync() && dialog.Saved)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(dialog.Config);
            var updatedCfg = System.Text.Json.JsonSerializer.Deserialize<ServerConfig>(json);

            if (updatedCfg != null)
            {
                foreach (var prop in typeof(ServerConfig).GetProperties())
                {
                    if (prop.CanWrite) prop.SetValue(_initialConfig, prop.GetValue(updatedCfg));
                }
            }

            string updatedTitle = $"{_initialConfig.Name} - SSH Terminal";
            AppTitleText.Text = updatedTitle;
            this.Title = updatedTitle;

            if (_termControl != null)
            {
                await _termControl.ApplyLiveAppearanceAsync(_initialConfig);
            }
        }
    }
}