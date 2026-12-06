using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Globalization;
using Windows.Storage.Pickers;

namespace scarpa_connection_manager_win.Dialogs;

public sealed partial class GlobalDefaultsDialog : Window
{
    private bool _isColorUpdating = false;
    private readonly Services.UnpackagedSettings _localSettings = new();

    public GlobalDefaultsDialog()
    {
        this.InitializeComponent();
        this.Title = "Global Default Settings";
        this.SystemBackdrop = new MicaBackdrop();

        DefaultFontBox.ItemsSource = ServerDialog.GetSystemFontFamilies();

        // Center the window on the active monitor's work area
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

        string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets\\scarpa_icon.ico");
        if (System.IO.File.Exists(iconPath))
            appWindow.SetIcon(iconPath);

        int windowWidth = 500;
        int windowHeight = 650;

        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
        if (displayArea != null)
        {
            var workArea = displayArea.WorkArea;
            int x = workArea.X + Math.Max(0, (workArea.Width - windowWidth) / 2);
            int y = workArea.Y + Math.Max(0, (workArea.Height - windowHeight) / 2);
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, windowWidth, windowHeight));
        }
        else
        {
            appWindow.Resize(new Windows.Graphics.SizeInt32(windowWidth, windowHeight));
        }

        LoadSettings();
    }

    private void LoadSettings()
    {
        _isColorUpdating = true;
        try
        {
            int paletteIdx = Convert.ToInt32(_localSettings.Values["GlobalDefaultPalette"] ?? 0);
            PaletteBox.SelectedIndex = Math.Clamp(paletteIdx, 0, PaletteBox.Items.Count - 1);

            int schemeIdx = Convert.ToInt32(_localSettings.Values["GlobalDefaultScheme"] ?? 0);
            ColorSchemeBox.SelectedIndex = Math.Clamp(schemeIdx, 0, ColorSchemeBox.Items.Count - 1);

            TermFgBox.Text = _localSettings.Values["GlobalDefaultFg"] as string ?? "#000000";
            TermBgBox.Text = _localSettings.Values["GlobalDefaultBg"] as string ?? "#FFFFDD";

            // Parse the Global Font into Name and Size
            string globalFont = _localSettings.Values["GlobalDefaultFont"] as string ?? "Cascadia Mono 16";
            int lastSpace = globalFont.LastIndexOf(' ');
            string fontName = lastSpace > 0 ? globalFont[..lastSpace].Trim() : globalFont.Trim();
            double fontSize = 16;

            if (lastSpace > 0 &&
                double.TryParse(globalFont[(lastSpace + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSize) &&
                parsedSize >= 6 && parsedSize <= 144)
            {
                fontSize = parsedSize;
            }

            SetComboValue(DefaultFontBox, string.IsNullOrWhiteSpace(fontName) ? "Cascadia Mono" : fontName);
            SetComboValue(TermFontSizeBox, fontSize.ToString(CultureInfo.InvariantCulture));

            double scrollback = Convert.ToDouble(_localSettings.Values["GlobalDefaultScrollback"] ?? 10000.0);
            TermScrollbackBox.Value = double.IsNaN(scrollback) ? 10000.0 : Math.Clamp(scrollback, 100, 1_000_000);

            LogPathBox.Text = _localSettings.Values["GlobalDefaultLogPath"] as string ?? "";

            UpdateColorPreview(TermFgBox.Text, TermFgPreview, TermFgPicker);
            UpdateColorPreview(TermBgBox.Text, TermBgPreview, TermBgPicker);
        }
        finally
        {
            _isColorUpdating = false;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _localSettings.Values["GlobalDefaultPalette"] = Math.Max(0, PaletteBox.SelectedIndex);
        _localSettings.Values["GlobalDefaultScheme"] = Math.Max(0, ColorSchemeBox.SelectedIndex);
        _localSettings.Values["GlobalDefaultFg"] = string.IsNullOrWhiteSpace(TermFgBox.Text) ? "#000000" : TermFgBox.Text.Trim();
        _localSettings.Values["GlobalDefaultBg"] = string.IsNullOrWhiteSpace(TermBgBox.Text) ? "#FFFFDD" : TermBgBox.Text.Trim();

        string finalFont = GetComboValue(DefaultFontBox, "Cascadia Mono").Trim();
        if (string.IsNullOrWhiteSpace(finalFont)) finalFont = "Cascadia Mono";

        string rawSize = GetComboValue(TermFontSizeBox, "16").Trim();
        double parsedSize = double.TryParse(rawSize, NumberStyles.Float, CultureInfo.InvariantCulture, out double s) && s >= 6 && s <= 144
            ? s
            : 16;
        _localSettings.Values["GlobalDefaultFont"] = $"{finalFont} {parsedSize.ToString(CultureInfo.InvariantCulture)}";

        double scrollback = double.IsNaN(TermScrollbackBox.Value) ? 10000.0 : Math.Clamp(TermScrollbackBox.Value, 100, 1_000_000);
        _localSettings.Values["GlobalDefaultScrollback"] = scrollback;

        _localSettings.Values["GlobalDefaultLogPath"] = LogPathBox.Text.Trim();

        this.Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        this.Close();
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
        catch { /* Silently ignore malformed hex strings */ }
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

    private async void BrowseLogPath_Click(object sender, RoutedEventArgs e)
    {
        var folderPicker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        folderPicker.FileTypeFilter.Add("*");

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, hwnd);

        var folder = await folderPicker.PickSingleFolderAsync();
        if (folder != null) LogPathBox.Text = folder.Path;
    }

    // --- HELPER METHODS ---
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
}