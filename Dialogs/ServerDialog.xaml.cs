using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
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
    private string _savedPickerHex = "";
    private int _savedSchemeIndex = 0;
    private bool _colorPickerConfirmed = false;
    private readonly HashSet<Microsoft.UI.Xaml.Controls.Primitives.ColorSpectrum> _hookedSpectrums = new();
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
                UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgHexLabel, TermFgPicker);
                UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgHexLabel, TermBgPicker);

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
                UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgHexLabel, TermFgPicker);
                UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgHexLabel, TermBgPicker);

                RdpResBox.SelectedIndex = 0;
                RdpAudioCheck.IsChecked = true;
                RdpClipboardCheck.IsChecked = true;
                RdpCertCheck.IsChecked = true;
            }

            _jumpHosts = new ObservableCollection<JumpHost>(Config.JumpHosts ?? new());
            JumpHostsList.ItemsSource = _jumpHosts;

            UpdateAuthMethodUI();
            UpdateTerminalPreview();
            UpdateLoginActionButtonsState();
            UpdatePortForwardButtonsState();
            UpdateJumpHostButtonsState();

        if (existingConfig == null)
        {
            void OnNameBoxLoaded(object sender, RoutedEventArgs args)
            {
                NameBox.Loaded -= OnNameBoxLoaded;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    NameBox.Focus(FocusState.Programmatic);
                });
            }
            NameBox.Loaded += OnNameBoxLoaded;
        }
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
        => UpdateAuthMethodUI();

    private void UpdateAuthMethodUI()
    {
        if (KeyFilePanel == null || PassBox == null || ShowPasswordCheck == null || AskPasswordHintText == null)
            return;

        string method = (AuthMethodBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "password";
        bool isKeyFile = method == "key_file";
        bool isAsk = method == "ask";

        KeyFilePanel.Visibility = isKeyFile ? Visibility.Visible : Visibility.Collapsed;

        PassBox.IsEnabled = !isAsk;
        PassBox.Header = isKeyFile ? "Key Passphrase (optional)" : "Password";
        PassBox.PlaceholderText = isAsk
            ? "Prompted at connect"
            : (isKeyFile ? "Leave empty if key is unencrypted" : "");

        ShowPasswordCheck.Visibility = isAsk ? Visibility.Collapsed : Visibility.Visible;
        AskPasswordHintText.Visibility = isAsk ? Visibility.Visible : Visibility.Collapsed;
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

    private void ShowValidationError(int navIndex, string title, string message, Control focusTarget)
    {
        NavView.SelectedItem = NavView.MenuItems[navIndex];
        ValidationInfoBar.Title = title;
        ValidationInfoBar.Message = message;
        ValidationInfoBar.IsOpen = true;
        focusTarget.Focus(FocusState.Programmatic);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            ShowValidationError(0, "Missing Display Name", "Please enter a display name for this server.", NameBox);
            return;
        }

        if (string.IsNullOrWhiteSpace(HostBox.Text))
        {
            ShowValidationError(0, "Missing Host / IP", "Please enter a hostname or IP address.", HostBox);
            return;
        }

        if (!int.TryParse(PortBox.Text.Trim(), out int p) || p is < 1 or > 65535)
        {
            ShowValidationError(0, "Invalid Port", "SSH port must be a number between 1 and 65535.", PortBox);
            return;
        }

        string authMethod = (AuthMethodBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "password";
        if (authMethod == "key_file" && string.IsNullOrWhiteSpace(KeyFileBox.Text))
        {
            ShowValidationError(0, "Missing Private Key", "Please select or enter a private key file path.", KeyFileBox);
            return;
        }

        int rdpPort = 3389;
        if (RdpEnabledSwitch.IsOn && (!int.TryParse(RdpPortBox.Text.Trim(), out rdpPort) || rdpPort is < 1 or > 65535))
        {
            ShowValidationError(4, "Invalid RDP Port", "RDP port must be a number between 1 and 65535.", RdpPortBox);
            return;
        }

        ValidationInfoBar.IsOpen = false;

        Config.Name = NameBox.Text.Trim();
        Config.Host = HostBox.Text.Trim();
        Config.Port = p;

        Config.Folder = (FolderBox.SelectedItem?.ToString() ?? FolderBox.Text ?? "").Trim();
        Config.User = UserBox.Text.Trim();
        Config.Password = PassBox.Password.ToSecureString();
        Config.KeyFile = KeyFileBox.Text.Trim();
        Config.AuthMethod = authMethod;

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
        Config.RdpPort = rdpPort;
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

    private void LoginActionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateLoginActionButtonsState();

    private void LoginActionList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (LoginActionList.SelectedItem is LoginActionStep)
            LoginAction_Edit_Click(sender, new RoutedEventArgs());
    }

    private void UpdateLoginActionButtonsState()
    {
        int idx = LoginActionList.SelectedIndex;
        bool hasSelection = idx >= 0 && idx < LoginActions.Count;
        BtnEditLoginAction.IsEnabled = hasSelection;
        BtnDeleteLoginAction.IsEnabled = hasSelection;
        BtnMoveLoginActionUp.IsEnabled = hasSelection && idx > 0;
        BtnMoveLoginActionDown.IsEnabled = hasSelection && idx < LoginActions.Count - 1;
    }

    private async void LoginAction_Add_Click(object sender, RoutedEventArgs e)
    {
        var newStep = new LoginActionStep { Expect = "", Send = "", Timeout = 5 };
        if (await ShowLoginActionEditorAsync("Add Sequence Step", newStep))
        {
            LoginActions.Add(newStep);
            LoginActionList.SelectedItem = newStep;
            UpdateLoginActionButtonsState();
        }
    }

    private async void LoginAction_Edit_Click(object sender, RoutedEventArgs e)
    {
        if (LoginActionList.SelectedItem is not LoginActionStep selectedStep)
        {
            await ShowAlertAsync("Selection", "Please select a step to edit.");
            return;
        }

        var editedStep = new LoginActionStep
        {
            Expect = selectedStep.Expect,
            Send = selectedStep.Send,
            Timeout = selectedStep.Timeout
        };

        if (await ShowLoginActionEditorAsync("Edit Sequence Step", editedStep))
        {
            int idx = LoginActions.IndexOf(selectedStep);
            if (idx >= 0)
            {
                LoginActions[idx] = editedStep;
                LoginActionList.SelectedIndex = idx;
                UpdateLoginActionButtonsState();
            }
        }
    }

    private void LoginAction_Delete_Click(object sender, RoutedEventArgs e)
    {
        if (LoginActionList.SelectedItem is LoginActionStep step)
        {
            LoginActions.Remove(step);
            UpdateLoginActionButtonsState();
        }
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
            UpdateLoginActionButtonsState();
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
            UpdateLoginActionButtonsState();
        }
    }

    private async Task<bool> ShowEditorDialogAsync(
        string title,
        UIElement content,
        Func<Action<string, Control?>, bool> validate,
        Control? initialFocus = null)
    {
        if (_isDialogOpen || this.Content?.XamlRoot == null) return false;

        var errorBar = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsOpen = false,
            IsClosable = false
        };

        var wrapper = new StackPanel
        {
            Spacing = 12,
            Children = { errorBar, content }
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = wrapper,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = (this.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            XamlRoot = this.Content.XamlRoot
        };

        void ReportError(string message, Control? target)
        {
            errorBar.Message = message;
            errorBar.IsOpen = true;
            if (target != null)
            {
                target.Focus(FocusState.Programmatic);
                if (target is TextBox tb) tb.SelectAll();
            }
        }

        dialog.PrimaryButtonClick += (_, args) =>
        {
            errorBar.IsOpen = false;
            if (!validate(ReportError))
            {
                args.Cancel = true;
            }
        };

        if (initialFocus != null)
        {
            dialog.Opened += (_, _) => initialFocus.Focus(FocusState.Programmatic);
        }

        _isDialogOpen = true;
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async Task<bool> ShowLoginActionEditorAsync(string title, LoginActionStep step)
    {
        var expectBox = new TextBox
        {
            Text = step.Expect,
            Header = "Expect",
            PlaceholderText = "e.g. password: or $"
        };
        var sendBox = new TextBox
        {
            Text = step.Send,
            Header = "Send",
            PlaceholderText = "Text or command to send"
        };
        var timeoutBox = new NumberBox
        {
            Value = step.Timeout > 0 ? step.Timeout : 5,
            Header = "Timeout (seconds)",
            Minimum = 1,
            Maximum = 300,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var contentPanel = new StackPanel
        {
            Spacing = 12,
            Width = 320,
            Children = { expectBox, sendBox, timeoutBox }
        };

        bool confirmed = await ShowEditorDialogAsync(title, contentPanel, reportError =>
        {
            if (string.IsNullOrWhiteSpace(expectBox.Text))
            {
                reportError("Please enter the expected prompt text.", expectBox);
                return false;
            }

            if (double.IsNaN(timeoutBox.Value) || timeoutBox.Value is < 1 or > 300)
            {
                reportError("Timeout must be between 1 and 300 seconds.", timeoutBox);
                return false;
            }

            return true;
        }, initialFocus: expectBox);

        if (confirmed)
        {
            step.Expect = expectBox.Text.Trim();
            step.Send = sendBox.Text; // Keep original formatting for passwords or spaces
            step.Timeout = Math.Clamp((int)timeoutBox.Value, 1, 300);
            return true;
        }
        return false;
    }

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

                UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgHexLabel, TermFgPicker);
                UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgHexLabel, TermBgPicker);
                UpdateTerminalPreview();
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
            if (tb.Equals(TermFgBox)) UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgHexLabel, TermFgPicker);
            if (tb.Equals(TermBgBox)) UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgHexLabel, TermBgPicker);
            UpdateTerminalPreview();

            if (!_isColorUpdating && ColorSchemeBox.SelectedIndex != 5 && tb.FocusState != FocusState.Unfocused)
            {
                _isColorUpdating = true;
                try { ColorSchemeBox.SelectedIndex = 5; }
                finally { _isColorUpdating = false; }
            }
        }
    }

    private static bool TryParseHexColor(string? hex, out Windows.UI.Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex) || !hex.StartsWith('#')) return false;

        string raw = hex.TrimStart('#');
        try
        {
            byte a = 255;
            int offset = 0;

            if (raw.Length == 8)
            {
                a = Convert.ToByte(raw[..2], 16);
                offset = 2;
            }

            if (raw.Length is 6 or 8)
            {
                byte r = Convert.ToByte(raw.Substring(offset, 2), 16);
                byte g = Convert.ToByte(raw.Substring(offset + 2, 2), 16);
                byte b = Convert.ToByte(raw.Substring(offset + 4, 2), 16);
                color = Windows.UI.Color.FromArgb(a, r, g, b);
                return true;
            }
        }
        catch { }

        return false;
    }

    private static void UpdateColorPreview(string hex, Microsoft.UI.Xaml.Shapes.Rectangle preview, TextBlock? hexLabel = null, ColorPicker? picker = null)
    {
        if (TryParseHexColor(hex, out var color))
        {
            preview.Fill = new SolidColorBrush(color);
            if (hexLabel != null)
            {
                hexLabel.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            }
            if (picker != null && picker.Color != color)
            {
                picker.Color = color;
            }
        }
    }

    private void TermFgPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_isColorUpdating) return;

        _isColorUpdating = true;
        try
        {
            TermFgBox.Text = $"#{args.NewColor.R:X2}{args.NewColor.G:X2}{args.NewColor.B:X2}";
            UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgHexLabel);
            UpdateTerminalPreview();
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
            UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgHexLabel);
            UpdateTerminalPreview();
            ColorSchemeBox.SelectedIndex = 5;
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private void BeginColorPick(TextBox sourceBox, Microsoft.UI.Xaml.Shapes.Rectangle preview, TextBlock hexLabel, ColorPicker picker)
    {
        _savedPickerHex = sourceBox.Text;
        _savedSchemeIndex = ColorSchemeBox.SelectedIndex;
        _colorPickerConfirmed = false;

        _isColorUpdating = true;
        try
        {
            UpdateColorPreview(sourceBox.Text, preview, hexLabel, picker);
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;

            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private static Windows.UI.Color HsvToColor(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);

        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;

        double r1, g1, b1;
        if (h < 60) { r1 = c; g1 = x; b1 = 0; }
        else if (h < 120) { r1 = x; g1 = c; b1 = 0; }
        else if (h < 180) { r1 = 0; g1 = c; b1 = x; }
        else if (h < 240) { r1 = 0; g1 = x; b1 = c; }
        else if (h < 300) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }

        byte r = (byte)Math.Round((r1 + m) * 255);
        byte g = (byte)Math.Round((g1 + m) * 255);
        byte b = (byte)Math.Round((b1 + m) * 255);
        return Windows.UI.Color.FromArgb(255, r, g, b);
    }

    private void EndColorPick(TextBox sourceBox, Microsoft.UI.Xaml.Shapes.Rectangle preview, TextBlock hexLabel, ColorPicker picker)
    {
        if (_colorPickerConfirmed) return;

        _isColorUpdating = true;
        try
        {
            sourceBox.Text = _savedPickerHex;
            ColorSchemeBox.SelectedIndex = _savedSchemeIndex;
            UpdateColorPreview(sourceBox.Text, preview, hexLabel, picker);
            UpdateTerminalPreview();
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private void TermFgFlyout_Opening(object sender, object e)
        => BeginColorPick(TermFgBox, TermFgPreview, TermFgHexLabel, TermFgPicker);

    private void TermFgFlyout_Opened(object sender, object e)
        => EnsureSpectrumAutoBrightness(TermFgPicker);

    private void TermFgFlyout_Closed(object sender, object e)
        => EndColorPick(TermFgBox, TermFgPreview, TermFgHexLabel, TermFgPicker);

    private void TermFgOk_Click(object sender, RoutedEventArgs e)
    {
        _colorPickerConfirmed = true;
        TermFgFlyout.Hide();
    }

    private void TermFgCancel_Click(object sender, RoutedEventArgs e)
    {
        _colorPickerConfirmed = false;
        TermFgFlyout.Hide();
    }

    private void TermBgFlyout_Opening(object sender, object e)
        => BeginColorPick(TermBgBox, TermBgPreview, TermBgHexLabel, TermBgPicker);

    private void TermBgFlyout_Opened(object sender, object e)
        => EnsureSpectrumAutoBrightness(TermBgPicker);

    private void TermBgFlyout_Closed(object sender, object e)
        => EndColorPick(TermBgBox, TermBgPreview, TermBgHexLabel, TermBgPicker);

    private void TermBgOk_Click(object sender, RoutedEventArgs e)
    {
        _colorPickerConfirmed = true;
        TermBgFlyout.Hide();
    }

    private void TermBgCancel_Click(object sender, RoutedEventArgs e)
    {
        _colorPickerConfirmed = false;
        TermBgFlyout.Hide();
    }

    private void EnsureSpectrumAutoBrightness(ColorPicker picker)
    {
        var spectrum = FindDescendant<Microsoft.UI.Xaml.Controls.Primitives.ColorSpectrum>(picker);
        if (spectrum == null || !_hookedSpectrums.Add(spectrum)) return;

        var brightnessSlider = FindDescendant<Slider>(picker);

        void LiftFromBlackAtPointer(PointerRoutedEventArgs e)
        {
            if (picker.Color.R != 0 || picker.Color.G != 0 || picker.Color.B != 0)
                return;

            var pos = e.GetCurrentPoint(spectrum).Position;
            double width = Math.Max(1.0, spectrum.ActualWidth);
            double height = Math.Max(1.0, spectrum.ActualHeight);

            double h = Math.Clamp(pos.X / width, 0.0, 1.0) * 360.0;
            double s = 1.0 - Math.Clamp(pos.Y / height, 0.0, 1.0);

            if (brightnessSlider != null && brightnessSlider.Value <= 0)
                brightnessSlider.Value = 100;

            picker.Color = HsvToColor(h, s, 1.0);
        }

        spectrum.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler((_, e) => LiftFromBlackAtPointer(e)),
            handledEventsToo: true);

        spectrum.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler((_, e) =>
            {
                if (e.Pointer.IsInContact) LiftFromBlackAtPointer(e);
            }),
            handledEventsToo: true);
    }

    private void TermFont_Changed(object sender, SelectionChangedEventArgs e)
        => UpdateTerminalPreview();

    private void TermFont_LostFocus(object sender, RoutedEventArgs e)
        => UpdateTerminalPreview();

    private void UpdateTerminalPreview()
    {
        if (TermPreviewBorder == null || TermPreviewText == null) return;

        if (TryParseHexColor(TermBgBox.Text, out var bgColor))
            TermPreviewBorder.Background = new SolidColorBrush(bgColor);

        if (TryParseHexColor(TermFgBox.Text, out var fgColor))
            TermPreviewText.Foreground = new SolidColorBrush(fgColor);

        string fontName = GetComboValue(TermFontBox, "Consolas").Trim();
        if (!string.IsNullOrWhiteSpace(fontName))
        {
            try { TermPreviewText.FontFamily = new FontFamily(fontName); }
            catch { TermPreviewText.FontFamily = new FontFamily("Consolas"); }
        }

        string rawSize = GetComboValue(TermFontSizeBox, "16").Trim();
        if (double.TryParse(rawSize, NumberStyles.Float, CultureInfo.InvariantCulture, out double size) && size is >= 6 and <= 72)
        {
            TermPreviewText.FontSize = size;
        }
    }

    private void ResetAppearance_Click(object sender, RoutedEventArgs e)
    {
        var localSettings = new Services.UnpackagedSettings();

        _isColorUpdating = true;
        try
        {
            int paletteIdx = int.TryParse(localSettings.Values["GlobalDefaultPalette"]?.ToString(), out int pIdx) ? pIdx : 0;
            PaletteBox.SelectedIndex = Math.Clamp(paletteIdx, 0, PaletteBox.Items.Count - 1);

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

            double scrollback = double.TryParse(localSettings.Values["GlobalDefaultScrollback"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sb) ? sb : 10000.0;
            TermScrollbackBox.Value = double.IsNaN(scrollback) ? 10000.0 : Math.Clamp(scrollback, 100, 1_000_000);

            string? globalLog = localSettings.Values["GlobalDefaultLogPath"] as string;
            if (!string.IsNullOrWhiteSpace(globalLog))
            {
                LogPathTextBox.Text = globalLog;
            }

            SyncSchemeDropdown(TermFgBox.Text, TermBgBox.Text);
            UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgHexLabel, TermFgPicker);
            UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgHexLabel, TermBgPicker);
            UpdateTerminalPreview();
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

    private void PortForwardList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdatePortForwardButtonsState();

    private void PortForwardList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (PortForwardList.SelectedItem is PortForwardRule)
            PortForward_Edit_Click(sender, new RoutedEventArgs());
    }

    private void UpdatePortForwardButtonsState()
    {
        bool hasSelection = PortForwardList.SelectedItem is PortForwardRule;
        BtnEditPortForward.IsEnabled = hasSelection;
        BtnDeletePortForward.IsEnabled = hasSelection;
    }

    private async void PortForward_Add_Click(object sender, RoutedEventArgs e)
    {
        var newRule = new PortForwardRule { Name = "", Type = "Local", SourcePort = 8080, DestinationHost = "localhost", DestinationPort = 80 };
        if (await ShowPortForwardEditorAsync("Add Port Forwarding Rule", newRule))
        {
            PortForwardRules.Add(newRule);
            PortForwardList.SelectedItem = newRule;
            UpdatePortForwardButtonsState();
        }
    }

    private async void PortForward_Edit_Click(object sender, RoutedEventArgs e)
    {
        if (PortForwardList.SelectedItem is not PortForwardRule selectedRule)
        {
            await ShowAlertAsync("Selection", "Please select a rule to edit.");
            return;
        }

        var editedRule = new PortForwardRule
        {
            Name = selectedRule.Name,
            Type = selectedRule.Type,
            SourcePort = selectedRule.SourcePort,
            DestinationHost = selectedRule.DestinationHost,
            DestinationPort = selectedRule.DestinationPort
        };

        if (await ShowPortForwardEditorAsync("Edit Port Forwarding Rule", editedRule))
        {
            int idx = PortForwardRules.IndexOf(selectedRule);
            if (idx >= 0)
            {
                PortForwardRules[idx] = editedRule;
                PortForwardList.SelectedIndex = idx;
                UpdatePortForwardButtonsState();
            }
        }
    }

    private void PortForward_Delete_Click(object sender, RoutedEventArgs e)
    {
        if (PortForwardList.SelectedItem is PortForwardRule rule)
        {
            PortForwardRules.Remove(rule);
            UpdatePortForwardButtonsState();
        }
    }

    private async Task<bool> ShowPortForwardEditorAsync(string title, PortForwardRule rule)
    {
        var nameBox = new TextBox
        {
            Text = rule.Name,
            Header = "Rule Name",
            PlaceholderText = "e.g. Web Tunnel"
        };
        var typeBox = new ComboBox
        {
            Header = "Type",
            ItemsSource = new[] { "Local", "Remote", "Dynamic" },
            SelectedItem = string.IsNullOrWhiteSpace(rule.Type) ? "Local" : rule.Type,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var sourcePortBox = new TextBox
        {
            Text = rule.SourcePort > 0 ? rule.SourcePort.ToString() : "",
            Header = "Source Port",
            PlaceholderText = "1 - 65535"
        };
        var destHostBox = new TextBox
        {
            Text = rule.DestinationHost,
            Header = "Destination Host",
            PlaceholderText = "localhost"
        };
        var destPortBox = new TextBox
        {
            Text = rule.DestinationPort > 0 ? rule.DestinationPort.ToString() : "",
            Header = "Destination Port",
            PlaceholderText = "1 - 65535"
        };

        void UpdateDestinationFieldsState()
        {
            bool isDynamic = (typeBox.SelectedItem?.ToString() ?? "Local") == "Dynamic";
            destHostBox.IsEnabled = !isDynamic;
            destPortBox.IsEnabled = !isDynamic;
            destHostBox.PlaceholderText = isDynamic ? "Not used for Dynamic (SOCKS)" : "localhost";
            destPortBox.PlaceholderText = isDynamic ? "Not used" : "1 - 65535";
        }

        typeBox.SelectionChanged += (_, _) => UpdateDestinationFieldsState();
        UpdateDestinationFieldsState();

        var contentPanel = new StackPanel
        {
            Spacing = 12,
            Width = 320,
            Children = { nameBox, typeBox, sourcePortBox, destHostBox, destPortBox }
        };

        int parsedSourcePort = 0;
        int parsedDestPort = 0;

        bool confirmed = await ShowEditorDialogAsync(title, contentPanel, reportError =>
        {
            if (!int.TryParse(sourcePortBox.Text.Trim(), out parsedSourcePort) || parsedSourcePort is < 1 or > 65535)
            {
                reportError("Source port must be a number between 1 and 65535.", sourcePortBox);
                return false;
            }

            bool isDynamic = (typeBox.SelectedItem?.ToString() ?? "Local") == "Dynamic";
            if (!isDynamic)
            {
                if (string.IsNullOrWhiteSpace(destHostBox.Text))
                {
                    reportError("Please enter a destination host or IP address.", destHostBox);
                    return false;
                }

                if (!int.TryParse(destPortBox.Text.Trim(), out parsedDestPort) || parsedDestPort is < 1 or > 65535)
                {
                    reportError("Destination port must be a number between 1 and 65535.", destPortBox);
                    return false;
                }
            }

            return true;
        }, initialFocus: nameBox);

        if (confirmed)
        {
            string selectedType = typeBox.SelectedItem?.ToString() ?? "Local";
            bool isDynamic = selectedType == "Dynamic";

            rule.Name = nameBox.Text.Trim();
            rule.Type = selectedType;
            rule.SourcePort = parsedSourcePort;
            rule.DestinationHost = isDynamic ? "" : destHostBox.Text.Trim();
            rule.DestinationPort = isDynamic ? 0 : parsedDestPort;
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
                RequestedTheme = (this.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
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

    private void JumpHostsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateJumpHostButtonsState();

    private void JumpHostsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (JumpHostsList.SelectedItem is JumpHost)
            BtnEditJumpHost_Click(sender, new RoutedEventArgs());
    }

    private void UpdateJumpHostButtonsState()
    {
        int idx = JumpHostsList.SelectedIndex;
        bool hasSelection = idx >= 0 && idx < _jumpHosts.Count;
        BtnEditJumpHost.IsEnabled = hasSelection;
        BtnDeleteJumpHost.IsEnabled = hasSelection;
        BtnMoveJumpHostUp.IsEnabled = hasSelection && idx > 0;
        BtnMoveJumpHostDown.IsEnabled = hasSelection && idx < _jumpHosts.Count - 1;
    }

    private async void BtnAddJumpHost_Click(object sender, RoutedEventArgs e)
    {
        var newHost = new JumpHost { Port = 22 };
        if (await ShowJumpHostDialogAsync("Add Jump Host", newHost))
        {
            _jumpHosts.Add(newHost);
            JumpHostsList.SelectedItem = newHost;
            UpdateJumpHostButtonsState();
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
            if (idx >= 0)
            {
                _jumpHosts[idx] = editHost;
                JumpHostsList.SelectedIndex = idx;
                UpdateJumpHostButtonsState();
            }
        }
    }

    private void BtnDeleteJumpHost_Click(object sender, RoutedEventArgs e)
    {
        if (JumpHostsList.SelectedItem is JumpHost host)
        {
            _jumpHosts.Remove(host);
            UpdateJumpHostButtonsState();
        }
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
            UpdateJumpHostButtonsState();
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
            UpdateJumpHostButtonsState();
        }
    }

    private async Task<bool> ShowJumpHostDialogAsync(string title, JumpHost host)
    {
        var hostBox = new TextBox { Text = host.Host, PlaceholderText = "bastion.example.com", Width = 250 };
        var portBox = new NumberBox { Value = host.Port > 0 ? host.Port : 22, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 150 };
        var userBox = new TextBox { Text = host.User, PlaceholderText = "Username", Width = 250 };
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

        bool confirmed = await ShowEditorDialogAsync(title, grid, reportError =>
        {
            if (string.IsNullOrWhiteSpace(hostBox.Text))
            {
                reportError("Please enter a jump host address.", hostBox);
                return false;
            }

            if (double.IsNaN(portBox.Value) || portBox.Value is < 1 or > 65535)
            {
                reportError("Port must be between 1 and 65535.", portBox);
                return false;
            }

            return true;
        }, initialFocus: hostBox);

        if (confirmed)
        {
            host.Host = hostBox.Text.Trim();
            host.Port = Math.Clamp((int)portBox.Value, 1, 65535);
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