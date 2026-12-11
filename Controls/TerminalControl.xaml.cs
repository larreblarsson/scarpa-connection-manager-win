using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Renci.SshNet;
using ScarpaConnectionManager.Models;
using ScarpaConnectionManager.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace scarpa_connection_manager_win.Controls;

public sealed partial class TerminalControl : UserControl
{
    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1B[\]P_^X][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[()*+#%][A-Za-z0-9]|\x1B[@-Z\\-_]",
        RegexOptions.Compiled);

    private static readonly FieldInfo? s_channelField =
        typeof(ShellStream).GetField("_channel", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? s_channelProperty =
        typeof(ShellStream).GetProperty("Channel", BindingFlags.NonPublic | BindingFlags.Instance);

    private SshClient? _sshClient;
    private bool _ownsSshClient = true;
    private ShellStream? _shellStream;
    private readonly IDisposable? _jumpTunnel;

    private readonly object _logLock = new();
    private StreamWriter? _logWriter;
    private bool _logTimestamps;
    private string _pendingActiveLogLine = "";

    private ServerConfig _config;
    private readonly CancellationTokenSource _sessionCts = new();
    private CancellationTokenSource _antiIdleCts = new();
    private volatile bool _isClosed;

    private uint _termCols = 80;
    private uint _termRows = 24;

    // Automation tracking
    private string? _currentExpect;
    private TaskCompletionSource<bool>? _expectTcs;
    private readonly StringBuilder _loginBuffer = new();
    private bool _isWindowActive = true;

    public TerminalControl(ServerConfig cfg, string? logPath, IDisposable? jumpTunnel = null)
    {
        this.InitializeComponent();
        _config = cfg;
        _jumpTunnel = jumpTunnel;

        if (cfg.LoggingEnabled && !string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

                bool append = cfg.LogMode != "overwrite";
                lock (_logLock)
                {
                    _logWriter = new StreamWriter(logPath, append, Encoding.UTF8) { AutoFlush = true };
                    _logTimestamps = cfg.LogTimestamps;

                    if (cfg.AppendDataToLog && !string.IsNullOrWhiteSpace(cfg.LogConnectString))
                    {
                        _logWriter.Write(ApplyLogSubstitutions(cfg.LogConnectString) + Environment.NewLine);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to initialize logger: {ex.Message}");
            }
        }

        _ = InitializeTerminalAsync(cfg);
    }

    private string ApplyLogSubstitutions(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var now = DateTime.Now;
        return input.Replace("%H", _config.Host ?? "").Replace("%S", _config.Name ?? "")
            .Replace("%Y", now.ToString("yyyy")).Replace("%M", now.ToString("MM"))
            .Replace("%D", now.ToString("dd")).Replace("%h", now.ToString("HH"))
            .Replace("%m", now.ToString("mm")).Replace("%s", now.ToString("ss"))
            .Replace("\\n", Environment.NewLine).Replace("\\r", "\r").Replace("\\t", "\t");
    }

    private string FormatAndRedactLogLine(string line)
    {
        string safeLine = Regex.Replace(line, @"(?i)(password|passphrase)(.*?:\s*)(.*)", "$1$2[REDACTED]");

        var sb = new StringBuilder();
        if (_logTimestamps)
            sb.Append($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ");

        if (_config.AppendDataToLog && !string.IsNullOrEmpty(_config.LogEachLineString))
            sb.Append(ApplyLogSubstitutions(_config.LogEachLineString));

        sb.Append(safeLine);
        return sb.ToString();
    }

    private void WriteLoggedLines(IEnumerable<string> lines, string activeLine)
    {
        lock (_logLock)
        {
            if (_logWriter == null) return;
            try
            {
                foreach (string line in lines)
                {
                    _logWriter.WriteLine(FormatAndRedactLogLine(line));
                }
                _pendingActiveLogLine = activeLine;
            }
            catch { }
        }
    }

    private async Task InitializeTerminalAsync(ServerConfig cfg)
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string cacheFolder = Path.Combine(appData, "ScarpaConnectionManager", "WebView2Cache");
            Directory.CreateDirectory(cacheFolder);

            var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, cacheFolder, null);
            await TerminalView.EnsureCoreWebView2Async(env);

            if (_isClosed || TerminalView.CoreWebView2 == null)
                return;

            TerminalView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "terminal.local",
                AppDomain.CurrentDomain.BaseDirectory,
                CoreWebView2HostResourceAccessKind.Allow);

            // --- SECURITY LOCKDOWN START ---
            TerminalView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            TerminalView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            TerminalView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            TerminalView.CoreWebView2.Settings.IsStatusBarEnabled = false;

            TerminalView.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://terminal.local/", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                }
            };
            // --- SECURITY LOCKDOWN END ---

            TerminalView.WebMessageReceived += async (sender, e) =>
            {
                if (_isClosed) return;

                string input = e.TryGetWebMessageAsString();
                if (string.IsNullOrEmpty(input)) return;

                // 1. Intercept Native Context Menu Request
                if (input.StartsWith("{\"type\":\"contextmenu\"", StringComparison.Ordinal))
                {
                    try
                    {
                        using var jsonDoc = System.Text.Json.JsonDocument.Parse(input);
                        double x = jsonDoc.RootElement.GetProperty("x").GetDouble();
                        double y = jsonDoc.RootElement.GetProperty("y").GetDouble();
                        bool hasSelection = jsonDoc.RootElement.GetProperty("hasSelection").GetBoolean();

                        var flyout = new MenuFlyout();

                        var copyItem = new MenuFlyoutItem
                        {
                            Text = "Copy",
                            Icon = new SymbolIcon(Symbol.Copy),
                            IsEnabled = hasSelection
                        };
                        copyItem.Click += (s, args) =>
                        {
                            if (!_isClosed && TerminalView.CoreWebView2 != null)
                                _ = TerminalView.CoreWebView2.ExecuteScriptAsync("window.doCopy();");
                        };

                        var pasteItem = new MenuFlyoutItem
                        {
                            Text = "Paste",
                            Icon = new SymbolIcon(Symbol.Paste)
                        };
                        pasteItem.Click += async (_, _) => await HandlePasteAsync();

                        flyout.Items.Add(copyItem);
                        flyout.Items.Add(pasteItem);

                        flyout.ShowAt(TerminalView, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                        {
                            Position = new Windows.Foundation.Point(x, y)
                        });
                    }
                    catch (Exception ex) { Debug.WriteLine($"Context menu failed: {ex.Message}"); }
                    return;
                }

                // 2a. Intercept Copy command
                if (input.StartsWith("{\"type\":\"copy\"", StringComparison.Ordinal))
                {
                    try
                    {
                        using var jsonDoc = System.Text.Json.JsonDocument.Parse(input);
                        string text = jsonDoc.RootElement.GetProperty("text").GetString() ?? "";
                        var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        dataPackage.SetText(text);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
                    }
                    catch (Exception ex) { Debug.WriteLine($"Copy failed: {ex.Message}"); }
                    return;
                }

                // 2b. Intercept finalized rendered terminal lines for logging
                if (input.StartsWith("{\"type\":\"log_lines\"", StringComparison.Ordinal))
                {
                    try
                    {
                        using var jsonDoc = System.Text.Json.JsonDocument.Parse(input);
                        var lines = new List<string>();
                        foreach (var item in jsonDoc.RootElement.GetProperty("lines").EnumerateArray())
                        {
                            lines.Add(item.GetString() ?? "");
                        }
                        string activeLine = jsonDoc.RootElement.GetProperty("activeLine").GetString() ?? "";
                        WriteLoggedLines(lines, activeLine);
                    }
                    catch (Exception ex) { Debug.WriteLine($"Log sync failed: {ex.Message}"); }
                    return;
                }

                if (input.StartsWith("{\"type\":\"paste\"", StringComparison.Ordinal))
                {
                    await HandlePasteAsync();
                    return;
                }

                // 3. Intercept terminal resize messages
                if (input.StartsWith("{\"type\":\"resize\"", StringComparison.Ordinal))
                {
                    try
                    {
                        using var jsonDoc = System.Text.Json.JsonDocument.Parse(input);
                        _termCols = jsonDoc.RootElement.GetProperty("cols").GetUInt32();
                        _termRows = jsonDoc.RootElement.GetProperty("rows").GetUInt32();

                        if (_shellStream != null)
                        {
                            object? channel = s_channelField != null
                                ? s_channelField.GetValue(_shellStream)
                                : s_channelProperty?.GetValue(_shellStream);

                            if (channel != null)
                            {
                                var method = channel.GetType().GetMethod(
                                    "SendWindowChangeRequest",
                                    BindingFlags.Public | BindingFlags.Instance);
                                method?.Invoke(channel, new object[] { _termCols, _termRows, (uint)0, (uint)0 });
                            }
                        }
                    }
                    catch (Exception ex) { Debug.WriteLine($"Failed to resize terminal: {ex.Message}"); }
                    return;
                }

                // 4. Handle normal terminal input (keystrokes)
                if (_shellStream != null && _shellStream.CanWrite)
                {
                    try
                    {
                        var bytes = Encoding.UTF8.GetBytes(input);
                        _shellStream.Write(bytes, 0, bytes.Length);
                        _shellStream.Flush();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Terminal write failed: {ex.Message}");
                    }
                }
            };

            TerminalView.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess && !_isClosed)
                {
                    StartSshSession(cfg);
                }
            };

            TerminalView.CoreWebView2.Navigate("https://terminal.local/terminal.html");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 initialization failed: {ex.Message}");
        }
    }

    private static bool IsLightColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;

        hex = hex.TrimStart('#');

        if (hex.Length == 3)
            hex = new string(new[] { hex[0], hex[0], hex[1], hex[1], hex[2], hex[2] });

        if (hex.Length >= 6)
        {
            try
            {
                int r = Convert.ToInt32(hex.Substring(0, 2), 16);
                int g = Convert.ToInt32(hex.Substring(2, 2), 16);
                int b = Convert.ToInt32(hex.Substring(4, 2), 16);

                double brightness = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                return brightness > 0.5;
            }
            catch { return false; }
        }
        return false;
    }

    private static string BuildXtermAnsiColors(string palette)
    {
        if (string.Equals(palette, "None", StringComparison.OrdinalIgnoreCase) ||
            !TerminalAppearanceControl.Palettes.TryGetValue(palette, out var c) ||
            c.Length < 16)
        {
            return "";
        }

        return $"black: '{c[0]}', red: '{c[1]}', green: '{c[2]}', yellow: '{c[3]}', blue: '{c[4]}', magenta: '{c[5]}', cyan: '{c[6]}', white: '{c[7]}', " +
               $"brightBlack: '{c[8]}', brightRed: '{c[9]}', brightGreen: '{c[10]}', brightYellow: '{c[11]}', brightBlue: '{c[12]}', brightMagenta: '{c[13]}', brightCyan: '{c[14]}', brightWhite: '{c[15]}', ";
    }

    public async void SetWindowActiveState(bool isActive)
    {
        _isWindowActive = isActive;
        if (!_isClosed && TerminalView?.CoreWebView2 != null)
        {
            try
            {
                string op = isActive ? "add" : "remove";
                await TerminalView.CoreWebView2.ExecuteScriptAsync(
                    $"document.body?.classList.{op}('window-active');");
            }
            catch { }
        }
    }

    private static string BuildAppearanceScript(ServerConfig cfg, bool isInitialLoad, bool isWindowActive = true)
    {
        string fontName = "Consolas";
        int fontSize = 11;

        if (!string.IsNullOrWhiteSpace(cfg.TermFont))
        {
            int lastSpace = cfg.TermFont.LastIndexOf(' ');
            if (lastSpace > 0 && int.TryParse(cfg.TermFont.Substring(lastSpace + 1), out int parsedSize))
            {
                fontName = cfg.TermFont.Substring(0, lastSpace).Trim();
                fontSize = parsedSize;
            }
            else
            {
                fontName = cfg.TermFont;
            }
        }

        string fg = cfg.TermForeground ?? "#D0D0D0";
        string bg = cfg.TermBackground ?? "#101010";
        string palette = cfg.TermPalette ?? "None";
        int scrollback = cfg.TermScrollback > 0 ? cfg.TermScrollback : 10000;

        string ansiColors = BuildXtermAnsiColors(palette);

        bool isLight = IsLightColor(bg);
        string selectionBg = isLight
            ? "selectionBackground: 'rgba(0, 0, 0, 0.25)',"
            : "selectionBackground: 'rgba(255, 255, 255, 0.28)',";

        string thumbActive = isLight ? "rgba(0, 0, 0, 0.32)" : "rgba(255, 255, 255, 0.32)";
        string thumbHover = isLight ? "rgba(0, 0, 0, 0.52)" : "rgba(255, 255, 255, 0.52)";
        string thumbInactive = isLight ? "rgba(0, 0, 0, 0.18)" : "rgba(255, 255, 255, 0.20)";
        string colorScheme = isLight ? "light" : "dark";
        string activeClassJs = isWindowActive ? "true" : "false";

        string safeFontName = System.Text.Json.JsonSerializer.Serialize($"{fontName}, Consolas, monospace");
        string safeBg = System.Text.Json.JsonSerializer.Serialize(bg);
        string safeFg = System.Text.Json.JsonSerializer.Serialize(fg);

        string layoutAndScrollbarCss = $@"
        document.documentElement.style.colorScheme = '{colorScheme}';
        document.body.style.backgroundColor = {safeBg};
        document.body.style.margin = '0';
        document.body.style.padding = '0';
        document.body.classList.toggle('window-active', {activeClassJs});

        if (term.element) {{
            if (term.element.parentElement) {{
                term.element.parentElement.style.padding = '0';
                term.element.parentElement.style.margin = '0';
            }}
            term.element.style.boxSizing = 'border-box';
            term.element.style.padding = '4px 0 4px 6px';
        }}

        let sbStyle = document.getElementById('scarpa-scrollbar-style');
        if (!sbStyle) {{
            sbStyle = document.createElement('style');
            sbStyle.id = 'scarpa-scrollbar-style';
            document.head.appendChild(sbStyle);
        }}
        sbStyle.textContent = `
            .xterm-viewport::-webkit-scrollbar {{
                width: 10px;
                background: transparent;
            }}
            .xterm-viewport::-webkit-scrollbar-track {{
                background: transparent;
            }}
            .xterm-viewport::-webkit-scrollbar-button {{
                display: none;
                width: 0;
                height: 0;
            }}
            .xterm-viewport::-webkit-scrollbar-thumb {{
                background-color: {thumbInactive};
                background-clip: content-box;
                border-radius: 999px;
                border-top: 2px solid transparent;
                border-bottom: 2px solid transparent;
                border-left: 6px solid transparent;
                border-right: 1px solid transparent;
            }}
            body.window-active .xterm-viewport::-webkit-scrollbar-thumb {{
                background-color: {thumbActive};
                border-top: 2px solid transparent;
                border-bottom: 2px solid transparent;
                border-left: 2px solid transparent;
                border-right: 2px solid transparent;
            }}
            body.window-active .xterm-viewport::-webkit-scrollbar-thumb:hover {{
                background-color: {thumbHover};
                border-left: 1px solid transparent;
                border-right: 1px solid transparent;
            }}
        `;
    ";

        if (isInitialLoad)
        {
            return $@"
            term.options.fontFamily = {safeFontName};
            term.options.fontSize = {fontSize};
            term.options.scrollback = {scrollback};

            term.options.theme = {{
                {ansiColors}
                {selectionBg}
                background: {safeBg},
                foreground: {safeFg},
                cursor: {safeFg},
                cursorAccent: {safeBg}
            }};

            {layoutAndScrollbarCss}
            fitAddon.fit();

            if (!window._scarpaLogHooked) {{
                window._scarpaLogHooked = true;
                window._logNextRow = 0;
                window._lastSentActiveLine = '';

                term.onLineFeed(() => {{
                    if (term.buffer.active.baseY >= term.options.scrollback && window._logNextRow > 0) {{
                        window._logNextRow--;
                    }}
                }});

                term.onWriteParsed(() => {{
                    const buf = term.buffer.active;
                    const cursorAbsRow = buf.baseY + buf.cursorY;
                    const lines = [];

                    while (window._logNextRow < cursorAbsRow) {{
                        const line = buf.getLine(window._logNextRow);
                        lines.push(line ? line.translateToString(true) : '');
                        window._logNextRow++;
                    }}

                    const activeObj = buf.getLine(cursorAbsRow);
                    const activeLine = activeObj ? activeObj.translateToString(true) : '';

                    if (lines.length > 0 || activeLine !== window._lastSentActiveLine) {{
                        window._lastSentActiveLine = activeLine;
                        window.chrome.webview.postMessage(JSON.stringify({{
                            type: 'log_lines',
                            lines: lines,
                            activeLine: activeLine
                        }}));
                    }}
                }});
            }}

            window.chrome.webview.postMessage(JSON.stringify({{ type: 'resize', cols: term.cols, rows: term.rows }}));
            window.addEventListener('focus', () => {{
                document.body.classList.add('window-active');
                term.focus();
            }});
            window.addEventListener('blur', () => {{
                document.body.classList.remove('window-active');
            }});
            document.addEventListener('click', () => term.focus());
            term.focus();
        ";
        }

        return $@"
        if (typeof term !== 'undefined') {{
            term.options.fontFamily = {safeFontName};
            term.options.fontSize = {fontSize};
            term.options.scrollback = {scrollback};

            term.options.theme = {{
                {ansiColors}
                {selectionBg}
                background: {safeBg},
                foreground: {safeFg},
                cursor: {safeFg},
                cursorAccent: {safeBg}
            }};

            {layoutAndScrollbarCss}

            if (typeof fitAddon !== 'undefined') {{
                fitAddon.fit();
                window.chrome.webview.postMessage(JSON.stringify({{ type: 'resize', cols: term.cols, rows: term.rows }}));
            }}
        }}
    ";
    }

    private async void TerminalView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess || _isClosed || TerminalView.CoreWebView2 == null)
            return;

        try
        {
            await TerminalView.CoreWebView2.ExecuteScriptAsync(BuildAppearanceScript(_config, isInitialLoad: true, _isWindowActive));
            if (!_isClosed)
            {
                TerminalView.Focus(FocusState.Programmatic);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Terminal navigation script failed: {ex.Message}");
        }
    }
        
    public void WriteJumpDebugLine(string message)
    {
        SendToTerminal($"\r\n\x1b[36m[Jump Debug] {message}\x1b[0m");
    }

    private static string QuotePosixShellArg(string value) =>
        "'" + value.Replace("'", "'\\''") + "'";

    private void StartSshSession(ServerConfig cfg)
    {
        var token = _sessionCts.Token;

        Task.Run(async () =>
        {
            try
            {
                if (token.IsCancellationRequested || _isClosed) return;

                var jumpChain = _jumpTunnel as JumpTunnelChain;
                string username = string.IsNullOrWhiteSpace(cfg.User) ? "root" : cfg.User;
                var authMethods = new List<AuthenticationMethod>();
                string? resolvedPassword = null;

                if (cfg.AuthMethod == "key_file" && !string.IsNullOrWhiteSpace(cfg.KeyFile))
                {
                    if (File.Exists(cfg.KeyFile))
                    {
                        string? keyPassphrase = cfg.KeyPassphrase?.ToPlainString();
                        var keyFile = string.IsNullOrEmpty(keyPassphrase)
                            ? new PrivateKeyFile(cfg.KeyFile)
                            : new PrivateKeyFile(cfg.KeyFile, keyPassphrase);
                        authMethods.Add(new PrivateKeyAuthenticationMethod(username, keyFile));
                    }
                    else
                    {
                        SendToTerminal($"\r\n\x1b[31m[Error] Key file not found: {cfg.KeyFile}\x1b[0m\r\n");
                        return;
                    }
                }
                else
                {
                    resolvedPassword = cfg.AuthMethod == "ask"
                        ? PromptForSecret($"Enter password for {username}@{_config.Name}:")
                        : cfg.Password?.ToPlainString();

                    if (!string.IsNullOrEmpty(resolvedPassword))
                    {
                        authMethods.Add(new PasswordAuthenticationMethod(username, resolvedPassword));
                    }
                    else
                    {
                        authMethods.Add(new NoneAuthenticationMethod(username));
                    }

                    var kbdAuth = new KeyboardInteractiveAuthenticationMethod(username);
                    kbdAuth.AuthenticationPrompt += (_, e) =>
                    {
                        foreach (var prompt in e.Prompts)
                        {
                            if (!string.IsNullOrEmpty(resolvedPassword))
                            {
                                prompt.Response = resolvedPassword;
                            }
                            else
                            {
                                string label = string.IsNullOrWhiteSpace(prompt.Request)
                                    ? $"Enter password for {username}@{_config.Name}:"
                                    : prompt.Request.Trim();
                                prompt.Response = PromptForSecret(label) ?? string.Empty;
                            }
                        }
                    };
                    authMethods.Add(kbdAuth);
                }

                if (jumpChain != null && !jumpChain.IsHealthy)
                {
                    string reason = jumpChain.LastForwardError ?? "Jump host connection dropped.";
                    throw new InvalidOperationException($"Jump tunnel disconnected: {reason}");
                }

                var connectionInfo = new ConnectionInfo(cfg.Host, cfg.Port > 0 ? cfg.Port : 22, username, authMethods.ToArray())
                {
                    Timeout = TimeSpan.FromSeconds(30)
                };

                var candidate = new SshClient(connectionInfo)
                {
                    KeepAliveInterval = TimeSpan.FromSeconds(15)
                };

                using var cancelReg = token.Register(() =>
                {
                    try { candidate.Dispose(); } catch { }
                });

                bool useBastionShellFallback = false;

                try
                {
                    candidate.Connect();
                    if (token.IsCancellationRequested || _isClosed)
                    {
                        candidate.Dispose();
                        return;
                    }

                    _ownsSshClient = true;
                    _sshClient = candidate;
                }
                catch (Exception ex) when (jumpChain != null && !token.IsCancellationRequested && !_isClosed)
                {
                    try { candidate.Dispose(); } catch { }
                    await Task.Delay(50, token);

                    bool isTunnelStreamBlocked =
                        ex.Message.Contains("identification string", StringComparison.OrdinalIgnoreCase) ||
                        ex is System.Net.Sockets.SocketException ||
                        ex.InnerException is System.Net.Sockets.SocketException;

                    if (isTunnelStreamBlocked && jumpChain.LastHopClient.IsConnected)
                    {
                        useBastionShellFallback = true;
                        SendToTerminal($"\r\n\x1b[33m[Jump Tunnel] Bastion {jumpChain.LastHopHost} closed direct-tcpip stream — hopping via interactive SSH...\x1b[0m\r\n");
                    }
                    else
                    {
                        string? forwardErr = jumpChain.LastForwardError;
                        if (!string.IsNullOrWhiteSpace(forwardErr) &&
                            !ex.Message.Contains(forwardErr, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException($"{ex.Message} (Jump tunnel: {forwardErr})", ex);
                        }
                        throw;
                    }
                }

                if (useBastionShellFallback && jumpChain != null)
                {
                    // Borrow the connected last-hop SshClient; _jumpTunnel owns its lifecycle
                    _ownsSshClient = false;
                    _sshClient = jumpChain.LastHopClient;

                    _shellStream = _sshClient.CreateShellStream("xterm", _termCols, _termRows, 800, 600, 1024);

                    string targetSpec = $"{username}@{jumpChain.FinalTargetHost}";
                    string hopCommand = $"exec ssh -tt -p {jumpChain.FinalTargetPort} {QuotePosixShellArg(targetSpec)}\n";
                    var cmdBytes = Encoding.UTF8.GetBytes(hopCommand);
                    _shellStream.Write(cmdBytes, 0, cmdBytes.Length);
                    _shellStream.Flush();

                    StartAntiIdle(cfg);

                    _ = ReadStreamAsync(token);
                    _ = RunPostLoginAutomationAsync(cfg, token);
                    return;
                }

                if (_sshClient == null)
                    return;

                if (cfg.PortForwardRules != null)
                {
                    foreach (var rule in cfg.PortForwardRules)
                    {
                        try
                        {
                            if (rule.Type == "Local")
                            {
                                var port = new ForwardedPortLocal("127.0.0.1", (uint)rule.SourcePort, rule.DestinationHost, (uint)rule.DestinationPort);
                                _sshClient.AddForwardedPort(port);
                                port.Start();
                            }
                            else if (rule.Type == "Remote")
                            {
                                var port = new ForwardedPortRemote((uint)rule.SourcePort, rule.DestinationHost, (uint)rule.DestinationPort);
                                _sshClient.AddForwardedPort(port);
                                port.Start();
                            }
                            else if (rule.Type == "Dynamic")
                            {
                                var port = new ForwardedPortDynamic("127.0.0.1", (uint)rule.SourcePort);
                                _sshClient.AddForwardedPort(port);
                                port.Start();
                            }

                            SendToTerminal($"\r\n\x1b[32m[Port Forward] {rule.Type} forwarding established on port {rule.SourcePort}\x1b[0m\r\n");
                        }
                        catch (Exception ex)
                        {
                            SendToTerminal($"\r\n\x1b[33m[Warning] Failed to bind {rule.Type} port {rule.SourcePort}: {ex.Message}\x1b[0m\r\n");
                        }
                    }
                }

                _shellStream = _sshClient.CreateShellStream("xterm", _termCols, _termRows, 800, 600, 1024);

                StartAntiIdle(cfg);

                _ = ReadStreamAsync(token);
                _ = RunPostLoginAutomationAsync(cfg, token);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && !_isClosed)
                {
                    SendToTerminal($"\r\n\x1b[31mConnection failed: {ex.Message}\x1b[0m\r\n");
                }
            }
        }, token);
    }

    private string? PromptForSecret(string promptText)
    {
        if (_isClosed) return null;

        var tcs = new TaskCompletionSource<string?>();

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosed || this.XamlRoot == null)
            {
                tcs.TrySetResult(null);
                return;
            }

            try
            {
                var passBox = new PasswordBox { PlaceholderText = "Password" };
                passBox.Loaded += (_, _) => passBox.Focus(FocusState.Programmatic);

                var dialog = new ContentDialog
                {
                    Title = $"Authentication ({_config.Name})",
                    Content = new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = promptText, TextWrapping = TextWrapping.Wrap },
                            passBox
                        }
                    },
                    PrimaryButtonText = "OK",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot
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

    private async Task RunPostLoginAutomationAsync(ServerConfig cfg, CancellationToken token)
    {
        if (cfg.LoginActions != null && cfg.LoginActions.Count > 0)
        {
            foreach (var step in cfg.LoginActions)
            {
                if (token.IsCancellationRequested || _isClosed) return;
                if (string.IsNullOrEmpty(step.Expect)) continue;

                _expectTcs = new TaskCompletionSource<bool>();
                _currentExpect = step.Expect;

                if (_loginBuffer.ToString().Contains(_currentExpect))
                {
                    _currentExpect = null;
                    _loginBuffer.Clear();
                    _expectTcs.TrySetResult(true);
                }

                var timeoutTask = Task.Delay(step.Timeout > 0 ? step.Timeout * 1000 : 5000, token);
                var completedTask = await Task.WhenAny(_expectTcs.Task, timeoutTask);

                if (token.IsCancellationRequested || _isClosed) return;

                if (completedTask == timeoutTask)
                {
                    SendToTerminal($"\r\n\x1b[33m[Login Action] Timeout ({step.Timeout}s) waiting for '{step.Expect}'. Skipping step.\x1b[0m\r\n");

                    _currentExpect = null;
                    _loginBuffer.Clear();

                    if (_shellStream != null && _shellStream.CanWrite)
                    {
                        _shellStream.Write(new byte[] { 13 }, 0, 1);
                        _shellStream.Flush();
                    }
                    continue;
                }

                string toSend = (step.Send ?? "").Replace("\\n", "\n").Replace("\\r", "\r");
                if (!toSend.EndsWith("\n") && !toSend.EndsWith("\r")) toSend += "\r";

                if (_shellStream != null && _shellStream.CanWrite)
                {
                    var sendBytes = Encoding.UTF8.GetBytes(toSend);
                    _shellStream.Write(sendBytes, 0, sendBytes.Length);
                    _shellStream.Flush();
                }

                await Task.Delay(250, token);
            }

            _currentExpect = null;
            _loginBuffer.Clear();
        }

        if (cfg.StartupCmdEnabled && !string.IsNullOrWhiteSpace(cfg.StartupCmdPath) && !token.IsCancellationRequested && !_isClosed)
        {
            try
            {
                if (File.Exists(cfg.StartupCmdPath))
                {
                    using (var sha256 = System.Security.Cryptography.SHA256.Create())
                    using (var stream = File.OpenRead(cfg.StartupCmdPath))
                    {
                        string currentHash = Convert.ToBase64String(sha256.ComputeHash(stream));

                        if (!string.IsNullOrEmpty(cfg.StartupCmdHash) && currentHash != cfg.StartupCmdHash)
                        {
                            SendToTerminal("\r\n\x1b[31m[SECURITY ALERT] Startup script was modified outside the application. Execution aborted!\x1b[0m\r\n");
                            return;
                        }
                    }

                    if (cfg.LoginActions == null || cfg.LoginActions.Count == 0)
                        await Task.Delay(1000, token);

                    string script = await File.ReadAllTextAsync(cfg.StartupCmdPath, token);
                    script = script.Replace("\r\n", "\n").Replace("\r", "\n");

                    if (_shellStream != null && _shellStream.CanWrite && !token.IsCancellationRequested && !_isClosed)
                    {
                        var bytes = Encoding.UTF8.GetBytes(script);
                        _shellStream.Write(bytes, 0, bytes.Length);
                        _shellStream.Flush();
                    }
                }
                else
                {
                    SendToTerminal($"\r\n\x1b[33m[Warning] Startup command file not found: {cfg.StartupCmdPath}\x1b[0m\r\n");
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                SendToTerminal($"\r\n\x1b[31m[Error] Failed to execute startup file: {ex.Message}\x1b[0m\r\n");
            }
        }
    }

    private void StartAntiIdle(ServerConfig cfg)
    {
        _antiIdleCts.Cancel();
        _antiIdleCts.Dispose();
        _antiIdleCts = new CancellationTokenSource();

        if (!cfg.AntiIdleEnabled || cfg.AntiIdleInterval <= 0 || _isClosed) return;

        string payload = (cfg.AntiIdleString ?? "")
            .Replace("\\r", "\r")
            .Replace("\\n", "\n")
            .Replace("\\t", "\t")
            .Replace("\\0", "\0");

        if (string.IsNullOrEmpty(payload) && !cfg.AntiIdleNoOp)
        {
            payload = "\0";
        }

        var bytes = Encoding.UTF8.GetBytes(payload);
        var token = _antiIdleCts.Token;

        Task.Run(async () =>
        {
            try
            {
                while (_sshClient != null && _sshClient.IsConnected && !token.IsCancellationRequested && !_isClosed)
                {
                    await Task.Delay(TimeSpan.FromSeconds(cfg.AntiIdleInterval), token);

                    if (_sshClient == null || !_sshClient.IsConnected || token.IsCancellationRequested || _isClosed)
                        break;

                    if (cfg.AntiIdleNoOp)
                    {
#pragma warning disable CS0618
                        _sshClient.SendKeepAlive();
#pragma warning restore CS0618
                    }
                    else if (_shellStream != null && _shellStream.CanWrite)
                    {
                        _shellStream.Write(bytes, 0, bytes.Length);
                        _shellStream.Flush();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }, token);
    }

    private async Task ReadStreamAsync(CancellationToken token)
    {
        var buffer = new byte[1024];
        try
        {
            while (_shellStream != null && _sshClient != null && _sshClient.IsConnected && !token.IsCancellationRequested && !_isClosed)
            {
                int bytesRead = await _shellStream.ReadAsync(buffer, 0, buffer.Length, token);
                if (bytesRead == 0) break;
                string text = Encoding.UTF8.GetString(buffer, 0, bytesRead);

                SendToTerminal(text);

                string cleanText = AnsiEscapeRegex.Replace(text, "");
                cleanText = Regex.Replace(cleanText, @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", "");

                _loginBuffer.Append(cleanText);
                if (_loginBuffer.Length > 10000) _loginBuffer.Remove(0, 5000);

                if (_currentExpect != null && _loginBuffer.ToString().Contains(_currentExpect))
                {
                    _currentExpect = null;
                    _loginBuffer.Clear();
                    _expectTcs?.TrySetResult(true);
                }
            }

            if (!token.IsCancellationRequested && !_isClosed)
            {
                SendToTerminal("\r\n\x1b[33mSession disconnected.\x1b[0m\r\n");
            }
        }
        catch { }
    }

    private void SendToTerminal(string text)
    {
        if (_isClosed) return;

        string base64Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || TerminalView?.CoreWebView2 == null) return;
            try
            {
                _ = TerminalView.CoreWebView2.ExecuteScriptAsync($"window.writeToTerminal('{base64Data}');");
            }
            catch { }
        });
    }

    public void CloseSession()
    {
        if (_isClosed) return;
        _isClosed = true;

        try
        {
            _sessionCts.Cancel();
            _antiIdleCts.Cancel();
        }
        catch { }

        lock (_logLock)
        {
            try
            {
                if (_logWriter != null)
                {
                    if (!string.IsNullOrEmpty(_pendingActiveLogLine))
                    {
                        _logWriter.WriteLine(FormatAndRedactLogLine(_pendingActiveLogLine));
                        _pendingActiveLogLine = "";
                    }

                    if (_config.AppendDataToLog && !string.IsNullOrWhiteSpace(_config.LogDisconnectString))
                    {
                        _logWriter.WriteLine(ApplyLogSubstitutions(_config.LogDisconnectString));
                    }

                    _logWriter.Dispose();
                    _logWriter = null;
                }
            }
            catch { }
        }

        try { _shellStream?.Dispose(); } catch { }
        if (_ownsSshClient)
        {
            try
            {
                if (_sshClient != null && _sshClient.IsConnected) _sshClient.Disconnect();
                _sshClient?.Dispose();
            }
            catch { }
        }

        try { _antiIdleCts.Dispose(); } catch { }
        try { _sessionCts.Dispose(); } catch { }
    }

    private async Task HandlePasteAsync()
    {
        if (_isClosed) return;

        try
        {
            var dataPackageView = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (dataPackageView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                string text = await dataPackageView.GetTextAsync();
                text = text.Replace("\r\n", "\n");

                if (!_isClosed && _shellStream != null && _shellStream.CanWrite)
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    _shellStream.Write(bytes, 0, bytes.Length);
                    _shellStream.Flush();
                }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"Paste failed: {ex.Message}"); }
    }

    public async Task ApplyLiveAppearanceAsync(ServerConfig newCfg)
    {
        _config = newCfg;
        StartAntiIdle(_config);

        if (_isClosed || TerminalView?.CoreWebView2 == null)
            return;

        try
        {
            await TerminalView.CoreWebView2.ExecuteScriptAsync(BuildAppearanceScript(_config, isInitialLoad: false, _isWindowActive));
        }

        catch (Exception ex)
        {
            Debug.WriteLine($"Live appearance update failed: {ex.Message}");
        }
    }
}