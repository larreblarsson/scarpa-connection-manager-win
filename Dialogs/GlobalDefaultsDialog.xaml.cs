using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.Storage.Pickers;

namespace scarpa_connection_manager_win.Dialogs;

public sealed partial class GlobalDefaultsDialog : Window
{
    private readonly Services.UnpackagedSettings _localSettings = new();

    public GlobalDefaultsDialog()
    {
        this.InitializeComponent();
        this.Title = "Global Default Settings";
        this.SystemBackdrop = new MicaBackdrop();

        // Center the window on the active monitor's work area
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

        string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets\\scarpa_icon.ico");
        if (System.IO.File.Exists(iconPath))
            appWindow.SetIcon(iconPath);

        int desiredWidth = 560;
        int desiredHeight = 760;

        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
        if (displayArea != null)
        {
            var workArea = displayArea.WorkArea;
            int windowWidth = Math.Min(desiredWidth, Math.Max(480, workArea.Width - 40));
            int windowHeight = Math.Min(desiredHeight, Math.Max(540, workArea.Height - 40));
            int x = workArea.X + Math.Max(0, (workArea.Width - windowWidth) / 2);
            int y = workArea.Y + Math.Max(0, (workArea.Height - windowHeight) / 2);
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, windowWidth, windowHeight));
        }
        else
        {
            appWindow.Resize(new Windows.Graphics.SizeInt32(desiredWidth, desiredHeight));
        }

        LoadSettings();
    }

    private void LoadSettings()
    {
        int paletteIdx = Convert.ToInt32(_localSettings.Values["GlobalDefaultPalette"] ?? 0);
        int schemeIdx = Convert.ToInt32(_localSettings.Values["GlobalDefaultScheme"] ?? 0);
        string fg = _localSettings.Values["GlobalDefaultFg"] as string ?? "#000000";
        string bg = _localSettings.Values["GlobalDefaultBg"] as string ?? "#FFFFDD";
        string globalFont = _localSettings.Values["GlobalDefaultFont"] as string ?? "Cascadia Mono 16";
        double scrollback = Convert.ToDouble(_localSettings.Values["GlobalDefaultScrollback"] ?? 10000.0);

        AppearanceEditor.LoadState(
            paletteName: null,
            fgHex: fg,
            bgHex: bg,
            fontString: globalFont,
            scrollback: scrollback,
            explicitPaletteIndex: paletteIdx,
            explicitSchemeIndex: schemeIdx);

        LogPathBox.Text = _localSettings.Values["GlobalDefaultLogPath"] as string ?? "";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _localSettings.Values["GlobalDefaultPalette"] = AppearanceEditor.PaletteIndex;
        _localSettings.Values["GlobalDefaultScheme"] = AppearanceEditor.SchemeIndex;
        _localSettings.Values["GlobalDefaultFg"] = AppearanceEditor.ForegroundHex;
        _localSettings.Values["GlobalDefaultBg"] = AppearanceEditor.BackgroundHex;
        _localSettings.Values["GlobalDefaultFont"] = AppearanceEditor.FontString;
        _localSettings.Values["GlobalDefaultScrollback"] = (double)AppearanceEditor.ScrollbackLines;
        _localSettings.Values["GlobalDefaultLogPath"] = LogPathBox.Text.Trim();

        this.Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        this.Close();
    }

    private async void BrowseLogPath_Click(object sender, RoutedEventArgs e)
    {
        var folderPicker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        folderPicker.FileTypeFilter.Add("*");

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, hwnd);

        var folder = await folderPicker.PickSingleFolderAsync();
        if (folder != null) LogPathBox.Text = folder.Path;
    }
}