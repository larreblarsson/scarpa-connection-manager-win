using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ScarpaConnectionManager.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace scarpa_connection_manager_win.Dialogs;

public sealed partial class AndroidMirrorWindow : Window
{
    private readonly ObservableCollection<AndroidDevice> _devices = new();
    private Dictionary<string, AndroidDevice> _savedSettings = new();
    private readonly string _settingsFile;

    // Background watcher to detect USB unplug/plug automatically
    private DispatcherTimer? _adbWatcherTimer;
    private string _lastAdbOutput = string.Empty;
    private readonly Dictionary<string, DateTime> _lastReconnectAttempts = new();
    private bool _isRefreshing;
    private bool _isClosed;
    private bool _isDialogOpen;

    public AndroidMirrorWindow()
    {
        this.InitializeComponent();
        DeviceListView.ItemsSource = _devices;

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _settingsFile = Path.Combine(appData, "ScarpaConnectionManager", "android_devices.json");

        LoadSettings();

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new Windows.Graphics.SizeInt32(800, 750));
        appWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets\\scarpa_icon.ico"));

        this.SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        this.Closed += (s, e) =>
        {
            _isClosed = true;
            _adbWatcherTimer?.Stop();
            _adbWatcherTimer = null;
        };

        if (this.Content is FrameworkElement rootElement)
        {
            rootElement.Loaded += async (s, e) =>
            {
                await RefreshDevicesAsync(true);
                if (_isClosed) return;

                // Start silently checking for USB/Wi-Fi changes every 2 seconds
                _adbWatcherTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(2)
                };
                _adbWatcherTimer.Tick += async (ts, te) => await RefreshDevicesAsync(false);
                _adbWatcherTimer.Start();
            };
        }
    }

    // Safely resolves the absolute path to bundled tools to prevent PATH hijacking
    private string GetSecureToolPath(string toolName)
    {
        string bundledPath = Path.Combine(AppContext.BaseDirectory, "Tools", "scrcpy", $"{toolName}.exe");
        return File.Exists(bundledPath) ? bundledPath : toolName;
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsFile))
            {
                string json = File.ReadAllText(_settingsFile);
                _savedSettings = JsonSerializer.Deserialize<Dictionary<string, AndroidDevice>>(json) ?? new();
            }
        }
        catch
        {
            _savedSettings = new();
        }
    }

    private void SaveSettings()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(_savedSettings, new JsonSerializerOptions { WriteIndented = true });
            string tempFile = _settingsFile + ".tmp";
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, _settingsFile, overwrite: true);
        }
        catch { }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDevicesAsync(true);
    }

    private async Task RefreshDevicesAsync(bool forceRefresh = false)
    {
        if (_isClosed) return;

        // Prevent overlapping background ticks while an adb command is still running
        if (_isRefreshing)
        {
            if (!forceRefresh) return;
            while (_isRefreshing && !_isClosed)
            {
                await Task.Delay(100);
            }
            if (_isClosed) return;
        }

        _isRefreshing = true;

        if (forceRefresh)
        {
            RefreshButton.IsEnabled = false;
            LoadingRing.IsActive = true;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = GetSecureToolPath("adb"),
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("devices");

            using var process = Process.Start(psi);
            if (process != null)
            {
                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (_isClosed) return;

                // --- AUTO-RECOVERY FOR DROPPED WI-FI CONNECTIONS ---
                bool attemptedRecovery = false;
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);

                    // If a Wi-Fi device dropped offline (usually from unplugging the USB)
                    if (parts.Length >= 2 && parts[0].Contains(':') && parts[1] == "offline")
                    {
                        string ip = parts[0].Split(':')[0];

                        // Try to wake it up, but only once every 10 seconds to avoid background lag
                        if (!_lastReconnectAttempts.TryGetValue(ip, out DateTime lastAttempt) ||
                            (DateTime.Now - lastAttempt).TotalSeconds > 10)
                        {
                            _lastReconnectAttempts[ip] = DateTime.Now;

                            var psiConnect = new ProcessStartInfo
                            {
                                FileName = GetSecureToolPath("adb"),
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            psiConnect.ArgumentList.Add("connect");
                            psiConnect.ArgumentList.Add($"{ip}:5555");

                            using (var pConnect = Process.Start(psiConnect))
                            {
                                if (pConnect != null)
                                    await pConnect.WaitForExitAsync();
                            }
                            attemptedRecovery = true;
                        }
                    }
                }

                if (_isClosed) return;

                // If we attempted to wake a device, grab the fresh ADB list immediately
                if (attemptedRecovery)
                {
                    using var processFresh = Process.Start(psi);
                    if (processFresh != null)
                    {
                        output = await processFresh.StandardOutput.ReadToEndAsync();
                        await processFresh.WaitForExitAsync();
                    }
                }

                if (_isClosed) return;

                if (forceRefresh || output != _lastAdbOutput)
                {
                    _lastAdbOutput = output;
                    _devices.Clear();
                    ParseAdbOutput(output);
                }
            }
        }
        catch (Exception ex)
        {
            if (forceRefresh && !_isClosed)
                await ShowErrorDialog("ADB Error", $"Ensure 'adb' is installed and added to your system PATH.\n\nDetails: {ex.Message}");
        }
        finally
        {
            _isRefreshing = false;
            if (forceRefresh && !_isClosed)
            {
                LoadingRing.IsActive = false;
                RefreshButton.IsEnabled = true;
            }
        }
    }

    private async Task<string> GetDeviceIpAddressAsync(string deviceId)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = GetSecureToolPath("adb"),
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(deviceId);
            psi.ArgumentList.Add("shell");
            psi.ArgumentList.Add("ip");
            psi.ArgumentList.Add("route");

            using var process = Process.Start(psi);
            if (process != null)
            {
                string output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                string[] parts = output.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i] == "src" && i + 1 < parts.Length)
                    {
                        string ip = parts[i + 1];
                        if (ip.Split('.').Length == 4) return ip;
                    }
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private void ParseAdbOutput(string output)
    {
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var parsedDevices = new List<(string Id, string State, bool IsTcpIp)>();

        // Pass 1: Gather all active ADB devices
        for (int i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                parsedDevices.Add((parts[0], parts[1], parts[0].Contains(':')));
            }
        }

        // Pass 2: Build the UI list smartly
        foreach (var pd in parsedDevices)
        {
            // If this is a Wi-Fi connection, see if the USB cable for it is also plugged in
            if (pd.IsTcpIp)
            {
                string ipOnly = pd.Id.Split(':')[0];
                var parentDevice = _savedSettings.Values.FirstOrDefault(d => d.WifiIpAddress == ipOnly);

                if (parentDevice != null)
                {
                    // If the USB version is also currently connected, skip adding a duplicate row
                    if (parsedDevices.Any(x => x.Id == parentDevice.Id && !x.IsTcpIp))
                    {
                        continue;
                    }
                }
            }

            AndroidDevice device = _savedSettings.TryGetValue(pd.Id, out var saved)
                ? saved
                : new AndroidDevice { Id = pd.Id };

            // If it's a Wi-Fi connection but we know its IP from a USB setup, inherit its name/settings
            if (pd.IsTcpIp && !_savedSettings.ContainsKey(pd.Id))
            {
                string ipOnly = pd.Id.Split(':')[0];
                var parentDevice = _savedSettings.Values.FirstOrDefault(d => d.WifiIpAddress == ipOnly);
                if (parentDevice != null)
                {
                    device.CustomName = parentDevice.CustomName;
                    device.VideoBitrate = parentDevice.VideoBitrate;
                    device.MaxResolution = parentDevice.MaxResolution;
                    device.TurnScreenOff = parentDevice.TurnScreenOff;
                    device.EnableAudio = parentDevice.EnableAudio;
                    device.WifiIpAddress = ipOnly;
                }
            }

            device.State = pd.State;
            device.ConnectionType = pd.IsTcpIp ? "Wi-Fi" : "USB";

            // If this is the USB device, check if its Wi-Fi counterpart is ALSO active right now
            if (!pd.IsTcpIp && !string.IsNullOrWhiteSpace(device.WifiIpAddress))
            {
                if (parsedDevices.Any(x => x.IsTcpIp && x.Id.StartsWith(device.WifiIpAddress + ":")))
                {
                    device.ConnectionType = "USB & Wi-Fi";
                }
            }

            _devices.Add(device);
        }
    }

    private async void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen) return;
        if (sender is not Button btn || btn.Tag is not string deviceId) return;

        var device = _devices.FirstOrDefault(d => d.Id == deviceId);
        if (device == null || this.Content?.XamlRoot == null) return;

        if (string.IsNullOrWhiteSpace(device.WifiIpAddress) && device.IsOnline)
        {
            string detectedIp = await GetDeviceIpAddressAsync(device.Id);
            if (!string.IsNullOrWhiteSpace(detectedIp))
            {
                device.WifiIpAddress = detectedIp;
            }
        }

        if (_isClosed || this.Content?.XamlRoot == null) return;

        var nameBox = new TextBox { Text = device.CustomName ?? "", Header = "Device Name", Margin = new Thickness(0, 0, 0, 15) };
        var bitrateBox = new ComboBox { Header = "Video Bitrate", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 15) };
        bitrateBox.ItemsSource = new[] { "Default", "2 Mbps", "4 Mbps", "8 Mbps", "16 Mbps", "32 Mbps" };
        bitrateBox.SelectedItem = string.IsNullOrEmpty(device.VideoBitrate) ? "Default" : device.VideoBitrate;

        var resBox = new ComboBox { Header = "Max Resolution", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 15) };
        resBox.ItemsSource = new[] { "Default", "720", "1080", "1440" };
        resBox.SelectedItem = string.IsNullOrEmpty(device.MaxResolution) ? "Default" : device.MaxResolution;

        var screenOffCheck = new CheckBox { Content = "Turn device screen off while mirroring", IsChecked = device.TurnScreenOff, Margin = new Thickness(0, 0, 0, 5) };
        var audioCheck = new CheckBox { Content = "Enable Audio Relay", IsChecked = device.EnableAudio, Margin = new Thickness(0, 0, 0, 15) };
        var wirelessBtn = new Button { Content = "Setup Wireless Connection", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 10) };

        if (!string.IsNullOrEmpty(device.ConnectionType) && device.ConnectionType.Contains("Wi-Fi"))
        {
            wirelessBtn.Visibility = Visibility.Collapsed;
        }

        var forgetBtn = new Button { Content = "Forget Device", HorizontalAlignment = HorizontalAlignment.Stretch };

        var contentPanel = new StackPanel { Width = 350 };
        contentPanel.Children.Add(nameBox);
        contentPanel.Children.Add(bitrateBox);
        contentPanel.Children.Add(resBox);
        contentPanel.Children.Add(screenOffCheck);
        contentPanel.Children.Add(audioCheck);
        contentPanel.Children.Add(wirelessBtn);
        contentPanel.Children.Add(forgetBtn);

        var dialog = new ContentDialog
        {
            Title = "Device Settings",
            Content = contentPanel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.Content.XamlRoot
        };

        wirelessBtn.Click += async (s, ev) =>
        {
            string ip = device.WifiIpAddress?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(ip))
            {
                wirelessBtn.Content = "Could not auto-detect IP. Connect USB first.";
                await Task.Delay(2000);
                if (!_isClosed) wirelessBtn.Content = "Setup Wireless Connection";
                return;
            }

            wirelessBtn.IsEnabled = false;
            wirelessBtn.Content = "Configuring Port 5555...";

            try
            {
                var psiTcp = new ProcessStartInfo
                {
                    FileName = GetSecureToolPath("adb"),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psiTcp.ArgumentList.Add("-s");
                psiTcp.ArgumentList.Add(device.Id);
                psiTcp.ArgumentList.Add("tcpip");
                psiTcp.ArgumentList.Add("5555");

                using (var p1 = Process.Start(psiTcp))
                {
                    if (p1 != null)
                        await p1.WaitForExitAsync();
                }

                wirelessBtn.Content = "Connecting over Wi-Fi...";
                await Task.Delay(1500);

                var psiConnect = new ProcessStartInfo
                {
                    FileName = GetSecureToolPath("adb"),
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psiConnect.ArgumentList.Add("connect");
                psiConnect.ArgumentList.Add($"{ip}:5555");

                using var p2 = Process.Start(psiConnect);
                string outText = string.Empty;
                if (p2 != null)
                {
                    outText = await p2.StandardOutput.ReadToEndAsync();
                    await p2.WaitForExitAsync();
                }

                if (outText.Contains("connected to") || outText.Contains("already connected"))
                {
                    wirelessBtn.Content = "Success! You can unplug the USB.";
                    device.WifiIpAddress = ip;

                    _savedSettings[device.Id] = device;
                    SaveSettings();
                    _ = RefreshDevicesAsync(true);
                }
                else
                {
                    wirelessBtn.Content = "Failed. Is the device on the same Wi-Fi?";
                }
            }
            catch
            {
                wirelessBtn.Content = "ADB Error! Check PATH.";
            }

            await Task.Delay(3500);
            if (!_isClosed)
            {
                wirelessBtn.Content = "Setup Wireless Connection";
                wirelessBtn.IsEnabled = true;
            }
        };

        forgetBtn.Click += async (s, ev) =>
        {
            string ipToDisconnect = string.Empty;
            string ipOnly = string.Empty;

            if (device.Id.Contains(':'))
            {
                ipToDisconnect = device.Id;
                ipOnly = device.Id.Split(':')[0];
            }
            else if (!string.IsNullOrWhiteSpace(device.WifiIpAddress))
            {
                ipOnly = device.WifiIpAddress;
                ipToDisconnect = _devices.FirstOrDefault(d => d.Id.StartsWith(ipOnly + ":"))?.Id ?? $"{ipOnly}:5555";
            }

            var keysToRemove = _savedSettings.Where(kvp =>
                kvp.Key == device.Id ||
                kvp.Key == ipToDisconnect ||
                (!string.IsNullOrEmpty(ipOnly) && kvp.Value.WifiIpAddress == ipOnly)
            ).Select(kvp => kvp.Key).ToList();

            foreach (var key in keysToRemove)
            {
                _savedSettings.Remove(key);
            }

            device.CustomName = string.Empty;
            device.WifiIpAddress = string.Empty;
            SaveSettings();

            if (!string.IsNullOrEmpty(ipToDisconnect))
            {
                try
                {
                    var psiUsb = new ProcessStartInfo
                    {
                        FileName = GetSecureToolPath("adb"),
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psiUsb.ArgumentList.Add("-s");
                    psiUsb.ArgumentList.Add(device.Id);
                    psiUsb.ArgumentList.Add("usb");

                    using (var pUsb = Process.Start(psiUsb))
                    {
                        if (pUsb != null)
                            await pUsb.WaitForExitAsync();
                    }

                    var psiDisconnect = new ProcessStartInfo
                    {
                        FileName = GetSecureToolPath("adb"),
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psiDisconnect.ArgumentList.Add("disconnect");
                    psiDisconnect.ArgumentList.Add(ipToDisconnect);

                    using (var pDisc = Process.Start(psiDisconnect))
                    {
                        if (pDisc != null)
                            await pDisc.WaitForExitAsync();
                    }
                }
                catch { }
            }

            dialog.Hide();
            _ = RefreshDevicesAsync(true);
        };

        _isDialogOpen = true;
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (result == ContentDialogResult.Primary)
        {
            device.CustomName = nameBox.Text.Trim();
            device.VideoBitrate = bitrateBox.SelectedItem?.ToString() ?? "Default";
            device.MaxResolution = resBox.SelectedItem?.ToString() ?? "Default";
            device.TurnScreenOff = screenOffCheck.IsChecked == true;
            device.EnableAudio = audioCheck.IsChecked == true;

            _savedSettings[device.Id] = device;
            SaveSettings();
            _ = RefreshDevicesAsync(true);
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string targetAdbId) return;

        try
        {
            AndroidDevice? deviceSettings = null;

            // 1. Try to find the exact ID (USB Serial)
            if (_savedSettings.TryGetValue(targetAdbId, out var existing))
            {
                deviceSettings = existing;
            }
            // 2. If this is a Wi-Fi target, inherit the settings from its USB parent profile
            else if (targetAdbId.Contains(':'))
            {
                string ipOnly = targetAdbId.Split(':')[0];
                deviceSettings = _savedSettings.Values.FirstOrDefault(d => d.WifiIpAddress == ipOnly);
            }

            // 3. Fallback
            deviceSettings ??= new AndroidDevice { Id = targetAdbId };

            if (!deviceSettings.HasSeenShortcutsPrompt)
            {
                int sdkVersion = 99;
                try
                {
                    var psiAdb = new ProcessStartInfo
                    {
                        FileName = GetSecureToolPath("adb"),
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psiAdb.ArgumentList.Add("-s");
                    psiAdb.ArgumentList.Add(targetAdbId);
                    psiAdb.ArgumentList.Add("shell");
                    psiAdb.ArgumentList.Add("getprop");
                    psiAdb.ArgumentList.Add("ro.build.version.sdk");

                    using var process = Process.Start(psiAdb);
                    if (process != null)
                    {
                        string output = await process.StandardOutput.ReadToEndAsync();
                        await process.WaitForExitAsync();
                        if (int.TryParse(output.Trim(), out int parsedSdk)) sdkVersion = parsedSdk;
                    }
                }
                catch { }

                if (sdkVersion <= 26 && !_isClosed && !_isDialogOpen && this.Content?.XamlRoot != null)
                {
                    _isDialogOpen = true;
                    try
                    {
                        var dialog = new ContentDialog
                        {
                            Title = "Hardware Buttons Detected",
                            Content = "This appears to be an older device with physical navigation buttons.\n\nSince you won't see a software navigation bar on the screen, use these mouse and keyboard shortcuts instead:\n\n• HOME: Middle Mouse Click (Scroll Wheel)\n• BACK: Right Mouse Click\n• RECENT APPS: Alt + S (or Alt + W)\n• POWER (Wake/Sleep): Alt + P",
                            PrimaryButtonText = "Got it! Launch",
                            XamlRoot = this.Content.XamlRoot
                        };
                        await dialog.ShowAsync();
                    }
                    finally
                    {
                        _isDialogOpen = false;
                    }

                    deviceSettings.HasSeenShortcutsPrompt = true;
                    _savedSettings[deviceSettings.Id] = deviceSettings;
                    SaveSettings();
                }
            }

            string windowTitle = !string.IsNullOrWhiteSpace(deviceSettings.CustomName)
                ? deviceSettings.CustomName
                : $"Android Mirror - {targetAdbId}";

            var psi = new ProcessStartInfo
            {
                FileName = GetSecureToolPath("scrcpy"),
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(targetAdbId);
            psi.ArgumentList.Add("--window-title");
            psi.ArgumentList.Add(windowTitle);

            if (!string.IsNullOrWhiteSpace(deviceSettings.VideoBitrate) &&
                !deviceSettings.VideoBitrate.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                string bps = deviceSettings.VideoBitrate.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                psi.ArgumentList.Add("-b");
                psi.ArgumentList.Add($"{bps}M");
            }

            if (!string.IsNullOrWhiteSpace(deviceSettings.MaxResolution) &&
                !deviceSettings.MaxResolution.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-m");
                psi.ArgumentList.Add(deviceSettings.MaxResolution);
            }

            if (deviceSettings.TurnScreenOff)
            {
                psi.ArgumentList.Add("--turn-screen-off");
            }

            if (!deviceSettings.EnableAudio)
            {
                psi.ArgumentList.Add("--no-audio");
            }

            var scrcpyProcess = Process.Start(psi);
            if (scrcpyProcess != null)
            {
                // Monitor asynchronously so the handle is disposed on exit and immediate failures surface to the user
                _ = Task.Run(async () =>
                {
                    using (scrcpyProcess)
                    {
                        string stderr = await scrcpyProcess.StandardError.ReadToEndAsync();
                        await scrcpyProcess.WaitForExitAsync();

                        if (scrcpyProcess.ExitCode != 0 && !_isClosed)
                        {
                            string details = string.IsNullOrWhiteSpace(stderr)
                                ? $"scrcpy exited with code {scrcpyProcess.ExitCode}."
                                : stderr.Trim();

                            this.DispatcherQueue.TryEnqueue(async () =>
                            {
                                await ShowErrorDialog("Scrcpy Error", details);
                            });
                        }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            await ShowErrorDialog("Scrcpy Error", $"Ensure 'scrcpy' is installed and in your system PATH.\n\nDetails: {ex.Message}");
        }
    }

    private async Task ShowErrorDialog(string title, string content)
    {
        if (_isClosed || _isDialogOpen || this.Content?.XamlRoot == null) return;

        _isDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = content,
                CloseButtonText = "OK",
                XamlRoot = this.Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }
    }
}