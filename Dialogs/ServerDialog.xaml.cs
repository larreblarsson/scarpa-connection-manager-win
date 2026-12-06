using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ScarpaConnectionManager.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace scarpa_connection_manager_win.Dialogs;

public sealed partial class ServerDialog : Microsoft.UI.Xaml.Window
{
    public ObservableCollection<LoginActionStep> LoginActions { get; set; } = new();

    public ServerConfig Config { get; private set; }
    public bool Saved { get; private set; } = false;

    private bool _isColorUpdating = false;
    private bool _isUpdatingAntiIdle = false;
    private bool _isDialogOpen = false;
    private TaskCompletionSource<bool>? _tcs;

    public ObservableCollection<PortForwardRule> PortForwardRules { get; set; } = new();
    private readonly ObservableCollection<JumpHost> _jumpHosts = new();

    public ServerDialog(ServerConfig? existingConfig, IEnumerable<string> folders, string? defaultFolder = null)
    {
        this.InitializeComponent();
        this.Title = existingConfig == null ? "Add Server" : $"Edit {existingConfig.Name}";
        this.SystemBackdrop = new MicaBackdrop();

        // Center the window on the active monitor and clamp to its work area
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets\\scarpa_icon.ico");
        if (File.Exists(iconPath))
        {
            appWindow.SetIcon(iconPath);
        }

        int desiredWidth = 850;
        int desiredHeight = 920;

        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
        if (displayArea != null)
        {
            var workArea = displayArea.WorkArea;
            int windowWidth = Math.Min(desiredWidth, Math.Max(640, workArea.Width - 40));
            int windowHeight = Math.Min(desiredHeight, Math.Max(540, workArea.Height - 40));
            int x = workArea.X + Math.Max(0, (workArea.Width - windowWidth) / 2);
            int y = workArea.Y + Math.Max(0, (workArea.Height - windowHeight) / 2);
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, windowWidth, windowHeight));
        }
        else
        {
            appWindow.Resize(new Windows.Graphics.SizeInt32(desiredWidth, desiredHeight));
        }

        NavView.SelectedItem = NavView.MenuItems[0];
        foreach (var f in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            FolderBox.Items.Add(f);
        }

        TermFontBox.ItemsSource = GetSystemFontFamilies();

        if (existingConfig != null)
        {
            Config = existingConfig.Clone();

            // General
            NameBox.Text = Config.Name ?? "";
            HostBox.Text = Config.Host ?? "";
            PortBox.Text = (Config.Port > 0 ? Config.Port : 22).ToString();

            if (!string.IsNullOrEmpty(Config.Folder) && FolderBox.Items.Contains(Config.Folder))
                FolderBox.SelectedItem = Config.Folder;
            else
                FolderBox.Text = Config.Folder ?? "";

            UserBox.Text = Config.User ?? "";
            PassBox.Password = Config.Password.ToPlainString();
            KeyFileBox.Text = Config.KeyFile ?? "";

            foreach (ComboBoxItem item in AuthMethodBox.Items)
            {
                if (item != null && item.Content?.ToString() == Config.AuthMethod)
                {
                    AuthMethodBox.SelectedItem = item;
                    break;
                }
            }
            if (AuthMethodBox.SelectedItem == null) AuthMethodBox.SelectedIndex = 0;

            // Login Actions
            LoginActions.Clear();
            if (Config.LoginActions != null)
            {
                foreach (var action in Config.LoginActions)
                    LoginActions.Add(new LoginActionStep { Expect = action.Expect, Send = action.Send, Timeout = action.Timeout });
            }
            LoginActionList.ItemsSource = LoginActions;

            // Port Forwarding
            PortForwardRules.Clear();
            if (Config.PortForwardRules != null)
            {
                foreach (var rule in Config.PortForwardRules)
                {
                    PortForwardRules.Add(new PortForwardRule
                    {
                        Name = rule.Name,
                        Type = rule.Type,
                        SourcePort = rule.SourcePort,
                        DestinationHost = rule.DestinationHost,
                        DestinationPort = rule.DestinationPort
                    });
                }
            }
            PortForwardList.ItemsSource = PortForwardRules;

            // Terminal - Logging
            EnableLoggingSwitch.IsOn = Config.LoggingEnabled;
            LogPathTextBox.Text = Config.LogPath ?? "";
            if (Config.LogMode == "overwrite") OverwriteRadio.IsChecked = true;
            else AppendRadio.IsChecked = true;

            AppendDataCheck.IsChecked = Config.AppendDataToLog;
            LogConnectBox.Text = Config.LogConnectString ?? "";
            LogDisconnectBox.Text = Config.LogDisconnectString ?? "";
            LogEachLineBox.Text = Config.LogEachLineString ?? "";

            // Terminal - Anti-idle
            AntiIdleStringBox.Text = Config.AntiIdleString ?? "";
            AntiIdleIntervalBox.Value = Config.AntiIdleInterval > 0 ? Config.AntiIdleInterval : 10;
            AntiIdleCheck.IsChecked = Config.AntiIdleEnabled && !Config.AntiIdleNoOp;
            AntiIdleNoOpCheck.IsChecked = Config.AntiIdleEnabled && Config.AntiIdleNoOp;
            AntiIdleOption_Changed(this, new RoutedEventArgs());

            // Terminal - Startup Command
            StartupCmdCheck.IsChecked = Config.StartupCmdEnabled;
            StartupCmdPathBox.Text = Config.StartupCmdPath ?? "";

            // Appearance
            string fontStr = Config.TermFont ?? "Consolas 16";
            int lastSpace = fontStr.LastIndexOf(' ');
            string fontName = lastSpace > 0 ? fontStr[..lastSpace].Trim() : fontStr;
            double fontSize = 16;

            if (lastSpace > 0 &&
                double.TryParse(fontStr[(lastSpace + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSize) &&
                parsedSize >= 6 && parsedSize <= 144)
            {
                fontSize = parsedSize;
            }

            SetComboValue(TermFontBox, fontName);
            SetComboValue(TermFontSizeBox, fontSize.ToString(CultureInfo.InvariantCulture));

            TermFgBox.Text = Config.TermForeground ?? "#000000";
            TermBgBox.Text = Config.TermBackground ?? "#FFFFDD";
            TermScrollbackBox.Value = Config.TermScrollback > 0 ? Config.TermScrollback : 10000;

            SyncSchemeDropdown(TermFgBox.Text, TermBgBox.Text);
            UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgPicker);
            UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgPicker);

            string targetPalette = Config.TermPalette ?? "None";
            foreach (ComboBoxItem item in PaletteBox.Items)
            {
                if (item.Content?.ToString() == targetPalette)
                {
                    PaletteBox.SelectedItem = item;
                    break;
                }
            }

            // RDP
            RdpEnabledSwitch.IsOn = Config.RdpEnabled;
            RdpPortBox.Text = (Config.RdpPort > 0 ? Config.RdpPort : 3389).ToString();

            foreach (ComboBoxItem item in RdpResBox.Items)
            {
                if (item != null && item.Content?.ToString() == Config.RdpResolution)
                {
                    RdpResBox.SelectedItem = item;
                    break;
                }
            }
            if (RdpResBox.SelectedItem == null) RdpResBox.SelectedIndex = 0;

            RdpAudioCheck.IsChecked = Config.RdpAudio;
            RdpClipboardCheck.IsChecked = Config.RdpClipboard;
            RdpCertCheck.IsChecked = Config.RdpIgnoreCert;
            RdpDriveCheck.IsChecked = Config.RdpRedirectDrive;
            RdpDrivePathBox.Text = Config.RdpDrivePath ?? "";
        }
        else
        {
            Config = new ServerConfig();

            if (!string.IsNullOrEmpty(defaultFolder) && FolderBox.Items.Contains(defaultFolder))
                FolderBox.SelectedItem = defaultFolder;
            else
                FolderBox.Text = defaultFolder ?? "";

            AuthMethodBox.SelectedIndex = 0;
            AppendRadio.IsChecked = true;
            AntiIdleCheck.IsChecked = false;
            AntiIdleStringBox.Text = "\\n";
            AntiIdleIntervalBox.Value = 60;
            AntiIdleNoOpCheck.IsChecked = false;
            AntiIdleOption_Changed(this, new RoutedEventArgs());

            StartupCmdCheck.IsChecked = false;

            LoginActionList.ItemsSource = LoginActions;
            PortForwardList.ItemsSource = PortForwardRules;

            // Appearance
            string targetPalette = "None";
            foreach (ComboBoxItem item in PaletteBox.Items)
            {
                if (item != null && item.Content?.ToString() == targetPalette)
                {
                    PaletteBox.SelectedItem = item;
                    break;
                }
            }
            if (PaletteBox.SelectedItem == null) PaletteBox.SelectedIndex = 0;

            SetComboValue(TermFontBox, "Cascadia Mono");
            SetComboValue(TermFontSizeBox, "16");

            TermFgBox.Text = "#D0D0D0";
            TermBgBox.Text = "#101010";
            TermScrollbackBox.Value = 10000;

            SyncSchemeDropdown(TermFgBox.Text, TermBgBox.Text);
            UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgPicker);
            UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgPicker);

            RdpResBox.SelectedIndex = 0;
            RdpAudioCheck.IsChecked = true;
            RdpClipboardCheck.IsChecked = true;
            RdpCertCheck.IsChecked = true;
        }

        _jumpHosts = new ObservableCollection<JumpHost>(Config.JumpHosts ?? new());
        JumpHostsList.ItemsSource = _jumpHosts;
    }

    public Task<bool> ShowModalAsync()
    {
        _tcs = new TaskCompletionSource<bool>();
        this.Closed += (s, e) => _tcs.TrySetResult(Saved);
        this.Activate();
        return _tcs.Task;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args?.SelectedItem is NavigationViewItem item)
        {
            var tag = item.Tag?.ToString();
            GeneralPage.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
            TerminalPage.Visibility = tag == "Terminal" ? Visibility.Visible : Visibility.Collapsed;
            LoginActionPage.Visibility = tag == "LoginAction" ? Visibility.Visible : Visibility.Collapsed;
            AppearancePage.Visibility = tag == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
            RdpPage.Visibility = tag == "RDP" ? Visibility.Visible : Visibility.Collapsed;
            NetworkPage.Visibility = tag == "Network" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void AuthMethodBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeyFilePanel != null)
        {
            bool isKeyFile = (AuthMethodBox.SelectedItem as ComboBoxItem)?.Content?.ToString() == "key_file";
            KeyFilePanel.Visibility = isKeyFile ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void BrowseKeyFile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");

        var file = await picker.PickSingleFileAsync();
        if (file != null) KeyFileBox.Text = file.Path;
    }

    private async void BrowseLogPath_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;

        string currentPath = LogPathTextBox.Text;
        picker.SuggestedFileName = string.IsNullOrWhiteSpace(currentPath)
            ? "session.log"
            : Path.GetFileName(currentPath);

        picker.FileTypeChoices.Add("Log Files", new List<string> { ".log" });
        picker.FileTypeChoices.Add("Text Files", new List<string> { ".txt" });

        var file = await picker.PickSaveFileAsync();
        if (file != null)
        {
            LogPathTextBox.Text = file.Path;
        }
    }

    private async void BrowseStartupCmd_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        picker.FileTypeFilter.Add(".txt");
        picker.FileTypeFilter.Add(".sh");
        picker.FileTypeFilter.Add("*");

        var file = await picker.PickSingleFileAsync();
        if (file != null) StartupCmdPathBox.Text = file.Path;
    }

    private async void BrowseRdpDrive_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || this.Content?.XamlRoot == null) return;

        var driveOptions = new Dictionary<string, string>();

        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                string letter = d.Name.Replace("\\", "");
                string label = "Local Disk";
                if (d.IsReady && !string.IsNullOrWhiteSpace(d.VolumeLabel)) label = d.VolumeLabel;

                if (d.DriveType != DriveType.Network) driveOptions[letter] = $"{label} ({letter})";
            }
            catch { }
        }

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Network");
            if (key != null)
            {
                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    using var subKey = key.OpenSubKey(subKeyName);
                    string remotePath = subKey?.GetValue("RemotePath")?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(remotePath))
                    {
                        string letter = $"{subKeyName.ToUpperInvariant()}:";
                        driveOptions[letter] = $"{remotePath} ({letter})";
                    }
                }
            }
        }
        catch { }

        foreach (var root in Environment.GetLogicalDrives())
        {
            string letter = root.Replace("\\", "");
            if (!driveOptions.ContainsKey(letter)) driveOptions[letter] = $"Mapped Drive ({letter})";
        }

        var currentSelection = (RdpDrivePathBox.Text ?? "")
            .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim())
            .ToList();

        var treeView = new TreeView
        {
            SelectionMode = TreeViewSelectionMode.Multiple,
            CanDragItems = false
        };

        var drivesRoot = new TreeViewNode { Content = "Drives", IsExpanded = true };
        treeView.RootNodes.Add(drivesRoot);

        var nodeMapping = new Dictionary<TreeViewNode, string>();

        foreach (var kvp in driveOptions.OrderBy(k => k.Key))
        {
            var node = new TreeViewNode { Content = kvp.Value };
            nodeMapping[node] = kvp.Key;
            drivesRoot.Children.Add(node);

            if (currentSelection.Contains(kvp.Key) || currentSelection.Contains("*"))
            {
                treeView.SelectedNodes.Add(node);
            }
        }

        var plugInLaterNode = new TreeViewNode { Content = "Drives that I plug in later" };
        nodeMapping[plugInLaterNode] = "*";
        drivesRoot.Children.Add(plugInLaterNode);

        if (currentSelection.Contains("*"))
        {
            treeView.SelectedNodes.Add(plugInLaterNode);
        }

        var scrollViewer = new ScrollViewer
        {
            Content = treeView,
            MaxHeight = 350,
            Margin = new Thickness(0, 10, 0, 0)
        };

        var dialog = new ContentDialog
        {
            Title = "Local devices and resources",
            Content = scrollViewer,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.Content.XamlRoot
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
            var selectedDrives = new List<string>();
            foreach (var selectedNode in treeView.SelectedNodes)
            {
                if (nodeMapping.TryGetValue(selectedNode, out string? driveValue))
                {
                    selectedDrives.Add(driveValue);
                }
            }

            RdpDrivePathBox.Text = string.Join(";", selectedDrives.Distinct());
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            NavView.SelectedItem = NavView.MenuItems[0];
            NameBox.Focus(FocusState.Programmatic);
            return;
        }

        if (string.IsNullOrWhiteSpace(HostBox.Text))
        {
            NavView.SelectedItem = NavView.MenuItems[0];
            HostBox.Focus(FocusState.Programmatic);
            return;
        }

        Config.Name = NameBox.Text.Trim();
        Config.Host = HostBox.Text.Trim();
        Config.Port = int.TryParse(PortBox.Text, out int p) && p is > 0 and <= 65535 ? p : 22;

        Config.Folder = (FolderBox.SelectedItem?.ToString() ?? FolderBox.Text ?? "").Trim();
        Config.User = UserBox.Text.Trim();
        Config.Password = PassBox.Password.ToSecureString();
        Config.KeyFile = KeyFileBox.Text.Trim();

        if (AuthMethodBox.SelectedItem is ComboBoxItem item)
            Config.AuthMethod = item.Content?.ToString() ?? "password";

        // Terminal Logging
        Config.LoggingEnabled = EnableLoggingSwitch.IsOn;
        Config.LogPath = LogPathTextBox.Text.Trim();
        Config.LogMode = AppendRadio.IsChecked == true ? "append" : "overwrite";
        Config.AppendDataToLog = AppendDataCheck.IsChecked == true;
        Config.LogConnectString = LogConnectBox.Text;
        Config.LogDisconnectString = LogDisconnectBox.Text;
        Config.LogEachLineString = LogEachLineBox.Text;

        // Terminal Anti-idle
        Config.AntiIdleEnabled = AntiIdleCheck.IsChecked == true || AntiIdleNoOpCheck.IsChecked == true;
        Config.AntiIdleString = AntiIdleStringBox.Text;
        Config.AntiIdleInterval = double.IsNaN(AntiIdleIntervalBox.Value) ? 60 : (int)AntiIdleIntervalBox.Value;
        Config.AntiIdleNoOp = AntiIdleNoOpCheck.IsChecked == true;

        // Terminal Startup Command
        Config.StartupCmdEnabled = StartupCmdCheck.IsChecked == true;
        Config.StartupCmdPath = StartupCmdPathBox.Text.Trim();

        if (Config.StartupCmdEnabled && !string.IsNullOrWhiteSpace(Config.StartupCmdPath) && File.Exists(Config.StartupCmdPath))
        {
            try
            {
                using var sha256 = System.Security.Cryptography.SHA256.Create();
                using var stream = File.OpenRead(Config.StartupCmdPath);
                Config.StartupCmdHash = Convert.ToBase64String(sha256.ComputeHash(stream));
            }
            catch
            {
                Config.StartupCmdHash = null;
            }
        }
        else
        {
            Config.StartupCmdHash = null;
        }

        // Login Actions
        Config.LoginActions = new List<LoginActionStep>(LoginActions);

        // Appearance
        string finalFont = GetComboValue(TermFontBox, "Consolas").Trim();
        if (string.IsNullOrWhiteSpace(finalFont)) finalFont = "Consolas";

        string rawSize = GetComboValue(TermFontSizeBox, "16").Trim();
        double validSize = double.TryParse(rawSize, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFontSize) && parsedFontSize >= 6 && parsedFontSize <= 144
            ? parsedFontSize
            : 16;

        Config.TermFont = $"{finalFont} {validSize.ToString(CultureInfo.InvariantCulture)}";
        Config.TermForeground = string.IsNullOrWhiteSpace(TermFgBox.Text) ? "#000000" : TermFgBox.Text.Trim();
        Config.TermBackground = string.IsNullOrWhiteSpace(TermBgBox.Text) ? "#FFFFDD" : TermBgBox.Text.Trim();
        Config.TermScrollback = double.IsNaN(TermScrollbackBox.Value) ? 10000 : Math.Clamp((int)TermScrollbackBox.Value, 100, 1_000_000);
        Config.TermPalette = (PaletteBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "None";

        // Port Forward
        Config.PortForwardRules = new List<PortForwardRule>(PortForwardRules);

        // RDP
        Config.RdpEnabled = RdpEnabledSwitch.IsOn;
        Config.RdpPort = int.TryParse(RdpPortBox.Text, out int rdpPort) && rdpPort is > 0 and <= 65535 ? rdpPort : 3389;
        Config.RdpResolution = (RdpResBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Full Screen";
        Config.RdpAudio = RdpAudioCheck.IsChecked == true;
        Config.RdpClipboard = RdpClipboardCheck.IsChecked == true;
        Config.RdpIgnoreCert = RdpCertCheck.IsChecked == true;
        Config.RdpRedirectDrive = RdpDriveCheck.IsChecked == true;
        Config.RdpDrivePath = RdpDrivePathBox.Text.Trim();
        Config.JumpHosts = new List<JumpHost>(_jumpHosts);

        Saved = true;
        _tcs?.TrySetResult(true);
        this.Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _tcs?.TrySetResult(false);
        this.Close();
    }

    // --- POPUP DIALOG LOGIN ACTIONS HANDLERS ---

    private async void LoginAction_Add_Click(object sender, RoutedEventArgs e)
    {
        var newStep = new LoginActionStep { Expect = "", Send = "", Timeout = 5 };
        if (await ShowLoginActionEditorAsync("Add Sequence Step", newStep))
        {
            LoginActions.Add(newStep);
        }
    }

    private async void LoginAction_Edit_Click(object sender, RoutedEventArgs e)
    {
        if (LoginActionList.SelectedItem is not LoginActionStep selectedStep)
        {
            await ShowAlertAsync("Selection", "Please select a step to edit.");
            return;
        }

        if (await ShowLoginActionEditorAsync("Edit Sequence Step", selectedStep))
        {
            int idx = LoginActions.IndexOf(selectedStep);
            if (idx >= 0) LoginActions[idx] = selectedStep;
        }
    }

    private void LoginAction_Delete_Click(object sender, RoutedEventArgs e)
    {
        if (LoginActionList.SelectedItem is LoginActionStep step) LoginActions.Remove(step);
    }

    private void LoginAction_Up_Click(object sender, RoutedEventArgs e)
    {
        int idx = LoginActionList.SelectedIndex;
        if (idx > 0)
        {
            var item = LoginActions[idx];
            LoginActions.RemoveAt(idx);
            LoginActions.Insert(idx - 1, item);
            LoginActionList.SelectedIndex = idx - 1;
        }
    }

    private void LoginAction_Down_Click(object sender, RoutedEventArgs e)
    {
        int idx = LoginActionList.SelectedIndex;
        if (idx >= 0 && idx < LoginActions.Count - 1)
        {
            var item = LoginActions[idx];
            LoginActions.RemoveAt(idx);
            LoginActions.Insert(idx + 1, item);
            LoginActionList.SelectedIndex = idx + 1;
        }
    }

    private async Task<bool> ShowLoginActionEditorAsync(string title, LoginActionStep step)
    {
        if (_isDialogOpen || this.Content?.XamlRoot == null) return false;

        var expectBox = new TextBox { Text = step.Expect, Header = "Expect" };
        var sendBox = new TextBox { Text = step.Send, Header = "Send" };
        var timeoutBox = new NumberBox { Value = step.Timeout, Header = "Timeout (seconds)", Minimum = 1, Maximum = 300, HorizontalAlignment = HorizontalAlignment.Stretch };

        var contentPanel = new StackPanel
        {
            Spacing = 10,
            Width = 320,
            Children =
            {
                expectBox,
                sendBox,
                timeoutBox
            }
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = contentPanel,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.Content.XamlRoot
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
            step.Expect = expectBox.Text.Trim();
            step.Send = sendBox.Text; // Keep original formatting for passwords or spaces
            step.Timeout = double.IsNaN(timeoutBox.Value) ? 5 : (int)timeoutBox.Value;
            return true;
        }
        return false;
    }

    // --- OTHER UI HANDLERS ---

    private void ShowPasswordCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (PassBox != null)
        {
            PassBox.PasswordRevealMode = ShowPasswordCheck.IsChecked == true
                ? PasswordRevealMode.Visible
                : PasswordRevealMode.Hidden;
        }
    }

    private void ColorSchemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isColorUpdating) return;

        if (ColorSchemeBox.SelectedItem is ComboBoxItem item && item.Content != null)
        {
            _isColorUpdating = true;
            try
            {
                string scheme = item.Content.ToString() ?? "";

                switch (scheme)
                {
                    case "Black on light yellow":
                        TermFgBox.Text = "#000000"; TermBgBox.Text = "#FFFFDD"; break;
                    case "Black on white":
                        TermFgBox.Text = "#000000"; TermBgBox.Text = "#FFFFFF"; break;
                    case "Gray on black":
                        TermFgBox.Text = "#AAAAAA"; TermBgBox.Text = "#000000"; break;
                    case "Green on black":
                        TermFgBox.Text = "#00FF00"; TermBgBox.Text = "#000000"; break;
                    case "White on black":
                        TermFgBox.Text = "#FFFFFF"; TermBgBox.Text = "#000000"; break;
                }

                UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgPicker);
                UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgPicker);
            }
            finally
            {
                _isColorUpdating = false;
            }
        }
    }

    private void ColorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            if (tb.Equals(TermFgBox)) UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgPicker);
            if (tb.Equals(TermBgBox)) UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgPicker);

            if (!_isColorUpdating && ColorSchemeBox.SelectedIndex != 5 && tb.FocusState != FocusState.Unfocused)
            {
                _isColorUpdating = true;
                try { ColorSchemeBox.SelectedIndex = 5; }
                finally { _isColorUpdating = false; }
            }
        }
    }

    private static void UpdateColorPreview(string hex, Microsoft.UI.Xaml.Shapes.Rectangle preview, ColorPicker? picker = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && hex.StartsWith('#'))
            {
                hex = hex.TrimStart('#');
                byte a = 255;
                int offset = 0;

                if (hex.Length == 8)
                {
                    a = Convert.ToByte(hex[..2], 16);
                    offset = 2;
                }

                if (hex.Length == 6 || hex.Length == 8)
                {
                    byte r = Convert.ToByte(hex.Substring(offset, 2), 16);
                    byte g = Convert.ToByte(hex.Substring(offset + 2, 2), 16);
                    byte b = Convert.ToByte(hex.Substring(offset + 4, 2), 16);

                    var color = Windows.UI.Color.FromArgb(a, r, g, b);
                    preview.Fill = new SolidColorBrush(color);
                    if (picker != null && picker.Color != color)
                    {
                        picker.Color = color;
                    }
                }
            }
        }
        catch { }
    }

    private void TermFgPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_isColorUpdating) return;

        _isColorUpdating = true;
        try
        {
            TermFgBox.Text = $"#{args.NewColor.R:X2}{args.NewColor.G:X2}{args.NewColor.B:X2}";
            UpdateColorPreview(TermFgBox.Text, TermFgPreview);
            ColorSchemeBox.SelectedIndex = 5;
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private void TermBgPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_isColorUpdating) return;

        _isColorUpdating = true;
        try
        {
            TermBgBox.Text = $"#{args.NewColor.R:X2}{args.NewColor.G:X2}{args.NewColor.B:X2}";
            UpdateColorPreview(TermBgBox.Text, TermBgPreview);
            ColorSchemeBox.SelectedIndex = 5;
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private void ResetAppearance_Click(object sender, RoutedEventArgs e)
    {
        var localSettings = new Services.UnpackagedSettings();

        _isColorUpdating = true;
        try
        {
            int paletteIdx = Convert.ToInt32(localSettings.Values["GlobalDefaultPalette"] ?? 0);
            PaletteBox.SelectedIndex = Math.Clamp(paletteIdx, 0, PaletteBox.Items.Count - 1);

            int schemeIdx = Convert.ToInt32(localSettings.Values["GlobalDefaultScheme"] ?? 0);
            ColorSchemeBox.SelectedIndex = Math.Clamp(schemeIdx, 0, ColorSchemeBox.Items.Count - 1);

            TermFgBox.Text = localSettings.Values["GlobalDefaultFg"] as string ?? "#000000";
            TermBgBox.Text = localSettings.Values["GlobalDefaultBg"] as string ?? "#FFFFDD";

            string globalFont = localSettings.Values["GlobalDefaultFont"] as string ?? "Consolas 16";
            int lastSpaceGlobal = globalFont.LastIndexOf(' ');
            string globalFontName = lastSpaceGlobal > 0 ? globalFont[..lastSpaceGlobal].Trim() : globalFont.Trim();
            double globalFontSize = 16;

            if (lastSpaceGlobal > 0 &&
                double.TryParse(globalFont[(lastSpaceGlobal + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedGlobalSize) &&
                parsedGlobalSize >= 6 && parsedGlobalSize <= 144)
            {
                globalFontSize = parsedGlobalSize;
            }

            SetComboValue(TermFontBox, string.IsNullOrWhiteSpace(globalFontName) ? "Consolas" : globalFontName);
            SetComboValue(TermFontSizeBox, globalFontSize.ToString(CultureInfo.InvariantCulture));

            double scrollback = Convert.ToDouble(localSettings.Values["GlobalDefaultScrollback"] ?? 10000.0);
            TermScrollbackBox.Value = double.IsNaN(scrollback) ? 10000.0 : Math.Clamp(scrollback, 100, 1_000_000);

            string? globalLog = localSettings.Values["GlobalDefaultLogPath"] as string;
            if (!string.IsNullOrWhiteSpace(globalLog))
            {
                LogPathTextBox.Text = globalLog;
            }

            UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgPicker);
            UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgPicker);
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private void SyncSchemeDropdown(string fg, string bg)
    {
        _isColorUpdating = true;
        try
        {
            string fgUpper = fg?.ToUpperInvariant() ?? "";
            string bgUpper = bg?.ToUpperInvariant() ?? "";

            if (fgUpper == "#000000" && bgUpper == "#FFFFDD") ColorSchemeBox.SelectedIndex = 0;
            else if (fgUpper == "#000000" && bgUpper == "#FFFFFF") ColorSchemeBox.SelectedIndex = 1;
            else if (fgUpper == "#AAAAAA" && bgUpper == "#000000") ColorSchemeBox.SelectedIndex = 2;
            else if (fgUpper == "#00FF00" && bgUpper == "#000000") ColorSchemeBox.SelectedIndex = 3;
            else if (fgUpper == "#FFFFFF" && bgUpper == "#000000") ColorSchemeBox.SelectedIndex = 4;
            else ColorSchemeBox.SelectedIndex = 5;
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    // --- POPUP DIALOG PORT FORWARDING HANDLERS ---

    private async void PortForward_Add_Click(object sender, RoutedEventArgs e)
    {
        var newRule = new PortForwardRule { Name = "", Type = "Local", SourcePort = 8080, DestinationHost = "localhost", DestinationPort = 80 };
        if (await ShowPortForwardEditorAsync("Add Port Forwarding Rule", newRule))
        {
            PortForwardRules.Add(newRule);
        }
    }

    private async void PortForward_Edit_Click(object sender, RoutedEventArgs e)
    {
        if (PortForwardList.SelectedItem is not PortForwardRule selectedRule)
        {
            await ShowAlertAsync("Selection", "Please select a rule to edit.");
            return;
        }

        if (await ShowPortForwardEditorAsync("Edit Port Forwarding Rule", selectedRule))
        {
            int idx = PortForwardRules.IndexOf(selectedRule);
            if (idx >= 0) PortForwardRules[idx] = selectedRule;
        }
    }

    private void PortForward_Delete_Click(object sender, RoutedEventArgs e)
    {
        if (PortForwardList.SelectedItem is PortForwardRule rule)
        {
            PortForwardRules.Remove(rule);
        }
    }

    private async Task<bool> ShowPortForwardEditorAsync(string title, PortForwardRule rule)
    {
        if (_isDialogOpen || this.Content?.XamlRoot == null) return false;

        var nameBox = new TextBox { Text = rule.Name, Header = "Rule Name" };
        var typeBox = new ComboBox
        {
            ItemsSource = new[] { "Local", "Remote", "Dynamic" },
            SelectedItem = rule.Type,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var sourcePortBox = new TextBox { Text = rule.SourcePort.ToString(), Header = "Source Port" };
        var destHostBox = new TextBox { Text = rule.DestinationHost, Header = "Destination Host" };
        var destPortBox = new TextBox { Text = rule.DestinationPort.ToString(), Header = "Destination Port" };

        var contentPanel = new StackPanel
        {
            Spacing = 10,
            Width = 300,
            Children =
            {
                nameBox,
                new TextBlock { Text = "Type" },
                typeBox,
                sourcePortBox,
                destHostBox,
                destPortBox
            }
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = contentPanel,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.Content.XamlRoot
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
            rule.Name = nameBox.Text.Trim();
            rule.Type = typeBox.SelectedItem?.ToString() ?? "Local";
            if (int.TryParse(sourcePortBox.Text, out int sp) && sp is > 0 and <= 65535) rule.SourcePort = sp;
            rule.DestinationHost = destHostBox.Text.Trim();
            if (int.TryParse(destPortBox.Text, out int dp) && dp is > 0 and <= 65535) rule.DestinationPort = dp;
            return true;
        }
        return false;
    }

    private async Task ShowAlertAsync(string title, string message)
    {
        if (_isDialogOpen || this.Content?.XamlRoot == null) return;

        _isDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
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

    private static string GetComboValue(ComboBox cb, string fallback)
    {
        if (cb.IsEditable && !string.IsNullOrWhiteSpace(cb.Text)) return cb.Text;
        if (cb.SelectedItem is ComboBoxItem item) return item.Content?.ToString() ?? fallback;
        if (cb.SelectedItem != null) return cb.SelectedItem.ToString() ?? fallback;
        if (!string.IsNullOrWhiteSpace(cb.Text)) return cb.Text;
        return fallback;
    }

    private static void SetComboValue(ComboBox cb, string targetValue)
    {
        foreach (var item in cb.Items)
        {
            string itemStr = (item as ComboBoxItem)?.Content?.ToString() ?? item?.ToString() ?? "";
            if (string.Equals(itemStr, targetValue, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        cb.Text = targetValue;
    }

    // --- POPUP DIALOG JUMP HOST HANDLERS ---

    private async void BtnAddJumpHost_Click(object sender, RoutedEventArgs e)
    {
        var newHost = new JumpHost { Port = 22 };
        if (await ShowJumpHostDialogAsync("Add Jump Host", newHost))
        {
            _jumpHosts.Add(newHost);
        }
    }

    private async void BtnEditJumpHost_Click(object sender, RoutedEventArgs e)
    {
        if (JumpHostsList.SelectedItem is not JumpHost selectedHost)
        {
            await ShowAlertAsync("Selection", "Please select a jump host to edit.");
            return;
        }

        var editHost = new JumpHost
        {
            Host = selectedHost.Host,
            Port = selectedHost.Port,
            User = selectedHost.User,
            Password = selectedHost.Password
        };

        if (await ShowJumpHostDialogAsync("Edit Jump Host", editHost))
        {
            int idx = _jumpHosts.IndexOf(selectedHost);
            if (idx >= 0) _jumpHosts[idx] = editHost;
        }
    }

    private void BtnDeleteJumpHost_Click(object sender, RoutedEventArgs e)
    {
        if (JumpHostsList.SelectedItem is JumpHost host) _jumpHosts.Remove(host);
    }

    private void BtnMoveJumpHostUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = JumpHostsList.SelectedIndex;
        if (idx > 0)
        {
            var item = _jumpHosts[idx];
            _jumpHosts.RemoveAt(idx);
            _jumpHosts.Insert(idx - 1, item);
            JumpHostsList.SelectedIndex = idx - 1;
        }
    }

    private void BtnMoveJumpHostDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = JumpHostsList.SelectedIndex;
        if (idx >= 0 && idx < _jumpHosts.Count - 1)
        {
            var item = _jumpHosts[idx];
            _jumpHosts.RemoveAt(idx);
            _jumpHosts.Insert(idx + 1, item);
            JumpHostsList.SelectedIndex = idx + 1;
        }
    }

    private async Task<bool> ShowJumpHostDialogAsync(string title, JumpHost host)
    {
        if (_isDialogOpen || this.Content?.XamlRoot == null) return false;

        var hostBox = new TextBox { Text = host.Host, Width = 250 };
        var portBox = new NumberBox { Value = host.Port > 0 ? host.Port : 22, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 150 };
        var userBox = new TextBox { Text = host.User, Width = 250 };
        var passBox = new PasswordBox { Password = host.Password.ToPlainString(), Width = 250 };

        var grid = new Grid { ColumnSpacing = 15, RowSpacing = 15 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < 4; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void AddRow(string label, UIElement input, int row)
        {
            var txt = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(txt, row);
            Grid.SetColumn(txt, 0);
            grid.Children.Add(txt);

            Grid.SetRow((FrameworkElement)input, row);
            Grid.SetColumn((FrameworkElement)input, 1);
            grid.Children.Add(input);
        }

        AddRow("Host:", hostBox, 0);
        AddRow("Port:", portBox, 1);
        AddRow("User:", userBox, 2);
        AddRow("Password:", passBox, 3);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = grid,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.Content.XamlRoot
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(hostBox.Text))
            {
                args.Cancel = true;
                hostBox.Focus(FocusState.Programmatic);
            }
        };

        hostBox.Loaded += (s, ev) => hostBox.Focus(FocusState.Programmatic);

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
            host.Host = hostBox.Text.Trim();
            host.Port = double.IsNaN(portBox.Value) ? 22 : (int)portBox.Value;
            host.User = userBox.Text.Trim();
            host.Password = passBox.Password.ToSecureString();
            return true;
        }
        return false;
    }

    #region Windows System Font Enumeration (DirectWrite)

    internal static List<string> GetSystemFontFamilies()
    {
        var fonts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var factoryGuid = new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
            int hr = DWriteCreateFactory(0, ref factoryGuid, out object factoryObj);
            if (hr == 0 && factoryObj is IDWriteFactory factory)
            {
                factory.GetSystemFontCollection(out IDWriteFontCollection collection, false);
                uint count = collection.GetFontFamilyCount();
                string userLocale = CultureInfo.CurrentUICulture.Name;

                for (uint i = 0; i < count; i++)
                {
                    collection.GetFontFamily(i, out IDWriteFontFamily family);
                    family.GetFamilyNames(out IDWriteLocalizedStrings names);

                    uint nameIndex = 0;
                    if (!names.FindLocaleName(userLocale, out nameIndex, out bool exists) || !exists)
                    {
                        if (!names.FindLocaleName("en-us", out nameIndex, out exists) || !exists)
                        {
                            nameIndex = 0;
                        }
                    }

                    names.GetStringLength(nameIndex, out uint length);
                    var sb = new System.Text.StringBuilder((int)length + 1);
                    names.GetString(nameIndex, sb, length + 1);

                    string fontName = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(fontName) && !fontName.StartsWith('@'))
                    {
                        fonts.Add(fontName);
                    }
                }
            }
        }
        catch
        {
            fonts.Add("Cascadia Code");
            fonts.Add("Cascadia Mono");
            fonts.Add("Consolas");
            fonts.Add("Courier New");
        }

        var sortedFonts = fonts.ToList();
        sortedFonts.Sort(StringComparer.CurrentCultureIgnoreCase);
        return sortedFonts;
    }

    [System.Runtime.InteropServices.DllImport("dwrite.dll")]
    private static extern int DWriteCreateFactory(
        int factoryType,
        ref Guid iid,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.IUnknown)] out object factory);

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFactory
    {
        int GetSystemFontCollection(
            out IDWriteFontCollection fontCollection,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool checkForUpdates);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("a84cee02-3eea-4eee-a827-87c1a02a0fcc")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFontCollection
    {
        [System.Runtime.InteropServices.PreserveSig]
        uint GetFontFamilyCount();
        int GetFontFamily(uint index, out IDWriteFontFamily fontFamily);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("da20d8ef-812a-4c43-9802-62ec4abd7add")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFontFamily
    {
        int GetFontCollection(out IDWriteFontCollection fontCollection);
        [System.Runtime.InteropServices.PreserveSig]
        uint GetFontCount();
        int GetFont(uint index, out IntPtr font);
        int GetFamilyNames(out IDWriteLocalizedStrings names);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("08256209-099a-4b34-b86d-c22b110e7771")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteLocalizedStrings
    {
        [System.Runtime.InteropServices.PreserveSig]
        uint GetCount();
        [System.Runtime.InteropServices.PreserveSig]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        bool FindLocaleName(
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string localeName,
            out uint index,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] out bool exists);
        int GetLocaleNameLength(uint index, out uint length);
        int GetLocaleName(
            uint index,
            [System.Runtime.InteropServices.Out, System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] System.Text.StringBuilder localeName,
            uint size);
        int GetStringLength(uint index, out uint length);
        int GetString(
            uint index,
            [System.Runtime.InteropServices.Out, System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] System.Text.StringBuilder stringBuffer,
            uint size);
    }

    #endregion

    private void AntiIdleOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingAntiIdle || AntiIdleCheck == null || AntiIdleStringBox == null || AntiIdleNoOpCheck == null)
            return;

        _isUpdatingAntiIdle = true;
        try
        {
            if (ReferenceEquals(sender, AntiIdleNoOpCheck) && AntiIdleNoOpCheck.IsChecked == true)
            {
                AntiIdleCheck.IsChecked = false;
            }
            else if (ReferenceEquals(sender, AntiIdleCheck) && AntiIdleCheck.IsChecked == true)
            {
                AntiIdleNoOpCheck.IsChecked = false;
            }
            else if (AntiIdleNoOpCheck.IsChecked == true && AntiIdleCheck.IsChecked == true)
            {
                AntiIdleCheck.IsChecked = false;
            }

            bool sendString = AntiIdleCheck.IsChecked == true;
            bool useNoOp = AntiIdleNoOpCheck.IsChecked == true;

            AntiIdleCheck.IsEnabled = true;
            AntiIdleCheck.Opacity = useNoOp ? 0.45 : 1.0;

            AntiIdleStringBox.IsEnabled = sendString;

            AntiIdleNoOpCheck.IsEnabled = true;
            AntiIdleNoOpCheck.Opacity = sendString ? 0.45 : 1.0;
        }
        finally
        {
            _isUpdatingAntiIdle = false;
        }
    }
}