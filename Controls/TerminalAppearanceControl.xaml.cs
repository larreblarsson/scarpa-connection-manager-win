using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace scarpa_connection_manager_win.Controls;

public sealed partial class TerminalAppearanceControl : UserControl
{
    // Single source of truth for all 16-color ANSI palettes across the app
    public static readonly IReadOnlyDictionary<string, string[]> Palettes =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            // Order: 0=Black, 1=Red, 2=Green, 3=Yellow, 4=Blue, 5=Magenta, 6=Cyan, 7=White,
            //        8=BrightBlack, 9=BrightRed, 10=BrightGreen, 11=BrightYellow, 12=BrightBlue, 13=BrightMagenta, 14=BrightCyan, 15=BrightWhite
            ["None"] = new[]
            {
                "#2e3436", "#cc0000", "#4e9a06", "#c4a000", "#3465a4", "#75507b", "#06989a", "#d3d7cf",
                "#555753", "#ef2929", "#8ae234", "#fce94f", "#729fcf", "#ad7fa8", "#34e2e2", "#eeeeec"
            },
            ["Tango"] = new[]
            {
                "#2e3436", "#cc0000", "#4e9a06", "#c4a000", "#3465a4", "#75507b", "#06989a", "#d3d7cf",
                "#555753", "#ef2929", "#8ae234", "#fce94f", "#729fcf", "#ad7fa8", "#34e2e2", "#eeeeec"
            },
            ["XTerm"] = new[]
            {
                "#000000", "#cd0000", "#00cd00", "#cdcd00", "#0000ee", "#cd00cd", "#00cdcd", "#e5e5e5",
                "#7f7f7f", "#ff0000", "#00ff00", "#ffff00", "#5c5cff", "#ff00ff", "#00ffff", "#ffffff"
            },
            ["Rxvt"] = new[]
            {
                "#000000", "#cd0000", "#00cd00", "#cdcd00", "#0000cd", "#cd00cd", "#00cdcd", "#faebd7",
                "#404040", "#ff0000", "#00ff00", "#ffff00", "#0000ff", "#ff00ff", "#00ffff", "#ffffff"
            },
            ["Linux Console"] = new[]
            {
                "#000000", "#aa0000", "#00aa00", "#aa5500", "#0000aa", "#aa00aa", "#00aaaa", "#aaaaaa",
                "#555555", "#ff5555", "#55ff55", "#ffff55", "#5555ff", "#ff55ff", "#55ffff", "#ffffff"
            },
            ["Campbell"] = new[]
            {
                "#0c0c0c", "#c50f1f", "#13a10e", "#c19c00", "#0037da", "#881798", "#3a96dd", "#cccccc",
                "#767676", "#e74856", "#16c60c", "#f9f1a5", "#3b78ff", "#b4009e", "#61d6d6", "#f2f2f2"
            },
            ["PuTTY"] = new[]
            {
                "#000000", "#bb0000", "#00bb00", "#bbbb00", "#0000bb", "#bb00bb", "#00bbbb", "#bbbbbb",
                "#555555", "#ff5555", "#55ff55", "#ffff55", "#5555ff", "#ff55ff", "#55ffff", "#ffffff"
            },
            ["Solarized"] = new[]
            {
                "#073642", "#dc322f", "#859900", "#b58900", "#268bd2", "#d33682", "#2aa198", "#eee8d5",
                "#002b36", "#cb4b16", "#586e75", "#657b83", "#839496", "#6c71c4", "#93a1a1", "#fdf6e3"
            },
            ["Dracula"] = new[]
            {
                "#21222c", "#ff5555", "#50fa7b", "#f1fa8c", "#bd93f9", "#ff79c6", "#8be9fd", "#f8f8f2",
                "#6272a4", "#ff6e6e", "#69ff94", "#ffffa5", "#d6acff", "#ff92df", "#a4ffff", "#ffffff"
            },
            ["Nord"] = new[]
            {
                "#3b4252", "#bf616a", "#a3be8c", "#ebcb8b", "#81a1c1", "#b48ead", "#88c0d0", "#e5e9f0",
                "#4c566a", "#bf616a", "#a3be8c", "#ebcb8b", "#81a1c1", "#b48ead", "#8fbcbb", "#eceff4"
            },
            ["Gruvbox"] = new[]
            {
                "#282828", "#cc241d", "#98971a", "#d79921", "#458588", "#b16286", "#689d6a", "#a89984",
                "#928374", "#fb4934", "#b8bb26", "#fabd2f", "#83a598", "#d3869b", "#8ec07c", "#ebdbb2"
            },
            ["Monokai"] = new[]
            {
                "#272822", "#f92672", "#a6e22e", "#f4bf75", "#66d9ef", "#ae81ff", "#a1efe4", "#f8f8f2",
                "#75715e", "#f92672", "#a6e22e", "#f4bf75", "#66d9ef", "#ae81ff", "#a1efe4", "#f9f8f5"
            },
            ["One Dark"] = new[]
            {
                "#282c34", "#e06c75", "#98c379", "#e5c07b", "#61afef", "#c678dd", "#56b6c2", "#abb2bf",
                "#5c6370", "#e06c75", "#98c379", "#e5c07b", "#61afef", "#c678dd", "#56b6c2", "#ffffff"
            }
        };

    private bool _isColorUpdating;
    private string _savedPickerHex = "";
    private int _savedSchemeIndex;
    private bool _colorPickerConfirmed;
    private readonly HashSet<Microsoft.UI.Xaml.Controls.Primitives.ColorSpectrum> _hookedSpectrums = new();

    public event RoutedEventHandler? ResetClicked;

    public bool ShowResetButton
    {
        get => ResetButton.Visibility == Visibility.Visible;
        set
        {
            var vis = value ? Visibility.Visible : Visibility.Collapsed;
            ResetLabel.Visibility = vis;
            ResetButton.Visibility = vis;
        }
    }

    public string PaletteName => (PaletteBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "None";
    public int PaletteIndex => Math.Max(0, PaletteBox.SelectedIndex);
    public int SchemeIndex => Math.Max(0, ColorSchemeBox.SelectedIndex);
    public string ForegroundHex => string.IsNullOrWhiteSpace(TermFgBox.Text) ? "#000000" : TermFgBox.Text.Trim();
    public string BackgroundHex => string.IsNullOrWhiteSpace(TermBgBox.Text) ? "#FFFFDD" : TermBgBox.Text.Trim();

    public string FontString
    {
        get
        {
            string finalFont = GetComboValue(TermFontBox, "Consolas").Trim();
            if (string.IsNullOrWhiteSpace(finalFont)) finalFont = "Consolas";

            string rawSize = GetComboValue(TermFontSizeBox, "16").Trim();
            double validSize = double.TryParse(rawSize, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed >= 6 && parsed <= 144
                ? parsed
                : 16;

            return $"{finalFont} {validSize.ToString(CultureInfo.InvariantCulture)}";
        }
    }

    public int ScrollbackLines =>
        double.IsNaN(TermScrollbackBox.Value) ? 10000 : Math.Clamp((int)TermScrollbackBox.Value, 100, 1_000_000);

    public TerminalAppearanceControl()
    {
        this.InitializeComponent();
        TermFontBox.ItemsSource = GetSystemFontFamilies();
    }

    public void LoadState(
        string? paletteName,
        string? fgHex,
        string? bgHex,
        string? fontString,
        double scrollback,
        int? explicitPaletteIndex = null,
        int? explicitSchemeIndex = null)
    {
        _isColorUpdating = true;
        try
        {
            if (explicitPaletteIndex.HasValue)
            {
                PaletteBox.SelectedIndex = Math.Clamp(explicitPaletteIndex.Value, 0, PaletteBox.Items.Count - 1);
            }
            else
            {
                string target = string.IsNullOrWhiteSpace(paletteName) ? "None" : paletteName;
                PaletteBox.SelectedIndex = 0;
                foreach (ComboBoxItem item in PaletteBox.Items)
                {
                    if (string.Equals(item.Content?.ToString(), target, StringComparison.OrdinalIgnoreCase))
                    {
                        PaletteBox.SelectedItem = item;
                        break;
                    }
                }
            }

            string fontStr = string.IsNullOrWhiteSpace(fontString) ? "Consolas 16" : fontString;
            int lastSpace = fontStr.LastIndexOf(' ');
            string fontName = lastSpace > 0 ? fontStr[..lastSpace].Trim() : fontStr.Trim();
            double fontSize = 16;

            if (lastSpace > 0 &&
                double.TryParse(fontStr[(lastSpace + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSize) &&
                parsedSize >= 6 && parsedSize <= 144)
            {
                fontSize = parsedSize;
            }

            SetComboValue(TermFontBox, string.IsNullOrWhiteSpace(fontName) ? "Consolas" : fontName);
            SetComboValue(TermFontSizeBox, fontSize.ToString(CultureInfo.InvariantCulture));

            TermFgBox.Text = string.IsNullOrWhiteSpace(fgHex) ? "#000000" : fgHex;
            TermBgBox.Text = string.IsNullOrWhiteSpace(bgHex) ? "#FFFFDD" : bgHex;
            TermScrollbackBox.Value = double.IsNaN(scrollback) ? 10000 : Math.Clamp(scrollback, 100, 1_000_000);

            if (explicitSchemeIndex.HasValue)
            {
                ColorSchemeBox.SelectedIndex = Math.Clamp(explicitSchemeIndex.Value, 0, ColorSchemeBox.Items.Count - 1);
            }
            else
            {
                SyncSchemeDropdown(TermFgBox.Text, TermBgBox.Text);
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

    private void ResetButton_Click(object sender, RoutedEventArgs e)
        => ResetClicked?.Invoke(this, e);

    private void PaletteBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateTerminalPreview();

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

    public void UpdateTerminalPreview()
    {
        if (TermPreviewBorder == null || TermPreviewText == null) return;

        if (TryParseHexColor(TermBgBox.Text, out var bgColor))
            TermPreviewBorder.Background = new SolidColorBrush(bgColor);

        SolidColorBrush fgBrush = TryParseHexColor(TermFgBox.Text, out var fgColor)
            ? new SolidColorBrush(fgColor)
            : new SolidColorBrush(Microsoft.UI.Colors.LightGray);

        TermPreviewText.Foreground = fgBrush;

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

        if (!Palettes.TryGetValue(PaletteName, out var hexColors))
            hexColors = Palettes["None"];

        var brushes = new SolidColorBrush[16];
        for (int i = 0; i < 16; i++)
        {
            brushes[i] = TryParseHexColor(hexColors[i], out var c)
                ? new SolidColorBrush(c)
                : fgBrush;
        }

        void AddRun(string text, Brush brush) =>
            TermPreviewText.Inlines.Add(new Run { Text = text, Foreground = brush });

        TermPreviewText.Inlines.Clear();

        // Line 1: Shell prompt with Bright Green user@host, Bright Blue path, Cyan target
        AddRun("user@server", brushes[10]);
        AddRun(":", fgBrush);
        AddRun("~", brushes[12]);
        AddRun("$ ssh -p 22 ", fgBrush);
        AddRun("gateway.internal\n", brushes[6]);

        // Line 2: Status tokens demonstrating Green, Yellow, and Red
        AddRun("[OK]", brushes[2]);
        AddRun(" Connected  ", fgBrush);
        AddRun("[WARN]", brushes[3]);
        AddRun(" Latency 42ms  ", fgBrush);
        AddRun("[ERR]", brushes[1]);
        AddRun(" 0 lost\n", fgBrush);

        // Line 3: 16-color ANSI palette swatch strip (0-7 Normal, 8-15 Bright)
        AddRun("ANSI: ", fgBrush);
        for (int i = 0; i < 8; i++)
            AddRun("\u2588\u2588", brushes[i]);
        AddRun(" ", fgBrush);
        for (int i = 8; i < 16; i++)
            AddRun("\u2588\u2588", brushes[i]);
    }

    private void SyncSchemeDropdown(string fg, string bg)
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

    #region Windows System Font Enumeration (DirectWrite)

    public static List<string> GetSystemFontFamilies()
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

                    if (!names.FindLocaleName(userLocale, out uint nameIndex, out bool exists) || !exists)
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
}