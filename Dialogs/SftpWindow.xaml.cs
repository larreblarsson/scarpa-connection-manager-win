using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ScarpaConnectionManager.Models;
using ScarpaConnectionManager.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace scarpa_connection_manager_win.Dialogs;

public sealed class SplitterContainer : Grid
{
    public SplitterContainer()
    {
        // Grid is not sealed, so we can access the protected cursor!
        this.ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
    }
}

public class FileItem : System.ComponentModel.INotifyPropertyChanged
{
    private static readonly SolidColorBrush FolderIconBrush = new(Microsoft.UI.Colors.Gold);
    private static readonly SolidColorBrush FileIconBrush = new(Microsoft.UI.Colors.SlateGray);
    private static readonly SolidColorBrush HighlightBrush = new(Microsoft.UI.ColorHelper.FromArgb(120, 50, 150, 255));
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    private Microsoft.UI.Xaml.Media.ImageSource? _imageIcon;
    public Microsoft.UI.Xaml.Media.ImageSource? ImageIcon
    {
        get => _imageIcon;
        set
        {
            _imageIcon = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ImageIcon)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FontIconVisibility)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ImageIconVisibility)));
        }
    }

    // Show the FontIcon if it's a folder OR if the Image hasn't loaded yet
    public Visibility FontIconVisibility => IsDirectory || _imageIcon == null ? Visibility.Visible : Visibility.Collapsed;

    // Show the real Image icon only for files once it is fully loaded
    public Visibility ImageIconVisibility => !IsDirectory && _imageIcon != null ? Visibility.Visible : Visibility.Collapsed;

    private bool _isDropHighlight;
    private bool _isEditing;
    
    public bool IsNewFolder { get; set; } = false;

    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public override string ToString() => Name;
    public bool IsDirectory { get; set; }
    public string Icon => IsDirectory ? "\uE8D5" : "\uE7C3";

    public Brush IconColor => IsDirectory ? FolderIconBrush : FileIconBrush;

    public bool IsDropHighlight
    {
        get => _isDropHighlight;
        set
        {
            _isDropHighlight = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsDropHighlight)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DropBackgroundBrush)));
        }
    }

    public Brush DropBackgroundBrush => _isDropHighlight ? HighlightBrush : TransparentBrush;

    public DateTime? LastModified { get; set; }
    private long _size;
    public long Size
    {
        get => _size;
        set
        {
            _size = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Size)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FormattedSize)));
        }
    }

    public string FormattedDate => LastModified?.ToString("dd/MM/yyyy HH:mm") ?? "";
    public string FormattedSize
    {
        get
        {
            if (Name == "..") return "";
            if (Size == -1) return "Calculating...";
            if (IsDirectory && Size == 0) return "";
            if (Size == 0) return "0 KB";
            long kb = (long)Math.Ceiling(Size / 1024.0);
            return $"{kb:N0} KB";
        }
    }

    public string Type
    {
        get
        {
            if (Name == "..") return "";
            if (IsDirectory) return "File folder";
            string ext = Path.GetExtension(Name).TrimStart('.');
            return string.IsNullOrEmpty(ext) ? "File" : $"{ext.ToUpper()} File";
        }
    }

    private bool _showDate = true;
    public bool ShowDate { get => _showDate; set { _showDate = value; PropertyChanged?.Invoke(this, new(nameof(DateVisibility))); } }
    public Visibility DateVisibility => _showDate ? Visibility.Visible : Visibility.Collapsed;

    private bool _showType = true;
    public bool ShowType { get => _showType; set { _showType = value; PropertyChanged?.Invoke(this, new(nameof(TypeVisibility))); } }
    public Visibility TypeVisibility => _showType ? Visibility.Visible : Visibility.Collapsed;

    private bool _showSize = true;
    public bool ShowSize { get => _showSize; set { _showSize = value; PropertyChanged?.Invoke(this, new(nameof(SizeVisibility))); } }
    public Visibility SizeVisibility => _showSize ? Visibility.Visible : Visibility.Collapsed;
        
    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            _isEditing = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEditing)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(TextVisibility)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(EditVisibility)));
        }
    }

    // --- Added the missing visibility properties back! ---
    public Visibility TextVisibility => _isEditing ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EditVisibility => _isEditing ? Visibility.Visible : Visibility.Collapsed;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class SftpWindow : Window, System.ComponentModel.INotifyPropertyChanged
{
    private readonly SftpService _sftpService = new();
    private readonly List<ServerConfig> _allServers = new();
    private IDisposable? _activeJumpTunnel;
    private ObservableCollection<FileItem> _localFiles = new();
    private ObservableCollection<FileItem> _remoteFiles = new();

    private string _currentLocalPath = "";
    private string _currentRemotePath = "";

    private ObservableCollection<FileItem> _searchResults = new();
    private bool _isSearchLocal = true;

    private bool _isLocalFocused = true;
    private List<FileItem> _clipboardFiles = new();
    private string _clipboardSource = "";
    private bool _isCut = false;
    private List<FileItem> _draggedFiles = new();
    private string _dragSource = "";
    private FileItem? _currentHighlightedFolder = null;
    private DateTime _lastSelectionTime = DateTime.MinValue;
    private bool _awaitingDoubleTap = false;
    private FileItem? _potentialRenameItem = null;
    private bool _showDateCol = true;
    private bool _showTypeCol = true;
    private bool _showSizeCol = true;
    private string _localSortColumn = "Name";
    private bool _localSortAscending = true;
    private string _remoteSortColumn = "Name";
    private bool _remoteSortAscending = true;
    private bool _isShowingWarning = false;
    private bool _isDialogOpen = false; 
    private volatile bool _isClosed = false;
    private string _typeToFindBuffer = "";
    private DispatcherTimer _typeToFindTimer;
    private bool _headerRightClickedLocal = true;
    private static readonly SolidColorBrush InactivePaneBrush = new(Microsoft.UI.Colors.Transparent);
    private SolidColorBrush? _activePaneBrush;


    // --- Window PropertyChanged Event ---
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string propertyName) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));

    // --- Local Column Resizing Properties ---
    private double _localNameColWidth = 250.0;
    public double LocalNameColWidth { get => _localNameColWidth; set { _localNameColWidth = value; OnPropertyChanged(nameof(LocalNameColWidth)); OnPropertyChanged(nameof(LocalNameColGridLength)); } }
    public GridLength LocalNameColGridLength => new GridLength(_localNameColWidth);

    private double _localDateColWidth = 150.0;
    public double LocalDateColWidth { get => _localDateColWidth; set { _localDateColWidth = value; OnPropertyChanged(nameof(LocalDateColWidth)); OnPropertyChanged(nameof(LocalDateColGridLength)); } }
    public GridLength LocalDateColGridLength => new GridLength(_localDateColWidth);

    private double _localTypeColWidth = 120.0;
    public double LocalTypeColWidth { get => _localTypeColWidth; set { _localTypeColWidth = value; OnPropertyChanged(nameof(LocalTypeColWidth)); OnPropertyChanged(nameof(LocalTypeColGridLength)); } }
    public GridLength LocalTypeColGridLength => new GridLength(_localTypeColWidth);

    private double _localSizeColWidth = 100.0;
    public double LocalSizeColWidth { get => _localSizeColWidth; set { _localSizeColWidth = value; OnPropertyChanged(nameof(LocalSizeColWidth)); OnPropertyChanged(nameof(LocalSizeColGridLength)); } }
    public GridLength LocalSizeColGridLength => new GridLength(_localSizeColWidth);

    // --- Remote Column Resizing Properties ---
    private double _remoteNameColWidth = 250.0;
    public double RemoteNameColWidth { get => _remoteNameColWidth; set { _remoteNameColWidth = value; OnPropertyChanged(nameof(RemoteNameColWidth)); OnPropertyChanged(nameof(RemoteNameColGridLength)); } }
    public GridLength RemoteNameColGridLength => new GridLength(_remoteNameColWidth);

    private double _remoteDateColWidth = 150.0;
    public double RemoteDateColWidth { get => _remoteDateColWidth; set { _remoteDateColWidth = value; OnPropertyChanged(nameof(RemoteDateColWidth)); OnPropertyChanged(nameof(RemoteDateColGridLength)); } }
    public GridLength RemoteDateColGridLength => new GridLength(_remoteDateColWidth);

    private double _remoteTypeColWidth = 120.0;
    public double RemoteTypeColWidth { get => _remoteTypeColWidth; set { _remoteTypeColWidth = value; OnPropertyChanged(nameof(RemoteTypeColWidth)); OnPropertyChanged(nameof(RemoteTypeColGridLength)); } }
    public GridLength RemoteTypeColGridLength => new GridLength(_remoteTypeColWidth);

    private double _remoteSizeColWidth = 100.0;
    public double RemoteSizeColWidth { get => _remoteSizeColWidth; set { _remoteSizeColWidth = value; OnPropertyChanged(nameof(RemoteSizeColWidth)); OnPropertyChanged(nameof(RemoteSizeColGridLength)); } }
    public GridLength RemoteSizeColGridLength => new GridLength(_remoteSizeColWidth);

    public SftpWindow(ServerConfig cfg, List<ServerConfig>? allServers = null)
    {
        this.InitializeComponent();

        foreach (var child in FileContextMenuPanel.Children)
        {
            if (child is Button btn)
            {
                btn.Click += (_, _) => FileContextMenu.Hide();
            }
            else if (child is Panel panel)
            {
                foreach (var nestedBtn in panel.Children.OfType<Button>())
                    nestedBtn.Click += (_, _) => FileContextMenu.Hide();
            }
        }

        _typeToFindTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _typeToFindTimer.Tick += (s, e) =>
        {
            _typeToFindBuffer = "";
            _typeToFindTimer.Stop();
        };

        if (allServers != null) _allServers = allServers;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

        appWindow.Resize(new Windows.Graphics.SizeInt32(1340, 800));
        string iconPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets\\scarpa_icon.ico");
        appWindow.SetIcon(iconPath);

        this.Title = $"{cfg.Name} - SFTP File Manager";

        LocalFileList.ItemsSource = _localFiles;
        RemoteFileList.ItemsSource = _remoteFiles;
        SearchResultsList.ItemsSource = _searchResults;

        this.Closed += SftpWindow_Closed;

        LoadLocalDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        SetActivePane(true);

        if (this.Content is FrameworkElement rootElement)
        {
            rootElement.Loaded += (s, e) =>
            {
                _ = ConnectAndListFilesAsync(cfg);
            };
        }
    }

    // --- Column Splitter Methods ---
    private void ColumnSplitter_DragDelta(object sender, Microsoft.UI.Xaml.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (sender is FrameworkElement thumb && thumb.Tag is string tag)
        {
            if (tag == "LocalName") LocalNameColWidth = Math.Max(50, LocalNameColWidth + e.HorizontalChange);
            else if (tag == "LocalDate") LocalDateColWidth = Math.Max(50, LocalDateColWidth + e.HorizontalChange);
            else if (tag == "LocalType") LocalTypeColWidth = Math.Max(50, LocalTypeColWidth + e.HorizontalChange);
            else if (tag == "LocalSize") LocalSizeColWidth = Math.Max(50, LocalSizeColWidth + e.HorizontalChange);
            else if (tag == "RemoteName") RemoteNameColWidth = Math.Max(50, RemoteNameColWidth + e.HorizontalChange);
            else if (tag == "RemoteDate") RemoteDateColWidth = Math.Max(50, RemoteDateColWidth + e.HorizontalChange);
            else if (tag == "RemoteType") RemoteTypeColWidth = Math.Max(50, RemoteTypeColWidth + e.HorizontalChange);
            else if (tag == "RemoteSize") RemoteSizeColWidth = Math.Max(50, RemoteSizeColWidth + e.HorizontalChange);
        }
    }

    private void ColumnSplitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement thumb && thumb.Tag is string tag)
        {
            if (tag == "LocalName")
            {
                double maxLen = _localFiles.Any() ? _localFiles.Max(x => x.Name.Length) : 0;
                LocalNameColWidth = Math.Max(120, (maxLen * 8.5) + 60);
            }
            else if (tag == "RemoteName")
            {
                double maxLen = _remoteFiles.Any() ? _remoteFiles.Max(x => x.Name.Length) : 0;
                RemoteNameColWidth = Math.Max(120, (maxLen * 8.5) + 60);
            }
            else if (tag == "LocalDate") LocalDateColWidth = 150;
            else if (tag == "LocalType") LocalTypeColWidth = 120;
            else if (tag == "LocalSize") LocalSizeColWidth = 100;
            else if (tag == "RemoteDate") RemoteDateColWidth = 150;
            else if (tag == "RemoteType") RemoteTypeColWidth = 120;
            else if (tag == "RemoteSize") RemoteSizeColWidth = 100;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Microsoft.UI.Xaml.Media.Imaging.BitmapImage> _iconCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?>> _iconLoadTasks = new();

    private async Task LoadFileIconAsync(FileItem item)
    {
        if (item.IsDirectory || _isClosed) return;

        string ext = Path.GetExtension(item.Name).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = ".blank";

        if (_iconCache.TryGetValue(ext, out var cachedIcon))
        {
            DispatcherQueue.TryEnqueue(() => { if (!_isClosed) item.ImageIcon = cachedIcon; });
            return;
        }

        var loadTask = _iconLoadTasks.GetOrAdd(ext, extension => ExtractExtensionIconAsync(extension));
        var bitmap = await loadTask;
        if (bitmap != null && !_isClosed)
        {
            DispatcherQueue.TryEnqueue(() => { if (!_isClosed) item.ImageIcon = bitmap; });
        }
    }

    private async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> ExtractExtensionIconAsync(string ext)
    {
        try
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"scarpa_icon_dummy{ext}");
            if (!File.Exists(tempFile))
            {
                using var fs = new FileStream(tempFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            }

            var storageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(tempFile);
            using var thumbnail = await storageFile.GetThumbnailAsync(
                Windows.Storage.FileProperties.ThumbnailMode.ListView,
                24,
                Windows.Storage.FileProperties.ThumbnailOptions.UseCurrentScale);

            if (thumbnail == null || _isClosed) return null;

            var tcs = new TaskCompletionSource<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?>();
            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    if (_isClosed) { tcs.TrySetResult(null); return; }
                    if (_iconCache.TryGetValue(ext, out var existing))
                    {
                        tcs.TrySetResult(existing);
                        return;
                    }

                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                    await bitmap.SetSourceAsync(thumbnail);
                    _iconCache[ext] = bitmap;
                    tcs.TrySetResult(bitmap);
                }
                catch
                {
                    tcs.TrySetResult(null);
                }
            });

            return await tcs.Task;
        }
        catch
        {
            return null;
        }
        finally
        {
            _iconLoadTasks.TryRemove(ext, out _);
        }
    }

    // --- Directory Loading ---
    private void LoadLocalDirectory(string path)
    {
        try
        {
            _awaitingDoubleTap = false;
            _potentialRenameItem = null;

            _localFiles.Clear();
            _currentLocalPath = path;
            UpdateBreadcrumbs(LocalPathContainer, path, true);

            if (string.IsNullOrEmpty(path))
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    _localFiles.Add(new FileItem
                    {
                        Name = drive.Name.TrimEnd('\\'),
                        FullPath = drive.Name,
                        IsDirectory = true,
                        ShowDate = _showDateCol,
                        ShowType = _showTypeCol,
                        ShowSize = _showSizeCol
                    });
                }
                ApplyLocalSort();
                return;
            }

            var dir = new DirectoryInfo(path);

            if (dir.Parent != null)
            {
                _localFiles.Add(new FileItem
                {
                    Name = "..",
                    FullPath = dir.Parent.FullName,
                    IsDirectory = true,
                    ShowDate = _showDateCol,
                    ShowType = _showTypeCol,
                    ShowSize = _showSizeCol
                });
            }
            else
            {
                _localFiles.Add(new FileItem
                {
                    Name = "..",
                    FullPath = "",
                    IsDirectory = true,
                    ShowDate = _showDateCol,
                    ShowType = _showTypeCol,
                    ShowSize = _showSizeCol
                });
            }

            foreach (var d in dir.GetDirectories())
            {
                _localFiles.Add(new FileItem
                {
                    Name = d.Name,
                    FullPath = d.FullName,
                    IsDirectory = true,
                    LastModified = d.LastWriteTime,
                    Size = 0,
                    ShowDate = _showDateCol,
                    ShowType = _showTypeCol,
                    ShowSize = _showSizeCol
                });
            }

            foreach (var f in dir.GetFiles())
            {
                var newLocalItem = new FileItem
                {
                    Name = f.Name,
                    FullPath = f.FullName,
                    IsDirectory = false,
                    LastModified = f.LastWriteTime,
                    Size = f.Length,
                    ShowDate = _showDateCol,
                    ShowType = _showTypeCol,
                    ShowSize = _showSizeCol
                };

                _localFiles.Add(newLocalItem);
                _ = LoadFileIconAsync(newLocalItem);
            }

            ApplyLocalSort();
        }
        catch (Exception) { /* Silently ignore */ }
        finally
        {
            UpdateToolbarButtonsState();
        }
    }

    private void LoadRemoteDirectory(string path)
    {
        if (_isClosed || !_sftpService.IsConnected) return;

        try
        {
            var files = _sftpService.List(path);

            if (_isClosed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;

                _awaitingDoubleTap = false;
                _potentialRenameItem = null;

                _remoteFiles.Clear();
                _currentRemotePath = path;
                UpdateBreadcrumbs(RemotePathContainer, path, false);

                if (path != "/")
                {
                    string parentPath = GetRemoteParentPath(path);

                    _remoteFiles.Add(new FileItem
                    {
                        Name = "..",
                        FullPath = parentPath,
                        IsDirectory = true,
                        ShowDate = _showDateCol,
                        ShowType = _showTypeCol,
                        ShowSize = _showSizeCol
                    });
                }

                foreach (var f in files.Where(x => x.Name != "." && x.Name != ".."))
                {
                    var newRemoteItem = new FileItem
                    {
                        Name = f.Name,
                        FullPath = f.FullName,
                        IsDirectory = f.IsDirectory,
                        LastModified = f.LastWriteTime,
                        Size = f.Length,
                        ShowDate = _showDateCol,
                        ShowType = _showTypeCol,
                        ShowSize = _showSizeCol
                    };

                    _remoteFiles.Add(newRemoteItem);

                    if (!newRemoteItem.IsDirectory)
                    {
                        _ = LoadFileIconAsync(newRemoteItem);
                    }
                }

                ApplyRemoteSort();
                UpdateToolbarButtonsState();
            });
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                RemotePathContainer.Children.Clear();
                RemotePathContainer.Children.Add(new TextBlock { Text = $"Error: {ex.Message}", Foreground = new SolidColorBrush(Microsoft.UI.Colors.Red) });
            });
        }
    }

    private async void FileList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not ListView listView) return;
        var selected = listView.SelectedItem as FileItem;

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            if (selected != null && !selected.IsEditing)
            {
                e.Handled = true;
                if (selected.IsDirectory)
                {
                    if (listView == LocalFileList)
                        LoadLocalDirectory(selected.FullPath);
                    else if (selected?.FullPath != null)
                    {
                        _ = Task.Run(() => LoadRemoteDirectory(selected.FullPath));
                    }
                }
                else
                {
                    // Open the file if it's not a directory
                    await OpenFileAsync(selected, isLocal: listView == LocalFileList);
                }
            }
        }
        else if (e.Key == Windows.System.VirtualKey.Back)
        {
            if (e.OriginalSource is TextBox) return;

            e.Handled = true;
            var activeFiles = listView == LocalFileList ? _localFiles : _remoteFiles;
            var parentFolder = activeFiles.FirstOrDefault(x => x.Name == "..");

            if (parentFolder?.FullPath != null)
            {
                if (listView == LocalFileList)
                    LoadLocalDirectory(parentFolder.FullPath);
                else
                    _ = Task.Run(() => LoadRemoteDirectory(parentFolder.FullPath));
            }
        }
    }

    private void FileList_CharacterReceived(Microsoft.UI.Xaml.UIElement sender, Microsoft.UI.Xaml.Input.CharacterReceivedRoutedEventArgs args)
    {
        // 1. Do not intercept typing if the user is currently renaming a file
        if (args.OriginalSource is TextBox) return;

        if (sender is not ListView listView) return;

        char c = args.Character;

        // 2. Ignore control characters (Enter, Backspace, etc.)
        if (char.IsControl(c)) return;

        // 3. Restart the 800ms timer and append the typed character
        _typeToFindTimer.Stop();
        _typeToFindBuffer += char.ToLower(c);
        _typeToFindTimer.Start();

        // 4. Search for the closest match in the focused list
        foreach (var item in listView.Items)
        {
            if (item is FileItem fileItem && fileItem.Name.ToLower().StartsWith(_typeToFindBuffer))
            {
                listView.SelectedItem = fileItem;
                listView.ScrollIntoView(fileItem);
                args.Handled = true;
                break;
            }
        }
    }

    private async Task ConnectAndListFilesAsync(ServerConfig cfg)
    {
        var dispatcher = this.DispatcherQueue;
        var xamlRoot = this.Content?.XamlRoot;

        if (xamlRoot == null || _isClosed) return;

        await Task.Run(async () =>
        {
            try
            {
                if (!string.IsNullOrEmpty(cfg.JumpServerId))
                {
                    var jumpServer = JumpServerService.ResolveJumpServer(cfg, _allServers);
                    if (jumpServer != null)
                    {
                        dispatcher.TryEnqueue(() =>
                        {
                            if (_isClosed) return;
                            RemotePathContainer.Children.Clear();
                            RemotePathContainer.Children.Add(new TextBlock
                            {
                                Text = $"Connecting via Jump Host ({jumpServer.Name})...",
                                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Orange)
                            });
                        });
                    }
                }

                var (targetConfig, tunnel) = await JumpServerService.PrepareConnectionAsync(cfg, _allServers);

                if (_isClosed)
                {
                    tunnel?.Dispose();
                    return;
                }

                _activeJumpTunnel = tunnel;

                _sftpService.Connect(targetConfig, targetConfig.Password?.ToPlainString() ?? "", dispatcher, xamlRoot);

                if (_isClosed)
                {
                    _sftpService.Dispose();
                    _activeJumpTunnel?.Dispose();
                    return;
                }

                LoadRemoteDirectory(_sftpService.WorkingDirectory);
            }
            catch (Exception ex)
            {
                if (_isClosed) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosed) return;
                    RemotePathContainer.Children.Clear();
                    RemotePathContainer.Children.Add(new TextBlock
                    {
                        Text = $"Connection Failed: {ex.Message}",
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.Red)
                    });
                });
            }
        });
    }

    // --- Toolbar Actions ---
    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        var selected = LocalFileList.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").ToList();
        if (selected.Count == 0 || !_sftpService.IsConnected) return;

        string targetDir = _currentRemotePath == "/" ? "" : _currentRemotePath;
        await PerformTransferAsync($"Uploading {selected.Count} item(s)...", async () =>
        {
            var token = _cancellationTokenSource?.Token ?? System.Threading.CancellationToken.None;
            string listPath = string.IsNullOrEmpty(targetDir) ? "/" : targetDir;
            var existingRemote = _sftpService.List(listPath).ToList();

            long totalBytes = selected.Sum(x => x.Size > 0 ? x.Size : 0);
            long bytesCompleted = 0;
            DateTime lastUIUpdate = DateTime.MinValue;

            foreach (var item in selected)
            {
                if (token.IsCancellationRequested) break;

                var conflict = existingRemote.FirstOrDefault(x => x.Name == item.Name);
                if (conflict != null)
                {
                    if (!await ConfirmOverwriteAsync(item.Name)) continue;
                    _sftpService.Delete($"{targetDir}/{item.Name}", conflict.IsDirectory);
                }

                if (!item.IsDirectory)
                {
                    _sftpService.Upload(item.FullPath, $"{targetDir}/{item.Name}", (transferredBytes) =>
                    {
                        // 1. Physically pause the network stream, but exit cleanly if canceled
                        while (_isPaused)
                        {
                            if (token.IsCancellationRequested) return;
                            System.Threading.Thread.Sleep(100);
                        }

                        // 2. Do not throw on SSH.NET's background receive thread; CancellableStream throws on workTask
                        if (token.IsCancellationRequested) return;

                        // 3. Throttle UI updates to 10 frames per second
                        if ((DateTime.Now - lastUIUpdate).TotalMilliseconds < 100 && transferredBytes < (ulong)item.Size) return;
                        lastUIUpdate = DateTime.Now;

                        long currentTransferred = (long)transferredBytes;
                        double percent = totalBytes > 0 ? ((bytesCompleted + currentTransferred) / (double)totalBytes) * 100 : 0;
                        double mbTransferred = currentTransferred / 1048576.0;
                        double mbTotal = item.Size / 1048576.0;
                        UpdateProgress(percent, $"Uploading '{item.Name}' ({mbTransferred:F1} MB / {mbTotal:F1} MB)");
                    }, token);

                    bytesCompleted += item.Size;
                }
                else
                {
                    UploadRecursive(item.FullPath, $"{targetDir}/{item.Name}", token);
                }
            }
        });

        if (!_isClosed) LoadRemoteDirectory(_currentRemotePath);
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        var selected = RemoteFileList.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").ToList();
        if (selected.Count == 0 || !_sftpService.IsConnected) return;

        string targetDir = _currentLocalPath;
        await PerformTransferAsync($"Downloading {selected.Count} item(s)...", async () =>
        {
            var token = _cancellationTokenSource?.Token ?? System.Threading.CancellationToken.None;
            long totalBytes = selected.Sum(x => x.Size > 0 ? x.Size : 0);
            long bytesCompleted = 0;
            DateTime lastUIUpdate = DateTime.MinValue;

            foreach (var item in selected)
            {
                if (token.IsCancellationRequested) break;

                string target = Path.Combine(targetDir, item.Name);
                if (File.Exists(target) || Directory.Exists(target))
                {
                    if (!await ConfirmOverwriteAsync(item.Name)) continue;
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    else File.Delete(target);
                }

                if (!item.IsDirectory)
                {
                    _sftpService.Download(item.FullPath, target, (transferredBytes) =>
                    {
                        // 1. Physically pause the network stream, but exit cleanly if canceled
                        while (_isPaused)
                        {
                            if (token.IsCancellationRequested) return;
                            System.Threading.Thread.Sleep(100);
                        }

                        // 2. Do not throw on SSH.NET's background receive thread; CancellableStream throws on workTask
                        if (token.IsCancellationRequested) return;

                        // 3. Throttle UI updates to 10 frames per second
                        if ((DateTime.Now - lastUIUpdate).TotalMilliseconds < 100 && transferredBytes < (ulong)item.Size) return;
                        lastUIUpdate = DateTime.Now;

                        long currentTransferred = (long)transferredBytes;
                        double percent = totalBytes > 0 ? ((bytesCompleted + currentTransferred) / (double)totalBytes) * 100 : 0;
                        double mbTransferred = currentTransferred / 1048576.0;
                        double mbTotal = item.Size / 1048576.0;
                        UpdateProgress(percent, $"Downloading '{item.Name}' ({mbTransferred:F1} MB / {mbTotal:F1} MB)");
                    }, token);

                    bytesCompleted += item.Size;
                }
                else
                {
                    DownloadRecursive(item.FullPath, target, item.IsDirectory, item.Size, token);
                }
            }
        });

        if (!_isClosed) LoadLocalDirectory(_currentLocalPath);
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;

        var selected = activeList.SelectedItems.OfType<FileItem>()
                                 .Where(x => !x.IsDirectory && x.Name != "..").ToList();

        if (selected.Count == 0 || !_sftpService.IsConnected) return;

        if (_isLocalFocused)
        {
            string targetDir = _currentRemotePath == "/" ? "" : _currentRemotePath;
            await PerformTransferAsync($"Resuming upload for {selected.Count} file(s)...", () =>
            {
                var token = _cancellationTokenSource?.Token ?? System.Threading.CancellationToken.None;
                string listPath = string.IsNullOrEmpty(targetDir) ? "/" : targetDir;
                var existingRemote = _sftpService.List(listPath).ToList();

                long totalBytes = selected.Sum(x => x.Size > 0 ? x.Size : 0);
                long bytesCompleted = 0;
                DateTime lastUIUpdate = DateTime.MinValue;

                foreach (var item in selected)
                {
                    if (token.IsCancellationRequested) break;

                    var conflict = existingRemote.FirstOrDefault(x => x.Name == item.Name);

                    // Centralized callback for both standard and resumed uploads
                    Action<ulong> progressCallback = (transferredBytes) =>
                    {
                        while (_isPaused)
                        {
                            if (token.IsCancellationRequested) return;
                            System.Threading.Thread.Sleep(100);
                        }
                        if (token.IsCancellationRequested) return;

                        long remainingToTransfer = item.Size - (conflict?.Length ?? 0);
                        if ((DateTime.Now - lastUIUpdate).TotalMilliseconds < 100 && transferredBytes < (ulong)remainingToTransfer) return;
                        lastUIUpdate = DateTime.Now;

                        long currentTransferred = (long)transferredBytes;
                        double percent = totalBytes > 0 ? ((bytesCompleted + currentTransferred) / (double)totalBytes) * 100 : 0;
                        double mbTransferred = currentTransferred / 1048576.0;
                        UpdateProgress(percent, $"Resuming '{item.Name}' (+{mbTransferred:F1} MB)");
                    };

                    if (conflict != null && conflict.Length < item.Size)
                    {
                        bytesCompleted += conflict.Length; // Offset the progress bar for the bytes we already have
                        _sftpService.ResumeUpload(item.FullPath, $"{targetDir}/{item.Name}", conflict.Length, progressCallback, token);
                        bytesCompleted += (item.Size - conflict.Length);
                    }
                    else if (conflict == null)
                    {
                        _sftpService.Upload(item.FullPath, $"{targetDir}/{item.Name}", progressCallback, token);
                        bytesCompleted += item.Size;
                    }
                }
            });
            if (!_isClosed) LoadRemoteDirectory(_currentRemotePath);
        }
        else
        {
            string targetDir = _currentLocalPath;
            await PerformTransferAsync($"Resuming download for {selected.Count} file(s)...", () =>
            {
                var token = _cancellationTokenSource?.Token ?? System.Threading.CancellationToken.None;
                long totalBytes = selected.Sum(x => x.Size > 0 ? x.Size : 0);
                long bytesCompleted = 0;
                DateTime lastUIUpdate = DateTime.MinValue;

                foreach (var item in selected)
                {
                    if (token.IsCancellationRequested) break;

                    string target = Path.Combine(targetDir, item.Name);
                    long localSize = File.Exists(target) ? new FileInfo(target).Length : 0;

                    // Centralized callback for both standard and resumed downloads
                    Action<ulong> progressCallback = (transferredBytes) =>
                    {
                        while (_isPaused)
                        {
                            if (token.IsCancellationRequested) return;
                            System.Threading.Thread.Sleep(100);
                        }
                        if (token.IsCancellationRequested) return;

                        long remainingToTransfer = item.Size - localSize;
                        if ((DateTime.Now - lastUIUpdate).TotalMilliseconds < 100 && transferredBytes < (ulong)remainingToTransfer) return;
                        lastUIUpdate = DateTime.Now;

                        long currentTransferred = (long)transferredBytes;
                        double percent = totalBytes > 0 ? ((bytesCompleted + currentTransferred) / (double)totalBytes) * 100 : 0;
                        double mbTransferred = currentTransferred / 1048576.0;
                        UpdateProgress(percent, $"Resuming '{item.Name}' (+{mbTransferred:F1} MB)");
                    };

                    if (File.Exists(target) && localSize < item.Size)
                    {
                        bytesCompleted += localSize; // Offset the progress bar for the bytes we already have
                        _sftpService.ResumeDownload(item.FullPath, target, localSize, progressCallback, token);
                        bytesCompleted += (item.Size - localSize);
                    }
                    else if (!File.Exists(target))
                    {
                        _sftpService.Download(item.FullPath, target, progressCallback, token);
                        bytesCompleted += item.Size;
                    }
                }
            });
            if (!_isClosed) LoadLocalDirectory(_currentLocalPath);
        }
    }

    private void ThrowIfCancelledOrWaitIfPaused()
    {
        while (_isPaused)
        {
            System.Threading.Thread.Sleep(100);
            if (_cancellationTokenSource?.Token.IsCancellationRequested == true)
                throw new OperationCanceledException("Transfer canceled by user.");
        }

        if (_cancellationTokenSource?.Token.IsCancellationRequested == true)
            throw new OperationCanceledException("Transfer canceled by user.");
    }

    private Action<ulong> CreateTransferProgressCallback(
        string verb,
        string fileName,
        long fileSize,
        long bytesCompleted,
        long totalBytes,
        CancellationToken token)
    {
        DateTime lastUIUpdate = DateTime.MinValue;
        return (transferredBytes) =>
        {
            while (_isPaused)
            {
                if (token.IsCancellationRequested) return;
                System.Threading.Thread.Sleep(100);
            }

            if (token.IsCancellationRequested) return;

            if ((DateTime.Now - lastUIUpdate).TotalMilliseconds < 100 && transferredBytes < (ulong)fileSize)
                return;
            lastUIUpdate = DateTime.Now;

            long currentTransferred = (long)transferredBytes;
            double percent = totalBytes > 0
                ? ((bytesCompleted + currentTransferred) / (double)totalBytes) * 100
                : (fileSize > 0 ? (currentTransferred / (double)fileSize) * 100 : 0);

            double mbTransferred = currentTransferred / 1048576.0;
            double mbTotal = fileSize / 1048576.0;
            UpdateProgress(percent, $"{verb} '{fileName}' ({mbTransferred:F1} MB / {mbTotal:F1} MB)");
        };
    }

    private void UploadRecursive(string localPath, string remotePath, CancellationToken token = default)
    {
        ThrowIfCancelledOrWaitIfPaused();

        if (Directory.Exists(localPath))
        {
            try { _sftpService.CreateDirectory(remotePath); } catch { /* Ignore if exists */ }
            foreach (var file in Directory.GetFiles(localPath))
            {
                ThrowIfCancelledOrWaitIfPaused();
                var fi = new FileInfo(file);
                var callback = CreateTransferProgressCallback("Uploading", fi.Name, fi.Length, 0, 0, token);
                _sftpService.Upload(file, $"{remotePath}/{fi.Name}", callback, token);
            }
            foreach (var dir in Directory.GetDirectories(localPath))
                UploadRecursive(dir, $"{remotePath}/{Path.GetFileName(dir)}", token);
        }
        else
        {
            var fi = new FileInfo(localPath);
            var callback = CreateTransferProgressCallback("Uploading", fi.Name, fi.Length, 0, 0, token);
            _sftpService.Upload(localPath, remotePath, callback, token);
        }
    }

    private void DownloadRecursive(string remotePath, string localPath, bool isDirectory, long fileSize = 0, CancellationToken token = default)
    {
        ThrowIfCancelledOrWaitIfPaused();

        if (isDirectory)
        {
            Directory.CreateDirectory(localPath);
            var items = _sftpService.List(remotePath);
            foreach (var item in items)
            {
                ThrowIfCancelledOrWaitIfPaused();
                if (item.Name == "." || item.Name == "..") continue;
                DownloadRecursive(item.FullName, Path.Combine(localPath, item.Name), item.IsDirectory, item.Length, token);
            }
        }
        else
        {
            string fileName = Path.GetFileName(localPath);
            var callback = CreateTransferProgressCallback("Downloading", fileName, fileSize, 0, 0, token);
            _sftpService.Download(remotePath, localPath, callback, token);
        }
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        if (_isLocalFocused && string.IsNullOrEmpty(_currentLocalPath)) return;
        if (!_isLocalFocused && !_sftpService.IsConnected) return;

        var targetCollection = _isLocalFocused ? _localFiles : _remoteFiles;
        var targetListView = _isLocalFocused ? LocalFileList : RemoteFileList;

        var newFolder = new FileItem
        {
            Name = "New Folder",
            IsDirectory = true,
            ShowDate = _showDateCol,
            ShowType = _showTypeCol,
            ShowSize = _showSizeCol,
            IsNewFolder = true
        };

        // Insert just below ".." if it exists
        int insertIndex = (targetCollection.Count > 0 && targetCollection[0].Name == "..") ? 1 : 0;
        targetCollection.Insert(insertIndex, newFolder);

        targetListView.SelectedItem = newFolder;
        targetListView.ScrollIntoView(newFolder);

        // Wait a tiny bit for the UI container to generate, then trigger your existing rename mode
        await Task.Delay(50);
        if (_isClosed) return;
        TriggerRename(targetListView, newFolder);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        var selected = activeList.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").ToList();

        if (selected.Count == 0 || this.Content?.XamlRoot == null) return;

        var confirmDialog = new ContentDialog
        {
            Title = "Confirm Delete",
            Content = $"Are you sure you want to permanently delete {selected.Count} item(s)?",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.Content.XamlRoot
        };

        if (await confirmDialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (_isLocalFocused)
        {
            await PerformTransferAsync("Deleting local item(s)...", () =>
            {
                foreach (var item in selected)
                {
                    SafeDeleteLocal(item.FullPath, item.IsDirectory); // <--- Use safe delete here
                }
            });
            LoadLocalDirectory(_currentLocalPath);
        }
        else if (_sftpService.IsConnected)
        {
            await PerformTransferAsync("Deleting remote item(s)...", () =>
            {
                foreach (var item in selected)
                    _sftpService.Delete(item.FullPath, item.IsDirectory);
            });
            LoadRemoteDirectory(_currentRemotePath);
        }
    }

    private void SafeDeleteLocal(string path, bool isDirectory)
    {
        int retries = 5;
        while (retries > 0)
        {
            try
            {
                if (isDirectory)
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                }
                else
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                return;
            }
            catch (IOException)
            {
                retries--;
                if (retries == 0) throw;
                System.Threading.Thread.Sleep(150); // Wait 150ms and retry
            }
            catch (UnauthorizedAccessException)
            {
                retries--;
                if (retries == 0) throw;
                System.Threading.Thread.Sleep(150);
            }
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        LoadLocalDirectory(_currentLocalPath);
        if (_sftpService.IsConnected) Task.Run(() => LoadRemoteDirectory(_currentRemotePath));
    }

    // --- Focus & UI State ---
    private void SetActivePane(bool isLocal)
    {
        _isLocalFocused = isLocal;

        if (_activePaneBrush == null)
        {
            var accentColor = Application.Current.Resources.TryGetValue("SystemAccentColor", out var colorObj) && colorObj is Windows.UI.Color c
                ? c
                : Microsoft.UI.Colors.DodgerBlue;
            _activePaneBrush = new SolidColorBrush(accentColor);
        }

        var topOnlyThickness = new Thickness(0, 2, 0, 0);

        LocalFileList.BorderBrush = isLocal ? _activePaneBrush : InactivePaneBrush;
        LocalFileList.BorderThickness = topOnlyThickness;

        RemoteFileList.BorderBrush = !isLocal ? _activePaneBrush : InactivePaneBrush;
        RemoteFileList.BorderThickness = topOnlyThickness;

        UpdateToolbarButtonsState();
    }

    private void LocalFileList_GotFocus(object sender, RoutedEventArgs e) => SetActivePane(true);
    private void LocalFileList_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        SetActivePane(true);
        HandleThumbButtons(sender, e, isLocal: true);
    }

    private void RemoteFileList_GotFocus(object sender, RoutedEventArgs e) => SetActivePane(false);
    private void RemoteFileList_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        SetActivePane(false);
        HandleThumbButtons(sender, e, isLocal: false);
    }

    private void HandleThumbButtons(object sender, PointerRoutedEventArgs e, bool isLocal)
    {
        // Now 'sender' is successfully passed in and can be cast to UIElement
        var pointerProperties = e.GetCurrentPoint((UIElement)sender).Properties;

        // XButton1 is the standard "Back" (thumb) button
        if (pointerProperties.IsXButton1Pressed)
        {
            e.Handled = true;

            // Find the ".." folder to go UP one directory level
            var activeFiles = isLocal ? _localFiles : _remoteFiles;
            var parentFolder = activeFiles.FirstOrDefault(x => x.Name == "..");

            if (parentFolder != null)
            {
                if (isLocal) LoadLocalDirectory(parentFolder.FullPath);
                else Task.Run(() => LoadRemoteDirectory(parentFolder.FullPath));
            }
        }
        // XButton2 is the standard "Forward" button
        else if (pointerProperties.IsXButton2Pressed)
        {
            e.Handled = true;
        }
    }

    // --- Keyboard Accelerators ---
    private bool IsTextBoxFocused()
         => this.Content?.XamlRoot != null &&
            FocusManager.GetFocusedElement(this.Content.XamlRoot) is TextBox;

    private void CtrlC_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextBoxFocused()) return;
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        CopySelected(activeList, _isLocalFocused, isCut: false);
        args.Handled = true;
    }

    private void CtrlX_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextBoxFocused()) return;
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        CopySelected(activeList, _isLocalFocused, isCut: true);
        args.Handled = true;
    }

    private void CtrlV_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextBoxFocused()) return;
        PasteClipboard(_isLocalFocused);
        args.Handled = true;
    }

    private void DeleteKey_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextBoxFocused()) return;
        Delete_Click(this, new RoutedEventArgs());
        args.Handled = true;
    }

    // --- Clipboard Operations ---
    private void CopySelected(ListView? listView, bool isLocal, bool isCut)
    {
        if (listView == null) return;
        var selected = listView.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").ToList();
        if (selected.Count == 0) return;

        _clipboardFiles = selected;
        _clipboardSource = isLocal ? "Local" : "Remote";
        _isCut = isCut;
        UpdateToolbarButtonsState();
    }

    private async void PasteClipboard(bool pasteToLocal)
    {
        if (_isClosed || _clipboardFiles.Count == 0 || this.Content?.XamlRoot == null) return;

        if ((_clipboardSource == "Local" && !pasteToLocal) || (_clipboardSource == "Remote" && pasteToLocal))
        {
            await ShowAlertAsync(
                "Cross-Pane Paste Disabled",
                "Please use the Upload and Download buttons in the toolbar to transfer files between your computer and the server.");
            return;
        }

        if (pasteToLocal)
        {
            if (string.IsNullOrEmpty(_currentLocalPath)) return;

            await PerformTransferAsync(_isCut ? $"Moving {_clipboardFiles.Count} item(s)..." : $"Copying {_clipboardFiles.Count} item(s)...", async () =>
            {
                foreach (var item in _clipboardFiles)
                {
                    string target = Path.Combine(_currentLocalPath, item.Name);
                    if (item.FullPath == target) continue;
                    if (item.IsDirectory && IsSameOrSubPath(target, item.FullPath, '\\')) continue;

                    if (File.Exists(target) || Directory.Exists(target))
                    {
                        if (!await ConfirmOverwriteAsync(item.Name)) continue;
                        if (Directory.Exists(target)) Directory.Delete(target, true);
                        else File.Delete(target);
                    }

                    if (_isCut)
                    {
                        if (item.IsDirectory) Directory.Move(item.FullPath, target);
                        else File.Move(item.FullPath, target);
                    }
                    else
                    {
                        if (item.IsDirectory) CopyDirectoryLocal(item.FullPath, target);
                        else File.Copy(item.FullPath, target, true);
                    }
                }
            });
            if (!_isClosed) LoadLocalDirectory(_currentLocalPath);
        }
        else
        {
            if (!_sftpService.IsConnected) return;

            string targetDir = _currentRemotePath == "/" ? "" : _currentRemotePath;
            await PerformTransferAsync(_isCut ? $"Moving {_clipboardFiles.Count} item(s)..." : $"Copying {_clipboardFiles.Count} item(s)...", async () =>
            {
                string listPath = string.IsNullOrEmpty(targetDir) ? "/" : targetDir;
                var existingRemote = _sftpService.List(listPath).ToList();

                foreach (var item in _clipboardFiles)
                {
                    string target = $"{targetDir}/{item.Name}";
                    if (item.FullPath == target) continue;
                    if (item.IsDirectory && IsSameOrSubPath(target, item.FullPath, '/')) continue;

                    var conflict = existingRemote.FirstOrDefault(x => x.Name == item.Name);
                    if (conflict != null)
                    {
                        if (!await ConfirmOverwriteAsync(item.Name)) continue;
                        _sftpService.Delete(target, conflict.IsDirectory);
                    }

                    if (_isCut)
                    {
                        _sftpService.Rename(item.FullPath, target);
                    }
                    else
                    {
                        if (item.IsDirectory) CopyDirectoryRemote(item.FullPath, target);
                        else CopyFileRemote(item.FullPath, target);
                    }
                }
            });
            if (!_isClosed) LoadRemoteDirectory(_currentRemotePath);
        }

        if (_isCut)
        {
            _clipboardFiles.Clear();
            _isCut = false;
        }
        if (!_isClosed) UpdateToolbarButtonsState();
    }

    private void CopyDirectoryLocal(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), true);

        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectoryLocal(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    private void CopyFileRemote(string sourceRemote, string destRemote)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            _sftpService.Download(sourceRemote, tempFile);
            _sftpService.Upload(tempFile, destRemote);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private void CopyDirectoryRemote(string sourceRemote, string destRemote)
    {
        try { _sftpService.CreateDirectory(destRemote); } catch { /* Ignore if exists */ }

        foreach (var item in _sftpService.List(sourceRemote))
        {
            if (item.Name == "." || item.Name == "..") continue;

            string newSource = $"{sourceRemote}/{item.Name}";
            string newDest = $"{destRemote}/{item.Name}";

            if (item.IsDirectory) CopyDirectoryRemote(newSource, newDest);
            else CopyFileRemote(newSource, newDest);
        }
    }

    // --- Core Utilities ---
    private async Task<bool> ConfirmOverwriteAsync(string itemName)
    {
        if (_isClosed) return false;

        var tcs = new TaskCompletionSource<bool>();

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosed || this.Content?.XamlRoot == null)
            {
                tcs.SetResult(false);
                return;
            }

            var dialog = new ContentDialog
            {
                Title = "Confirm Replace",
                Content = $"An item named '{itemName}' already exists at the destination.\n\nDo you want to replace it? This will permanently delete the existing item.",
                PrimaryButtonText = "Replace",
                CloseButtonText = "Skip",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.Content.XamlRoot
            };

            try
            {
                var result = await dialog.ShowAsync();
                tcs.SetResult(result == ContentDialogResult.Primary);
            }
            catch
            {
                tcs.SetResult(false);
            }
        });

        return await tcs.Task;
    }

    // --- Cancellation & Progress Handlers ---

    private System.Threading.CancellationTokenSource? _cancellationTokenSource;
    private bool _isPaused = false;

    private void CancelProgress_Click(object sender, RoutedEventArgs e)
    {
        _isPaused = false;
        _cancellationTokenSource?.Cancel();
        PauseProgressButton.IsEnabled = false;
        CancelProgressButton.IsEnabled = false;
        CancelProgressButton.Content = "Cancelling...";
    }

    private async Task PerformCancellableTaskAsync(string message, Func<System.Threading.CancellationToken, Task> work)
    {
        ProgressText.Text = message;
        ProgressFileText.Text = "";
        ProgressFileText.Visibility = Visibility.Collapsed;
        ProgressDetailsText.Text = "";
        ProgressDetailsText.Visibility = Visibility.Collapsed;
        ProgressPercentText.Text = "";
        ProgressPercentText.Visibility = Visibility.Collapsed;

        // Searches support Cancel only (no Pause or Close)
        TransferProgressBar.IsIndeterminate = true;
        TransferProgressBar.Value = 0;
        _isPaused = false;

        CloseProgressButton.Visibility = Visibility.Collapsed;
        PauseProgressButton.Visibility = Visibility.Collapsed;
        CancelProgressButton.Visibility = Visibility.Visible;
        CancelProgressButton.IsEnabled = true;
        CancelProgressButton.Content = "Cancel";

        using (_cancellationTokenSource = new System.Threading.CancellationTokenSource())
        {
            var token = _cancellationTokenSource.Token;
            var workTask = Task.Run(async () =>
            {
                try
                {
                    await work(token);
                }
                catch (OperationCanceledException)
                {
                    // Caught inside user code so Just My Code does not break on the Task boundary
                }
            });
            var delayTask = Task.Delay(500, token);

            if (await Task.WhenAny(workTask, delayTask) == delayTask && !_isClosed)
            {
                ProgressOverlay.Visibility = Visibility.Visible;
            }

            try
            {
                await workTask;
            }
            catch (OperationCanceledException)
            {
                // Silently swallow cancellation
            }
            catch (Exception ex)
            {
                if (!_isClosed && this.Content?.XamlRoot != null)
                {
                    var dialog = new ContentDialog
                    {
                        Title = "Error",
                        Content = ex.Message,
                        CloseButtonText = "OK",
                        XamlRoot = this.Content.XamlRoot
                    };
                    await dialog.ShowAsync();
                }
            }
            finally
            {
                if (!_isClosed)
                {
                    ProgressOverlay.Visibility = Visibility.Collapsed;
                    CancelProgressButton.Visibility = Visibility.Collapsed;
                    PauseProgressButton.Visibility = Visibility.Collapsed;
                }
                _cancellationTokenSource = null;
            }
        }
    }

    public void UpdateProgress(double percentage, string details = "")
    {
        if (_isClosed) return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;

            TransferProgressBar.IsIndeterminate = false;
            TransferProgressBar.Value = percentage;

            ProgressPercentText.Text = $"{percentage:F0}%";
            ProgressPercentText.Visibility = Visibility.Visible;
            ProgressDetailsText.Visibility = Visibility.Visible;

            if (!string.IsNullOrEmpty(details))
            {
                int parenIdx = details.LastIndexOf(" (");
                if (parenIdx > 0 && details.EndsWith(")"))
                {
                    ProgressFileText.Text = details.Substring(0, parenIdx);
                    ProgressFileText.Visibility = Visibility.Visible;
                    ProgressDetailsText.Text = details.Substring(parenIdx + 2, details.Length - parenIdx - 3);
                }
                else
                {
                    ProgressFileText.Visibility = Visibility.Collapsed;
                    ProgressDetailsText.Text = details;
                }
            }
            else
            {
                ProgressFileText.Visibility = Visibility.Collapsed;
                ProgressDetailsText.Text = $"{percentage:F0}% Complete";
            }
        });
    }

    private void PauseProgress_Click(object sender, RoutedEventArgs e)
    {
        _isPaused = !_isPaused;
        PauseProgressButton.Content = _isPaused ? "Resume" : "Pause";
        ProgressDetailsText.Visibility = Visibility.Visible;

        if (_isPaused)
        {
            TransferProgressBar.IsIndeterminate = false;
            ProgressDetailsText.Text = "Transfer paused...";
        }
        else
        {
            if (TransferProgressBar.Value == 0) TransferProgressBar.IsIndeterminate = true;
            ProgressDetailsText.Text = "Transferring...";
        }
    }

    private void CloseProgress_Click(object sender, RoutedEventArgs e)
    {
        _isPaused = false;
        _cancellationTokenSource?.Cancel();
        ProgressOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task PerformTransferAsync(string message, Func<Task> work)
    {
        if (_isClosed) return;

        ProgressText.Text = message;
        ProgressDetailsText.Text = "";
        ProgressDetailsText.Visibility = Visibility.Collapsed;

        // Reset UI State for the progress bar
        TransferProgressBar.IsIndeterminate = true;
        TransferProgressBar.Value = 0;
        _isPaused = false;

        // Transfers support Pause/Resume and Cancel only
        CloseProgressButton.Visibility = Visibility.Collapsed;
        PauseProgressButton.Content = "Pause";
        PauseProgressButton.Visibility = Visibility.Visible;
        PauseProgressButton.IsEnabled = true;
        CancelProgressButton.Visibility = Visibility.Visible;
        CancelProgressButton.IsEnabled = true;
        CancelProgressButton.Content = "Cancel";

        using (_cancellationTokenSource = new System.Threading.CancellationTokenSource())
        {
            var token = _cancellationTokenSource.Token;
            var workTask = Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException)
                {
                    // Caught inside user code so Just My Code does not break on the Task boundary
                }
            });
            var delayTask = Task.Delay(500, token);

            if (await Task.WhenAny(workTask, delayTask) == delayTask && !_isClosed)
            {
                ProgressOverlay.Visibility = Visibility.Visible;
            }

            try
            {
                await workTask;
            }
            catch (OperationCanceledException)
            {
                // Silently swallow cancellation
            }
            catch (Exception ex)
            {
                if (!_isClosed && this.Content?.XamlRoot != null)
                {
                    var dialog = new ContentDialog
                    {
                        Title = "Error",
                        Content = ex.Message,
                        CloseButtonText = "OK",
                        XamlRoot = this.Content.XamlRoot
                    };
                    await dialog.ShowAsync();
                }
            }
            finally
            {
                if (!_isClosed)
                {
                    ProgressOverlay.Visibility = Visibility.Collapsed;
                    CancelProgressButton.Visibility = Visibility.Collapsed;
                    PauseProgressButton.Visibility = Visibility.Collapsed;
                }
                _cancellationTokenSource = null;
            }
        }
    }

    private Task PerformTransferAsync(string message, Action work)
    {
        return PerformTransferAsync(message, () =>
        {
            work();
            return Task.CompletedTask;
        });
    }

    private void SftpWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _typeToFindTimer.Stop();
        try { _cancellationTokenSource?.Cancel(); } catch { }
        _sftpService.Dispose();
        _activeJumpTunnel?.Dispose();
    }

    // --- Context Menu Handlers ---

    private void FileList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not ListView listView) return;

        bool isLocal = listView == LocalFileList;
        SetActivePane(isLocal);

        if (e.OriginalSource is FrameworkElement element && element.DataContext is FileItem item)
        {
            if (!listView.SelectedItems.Contains(item))
            {
                listView.SelectedItem = item;
            }
        }
        else
        {
            listView.SelectedItems.Clear();
        }

        bool isConnected = _sftpService.IsConnected;
        bool canModifyActivePane = isLocal ? !string.IsNullOrEmpty(_currentLocalPath) : isConnected;
        string activePaneName = isLocal ? "Local" : "Remote";

        var validSelected = listView.SelectedItems.OfType<FileItem>()
                                    .Where(x => x.Name != "..")
                                    .ToList();

        bool hasSelection = validSelected.Count > 0;
        bool hasFilesSelected = validSelected.Any(x => !x.IsDirectory);
        bool hasFoldersSelected = validSelected.Any(x => x.IsDirectory);

        ContextCutButton.IsEnabled = canModifyActivePane && hasSelection;
        ContextCopyButton.IsEnabled = canModifyActivePane && hasSelection;
        ContextPasteButton.IsEnabled = canModifyActivePane && _clipboardFiles.Count > 0 && _clipboardSource == activePaneName;
        ContextRenameButton.IsEnabled = canModifyActivePane && validSelected.Count == 1;
        ContextDeleteButton.IsEnabled = canModifyActivePane && hasSelection;

        ContextOpenButton.IsEnabled = validSelected.Count == 1;
        ContextNewFolderButton.IsEnabled = canModifyActivePane;

        ContextDownloadButton.IsEnabled = !isLocal && isConnected && hasSelection;
        ContextUploadButton.IsEnabled = isLocal && isConnected && !string.IsNullOrEmpty(_currentLocalPath) && hasSelection;
        ContextResumeButton.IsEnabled = isConnected && hasFilesSelected;

        ContextSearchButton.IsEnabled = isLocal || isConnected;
        ContextCalculateSizeButton.IsEnabled = canModifyActivePane && hasFoldersSelected;

        var showOptions = new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = e.GetPosition(listView),
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft
        };

        FileContextMenu.ShowAt(listView, showOptions);
    }

    private void ContextCut_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        CopySelected(activeList, _isLocalFocused, isCut: true);
    }

    private void ContextCopy_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        CopySelected(activeList, _isLocalFocused, isCut: false);
    }

    private void ContextPaste_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        PasteClipboard(_isLocalFocused);
    }

    private void ContextDelete_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        Delete_Click(this, new RoutedEventArgs());
    }

    private void ContextNewFolder_Click(object sender, RoutedEventArgs e)
    {
        // 1. Hide the menu to release focus
        FileContextMenu.Hide();

        // 2. Trigger your existing new folder logic
        NewFolder_Click(sender, e);
    }
    private async void ContextOpen_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();

        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        if (activeList.SelectedItems.Count != 1 ||
            activeList.SelectedItem is not FileItem selected ||
            selected.Name == ".." ||
            selected.IsEditing)
        {
            return;
        }

        if (selected.IsDirectory)
        {
            if (_isLocalFocused)
            {
                LoadLocalDirectory(selected.FullPath);
            }
            else if (!string.IsNullOrEmpty(selected.FullPath))
            {
                _ = Task.Run(() => LoadRemoteDirectory(selected.FullPath));
            }
        }
        else
        {
            await OpenFileAsync(selected, isLocal: _isLocalFocused);
        }
    }

    private void F2_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextBoxFocused()) return;
        ContextRename_Click(sender, new RoutedEventArgs());
        args.Handled = true;
    }

    private async void TriggerRename(ListView activeList, FileItem selected)
    {
        selected.IsEditing = true;
        await Task.Delay(50);

        if (activeList.ContainerFromItem(selected) is ListViewItem container)
        {
            var tb = FindVisualChild<TextBox>(container);
            if (tb != null)
            {
                tb.Focus(FocusState.Programmatic);
                tb.SelectAll();
            }
        }
    }

    private void ContextRename_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        var selected = activeList.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").FirstOrDefault();

        if (selected != null)
        {
            TriggerRename(activeList, selected);
        }
    }

    private async void RenameTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox tb || tb.DataContext is not FileItem item) return;

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            if (item.IsNewFolder) await CommitNewFolder(tb, item);
            else await CommitRename(tb, item);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            if (item.IsNewFolder) CancelNewFolder(item);
            else CancelRename(tb, item);
        }
    }

    private async void RenameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is FileItem item)
        {
            if (item.IsNewFolder) await CommitNewFolder(tb, item);
            else await CommitRename(tb, item);
        }
    }

    private void CancelRename(TextBox tb, FileItem item)
    {
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        activeList.Focus(FocusState.Pointer);
        item.IsEditing = false;
        tb.Text = item.Name;
    }

    private async Task CommitRename(TextBox tb, FileItem item)
    {
        if (!item.IsEditing) return;

        // LOCK: Instantly disable editing mode to prevent LostFocus from triggering a duplicate save
        item.IsEditing = false;

        string rawName = tb.Text.Trim();
        string newName = SanitizeFileName(rawName);

        if (rawName != newName)
        {
            await ShowInvalidCharacterWarningAsync(rawName);
        }

        if (string.IsNullOrWhiteSpace(newName) || newName == item.Name)
        {
            CancelRename(tb, item);
            return;
        }

        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        activeList.Focus(FocusState.Pointer);

        try
        {
            bool isLocalItem = _localFiles.Contains(item);

            if (isLocalItem)
            {
                string baseDir = Path.GetDirectoryName(item.FullPath) ?? _currentLocalPath;
                string newPath = Path.Combine(baseDir, newName);

                if (File.Exists(newPath) || Directory.Exists(newPath))
                {
                    if (!await ConfirmOverwriteAsync(newName))
                    {
                        CancelRename(tb, item);
                        return;
                    }
                    if (Directory.Exists(newPath)) Directory.Delete(newPath, true);
                    else File.Delete(newPath);
                }

                if (item.IsDirectory) Directory.Move(item.FullPath, newPath);
                else File.Move(item.FullPath, newPath);

                LoadLocalDirectory(_currentLocalPath);
            }
            else
            {
                string targetDir = _currentRemotePath == "/" ? "" : _currentRemotePath;
                string newPath = $"{targetDir}/{newName}";

                await PerformTransferAsync($"Renaming to {newName}...", async () =>
                {
                    string listPath = string.IsNullOrEmpty(targetDir) ? "/" : targetDir;
                    var existingRemote = _sftpService.List(listPath).ToList();
                    var conflict = existingRemote.FirstOrDefault(x => x.Name == newName);

                    if (conflict != null)
                    {
                        if (!await ConfirmOverwriteAsync(newName)) return;
                        _sftpService.Delete(newPath, conflict.IsDirectory);
                    }

                    _sftpService.Rename(item.FullPath, newPath);
                });

                LoadRemoteDirectory(_currentRemotePath);
            }
        }
        catch (Exception ex)
        {
            CancelRename(tb, item);
            if (this.Content?.XamlRoot != null)
            {
                var errDlg = new ContentDialog { Title = "Error", Content = ex.Message, CloseButtonText = "OK", XamlRoot = this.Content.XamlRoot };
                await errDlg.ShowAsync();
            }
        }
    }

    private void CancelNewFolder(FileItem item)
    {
        item.IsEditing = false;
        if (_localFiles.Contains(item)) _localFiles.Remove(item);
        if (_remoteFiles.Contains(item)) _remoteFiles.Remove(item);
    }

    private async Task CommitNewFolder(TextBox tb, FileItem item)
    {
        if (_isClosed || !item.IsEditing) return;

        // LOCK: Instantly disable editing mode to prevent LostFocus from triggering a duplicate save
        item.IsEditing = false;

        string rawName = tb.Text.Trim();
        string newName = SanitizeFileName(rawName);

        if (rawName != newName)
        {
            await ShowInvalidCharacterWarningAsync(rawName);
            if (_isClosed) return;
        }

        if (string.IsNullOrWhiteSpace(newName))
        {
            CancelNewFolder(item);
            return;
        }

        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;
        activeList.Focus(FocusState.Pointer);
        item.IsNewFolder = false;
        item.Name = newName;

        try
        {
            if (_isLocalFocused)
            {
                if (string.IsNullOrEmpty(_currentLocalPath))
                {
                    CancelNewFolder(item);
                    return;
                }

                string targetDir = Path.Combine(_currentLocalPath, newName);
                if (Directory.Exists(targetDir) || File.Exists(targetDir))
                {
                    CancelNewFolder(item);
                    await ShowAlertAsync("Error", $"An item named '{newName}' already exists.");
                    return;
                }

                Directory.CreateDirectory(targetDir);
                if (!_isClosed) LoadLocalDirectory(_currentLocalPath);
            }
            else
            {
                if (!_sftpService.IsConnected)
                {
                    CancelNewFolder(item);
                    return;
                }

                // 1. Check if the folder already exists in our current remote file list
                var conflict = _remoteFiles.FirstOrDefault(x => string.Equals(x.Name, newName, StringComparison.OrdinalIgnoreCase) && x != item);
                if (conflict != null)
                {
                    CancelNewFolder(item);
                    await ShowAlertAsync("Error", $"An item named '{newName}' already exists on the server.");
                    return;
                }

                string targetDir = _currentRemotePath == "/" ? $"/{newName}" : $"{_currentRemotePath}/{newName}";

                await PerformTransferAsync($"Creating folder {newName}...", () =>
                {
                    _sftpService.CreateDirectory(targetDir);
                });
                if (!_isClosed) LoadRemoteDirectory(_currentRemotePath);
            }
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            CancelNewFolder(item);
            await ShowAlertAsync("Error", ex.Message);
        }
    }

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild) return typedChild;
            var result = FindVisualChild<T>(child);
            if (result != null) return result;
        }
        return null;
    }

    // --- Click Tracking Logic ---

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _lastSelectionTime = DateTime.Now;
        UpdateToolbarButtonsState();
    }

    private void FileList_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not ListView listView) return;

        if (e.OriginalSource is FrameworkElement element && element.DataContext is FileItem item)
        {
            if (listView.SelectedItems.Count == 1 && listView.SelectedItem == item && item.Name != "..")
            {
                var timeSinceSelection = (DateTime.Now - _lastSelectionTime).TotalMilliseconds;

                if (timeSinceSelection > 500)
                {
                    _potentialRenameItem = item;
                    _awaitingDoubleTap = true;

                    var dispatcher = this.DispatcherQueue;
                    Task.Run(async () =>
                    {
                        await Task.Delay(300);
                        dispatcher.TryEnqueue(() =>
                        {
                            if (_awaitingDoubleTap && _potentialRenameItem == item && !item.IsEditing)
                            {
                                TriggerRename(listView, item);
                            }
                            _awaitingDoubleTap = false;
                            _potentialRenameItem = null;
                        });
                    });
                }
            }
            return;
        }

        listView.SelectedItems.Clear();
    }

    private async Task OpenFileAsync(FileItem file, bool isLocal)
    {
        try
        {
            string pathToOpen = file.FullPath;

            // If it's a remote file, we must download it to the Windows Temp folder first
            if (!isLocal)
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "ScarpaSFTP");
                Directory.CreateDirectory(tempDir);
                pathToOpen = Path.Combine(tempDir, file.Name);

                bool success = true;
                await PerformTransferAsync($"Downloading {file.Name} to open...", () =>
                {
                    var token = _cancellationTokenSource?.Token ?? CancellationToken.None;
                    var callback = CreateTransferProgressCallback("Downloading", file.Name, file.Size, 0, file.Size, token);
                    try
                    {
                        _sftpService.Download(file.FullPath, pathToOpen, callback, token);
                    }
                    catch (OperationCanceledException)
                    {
                        success = false;
                        try { if (File.Exists(pathToOpen)) File.Delete(pathToOpen); } catch { }
                        throw;
                    }
                    catch
                    {
                        success = false;
                        throw;
                    }
                });

                if (!success || _isClosed || !File.Exists(pathToOpen)) return;
            }

            // UseShellExecute = true tells Windows to look up the default associated application
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = pathToOpen,
                UseShellExecute = true
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Fires if Windows strictly refuses to open the file due to zero associations
            if (this.Content?.XamlRoot != null)
            {
                var dialog = new ContentDialog
                {
                    Title = "Cannot Open File",
                    Content = $"There is no default application installed to open '{Path.GetExtension(file.Name)}' files.",
                    CloseButtonText = "OK",
                    XamlRoot = this.Content.XamlRoot
                };
                await dialog.ShowAsync();
            }
        }
        catch (Exception ex)
        {
            if (this.Content?.XamlRoot != null)
            {
                var dialog = new ContentDialog
                {
                    Title = "Error",
                    Content = $"Failed to open file: {ex.Message}",
                    CloseButtonText = "OK",
                    XamlRoot = this.Content.XamlRoot
                };
                await dialog.ShowAsync();
            }
        }
    }

    private async void LocalFileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        _awaitingDoubleTap = false;
        if (LocalFileList.SelectedItem is FileItem selected && !selected.IsEditing)
        {
            if (selected.IsDirectory) LoadLocalDirectory(selected.FullPath);
            else await OpenFileAsync(selected, isLocal: true);
        }
    }

    private async void RemoteFileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        _awaitingDoubleTap = false;
        if (RemoteFileList.SelectedItem is FileItem selected && !selected.IsEditing)
        {
            if (selected.IsDirectory && selected.FullPath != null)
                _ = Task.Run(() => LoadRemoteDirectory(selected.FullPath));
            else
                await OpenFileAsync(selected, isLocal: false);
        }
    }

    // --- Drag and Drop Handlers ---
    private void FileList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (sender is not ListView listView) return;
        _dragSource = listView == LocalFileList ? "Local" : "Remote";

        _draggedFiles = e.Items.OfType<FileItem>().Where(x => x.Name != "..").ToList();

        if (_draggedFiles.Count == 0)
        {
            e.Cancel = true;
        }
    }

    private FileItem? GetFolderUnderMouse(ListView listView, DragEventArgs e)
    {
        var pos = e.GetPosition(listView);

        foreach (var item in listView.Items)
        {
            if (item is FileItem fileItem && fileItem.IsDirectory)
            {
                if (listView.ContainerFromItem(item) is ListViewItem lvi)
                {
                    try
                    {
                        var transform = lvi.TransformToVisual(listView);
                        var bounds = transform.TransformBounds(new Windows.Foundation.Rect(0, 0, lvi.ActualWidth, lvi.ActualHeight));

                        if (bounds.Contains(pos))
                        {
                            return fileItem;
                        }
                    }
                    catch { }
                }
            }
        }
        return null;
    }

    private void FileList_DragOver(object sender, DragEventArgs e)
    {
        if (sender is not ListView listView || _draggedFiles.Count == 0) return;

        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;

        FileItem? targetFolder = GetFolderUnderMouse(listView, e);

        if (_currentHighlightedFolder != targetFolder)
        {
            ClearDropHighlight();
            if (targetFolder != null)
            {
                _currentHighlightedFolder = targetFolder;
                _currentHighlightedFolder.IsDropHighlight = true;
            }
        }

        string dropTarget = listView == LocalFileList ? "Local" : "Remote";
        e.AcceptedOperation = _dragSource != dropTarget
            ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
            : Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
    }

    private void ClearDropHighlight()
    {
        if (_currentHighlightedFolder != null)
        {
            _currentHighlightedFolder.IsDropHighlight = false;
            _currentHighlightedFolder = null;
        }
    }

    private void FileList_DragLeave(object sender, DragEventArgs e)
    {
        ClearDropHighlight();
    }

    private async Task ExecuteDropTransferAsync(string dragSource, string dropTarget, string finalDest)
    {
        try
        {
            if (_isClosed) return;

            if (dragSource == "Local" && dropTarget == "Remote")
            {
                if (!_sftpService.IsConnected) return;
                await PerformTransferAsync($"Uploading {_draggedFiles.Count} item(s)...", async () =>
                {
                    var token = _cancellationTokenSource?.Token ?? CancellationToken.None;
                    string listPath = string.IsNullOrEmpty(finalDest) ? "/" : finalDest;
                    var existingRemote = _sftpService.List(listPath).ToList();

                    foreach (var file in _draggedFiles)
                    {
                        if (token.IsCancellationRequested) break;
                        var conflict = existingRemote.FirstOrDefault(x => x.Name == file.Name);
                        if (conflict != null)
                        {
                            if (!await ConfirmOverwriteAsync(file.Name)) continue;
                            _sftpService.Delete($"{finalDest}/{file.Name}", conflict.IsDirectory);
                        }
                        UploadRecursive(file.FullPath, $"{finalDest}/{file.Name}", token);
                    }
                });
                if (!_isClosed) LoadRemoteDirectory(_currentRemotePath);
            }
            else if (dragSource == "Remote" && dropTarget == "Local")
            {
                if (string.IsNullOrEmpty(finalDest)) return;
                await PerformTransferAsync($"Downloading {_draggedFiles.Count} item(s)...", async () =>
                {
                    var token = _cancellationTokenSource?.Token ?? CancellationToken.None;
                    foreach (var file in _draggedFiles)
                    {
                        if (token.IsCancellationRequested) break;
                        string target = Path.Combine(finalDest, file.Name);
                        if (File.Exists(target) || Directory.Exists(target))
                        {
                            if (!await ConfirmOverwriteAsync(file.Name)) continue;
                            if (Directory.Exists(target)) Directory.Delete(target, true);
                            else File.Delete(target);
                        }
                        DownloadRecursive(file.FullPath, target, file.IsDirectory, file.Size, token);
                    }
                });
                if (!_isClosed) LoadLocalDirectory(_currentLocalPath);
            }
            else if (dragSource == "Local" && dropTarget == "Local")
            {
                if (string.IsNullOrEmpty(finalDest)) return;
                await PerformTransferAsync($"Moving {_draggedFiles.Count} item(s)...", async () =>
                {
                    foreach (var file in _draggedFiles)
                    {
                        string dest = Path.Combine(finalDest, file.Name);
                        if (file.FullPath == dest) continue;
                        if (file.IsDirectory && IsSameOrSubPath(dest, file.FullPath, '\\')) continue;

                        if (File.Exists(dest) || Directory.Exists(dest))
                        {
                            if (!await ConfirmOverwriteAsync(file.Name)) continue;
                            if (Directory.Exists(dest)) Directory.Delete(dest, true);
                            else File.Delete(dest);
                        }

                        if (file.IsDirectory) Directory.Move(file.FullPath, dest);
                        else File.Move(file.FullPath, dest);
                    }
                });
                if (!_isClosed) LoadLocalDirectory(_currentLocalPath);
            }
            else if (dragSource == "Remote" && dropTarget == "Remote")
            {
                if (!_sftpService.IsConnected) return;
                await PerformTransferAsync($"Moving {_draggedFiles.Count} item(s)...", async () =>
                {
                    string listPath = string.IsNullOrEmpty(finalDest) ? "/" : finalDest;
                    var existingRemote = _sftpService.List(listPath).ToList();

                    foreach (var file in _draggedFiles)
                    {
                        string dest = $"{finalDest}/{file.Name}";
                        if (file.FullPath == dest) continue;
                        if (file.IsDirectory && IsSameOrSubPath(dest, file.FullPath, '/')) continue;

                        var conflict = existingRemote.FirstOrDefault(x => x.Name == file.Name);
                        if (conflict != null)
                        {
                            if (!await ConfirmOverwriteAsync(file.Name)) continue;
                            _sftpService.Delete(dest, conflict.IsDirectory);
                        }
                        _sftpService.Rename(file.FullPath, dest);
                    }
                });
                if (!_isClosed) LoadRemoteDirectory(_currentRemotePath);
            }
        }
        finally
        {
            _draggedFiles.Clear();
        }
    }
    
    private async void FileList_Drop(object sender, DragEventArgs e)
    {
        if (_isClosed || sender is not ListView listView) return;
        string dropTarget = listView == LocalFileList ? "Local" : "Remote";

        FileItem? targetFolder = GetFolderUnderMouse(listView, e);
        ClearDropHighlight();
        if (_draggedFiles.Count == 0) return;

        string finalDest;
        if (dropTarget == "Local")
        {
            finalDest = targetFolder != null ? targetFolder.FullPath : _currentLocalPath;
            if (string.IsNullOrEmpty(finalDest)) return;
        }
        else
        {
            if (!_sftpService.IsConnected) return;
            string baseTarget = _currentRemotePath == "/" ? "" : _currentRemotePath;
            finalDest = targetFolder != null ? targetFolder.FullPath : baseTarget;
        }

        await ExecuteDropTransferAsync(_dragSource, dropTarget, finalDest);
    }

    private void UpdateBreadcrumbs(StackPanel container, string path, bool isLocal)
    {
        container.Children.Clear();
        double breadcrumbFontSize = 16.0;

        if (isLocal && string.IsNullOrEmpty(path))
        {
            var pcBtn = new HyperlinkButton
            {
                Content = "This PC",
                Padding = new Thickness(4, 2, 4, 2),
                MinHeight = 0,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
                FontSize = breadcrumbFontSize,
                Tag = ""
            };
            ConfigureBreadcrumbButton(pcBtn, "", isLocal);
            container.Children.Add(pcBtn);
            return;
        }

        if (string.IsNullOrEmpty(path)) return;

        char separator = isLocal ? '\\' : '/';
        string[] parts = path.Split(separator, StringSplitOptions.RemoveEmptyEntries);

        string currentPath = "";
        if (isLocal && path.StartsWith("\\\\")) currentPath = "\\\\";
        if (!isLocal && path.StartsWith("/"))
        {
            currentPath = "/";
            var rootBtn = new HyperlinkButton
            {
                Content = "/",
                Padding = new Thickness(4, 2, 4, 2),
                MinHeight = 0,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
                FontSize = breadcrumbFontSize,
                Tag = "/"
            };
            ConfigureBreadcrumbButton(rootBtn, "/", isLocal);
            container.Children.Add(rootBtn);

            if (parts.Length == 0) return;

            container.Children.Add(new TextBlock
            {
                Text = "/",
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0),
                FontSize = breadcrumbFontSize
            });
        }

        if (parts.Length == 0)
        {
            var rootBtn = new HyperlinkButton
            {
                Content = "\\",
                Padding = new Thickness(4, 2, 4, 2),
                MinHeight = 0,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
                FontSize = breadcrumbFontSize,
                Tag = isLocal ? "C:\\" : "/"
            };
            ConfigureBreadcrumbButton(rootBtn, rootBtn.Tag?.ToString() ?? "", isLocal);
            container.Children.Add(rootBtn);
            return;
        }

        for (int i = 0; i < parts.Length; i++)
        {
            currentPath += parts[i];

            string targetPath = currentPath;
            if (isLocal && targetPath.EndsWith(":")) targetPath += "\\";

            var btn = new HyperlinkButton
            {
                Content = parts[i],
                Padding = new Thickness(4, 2, 4, 2),
                MinHeight = 0,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
                FontSize = breadcrumbFontSize,
                Tag = targetPath
            };

            ConfigureBreadcrumbButton(btn, targetPath, isLocal);
            container.Children.Add(btn);

            if (i < parts.Length - 1)
            {
                container.Children.Add(new TextBlock
                {
                    Text = separator.ToString(),
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0),
                    FontSize = breadcrumbFontSize
                });
                currentPath += separator.ToString();
            }
        }
    }

    private void ConfigureBreadcrumbButton(HyperlinkButton btn, string targetPath, bool isLocal)
    {
        btn.Click += (s, e) =>
        {
            if (isLocal) LoadLocalDirectory(targetPath);
            else Task.Run(() => LoadRemoteDirectory(targetPath));
        };

        // --- NEW: Prevent the tap from bubbling up to the Border (which triggers edit mode) ---
        btn.Tapped += (s, e) => e.Handled = true;

        btn.AllowDrop = true;
        string dropTarget = isLocal ? "Local" : "Remote";

        btn.DragOver += (s, e) =>
        {
            if (_draggedFiles.Count == 0) return;
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;

            e.AcceptedOperation = _dragSource != dropTarget
                ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
                : Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;

            btn.Foreground = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
        };

        btn.DragLeave += (s, e) =>
        {
            btn.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
        };

        btn.Drop += async (s, e) =>
        {
            btn.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            if (_draggedFiles.Count == 0) return;

            string finalDest = targetPath;
            if (!isLocal && targetPath == "/") finalDest = "";

            await ExecuteDropTransferAsync(_dragSource, dropTarget, finalDest);
        };
    }
        
    private void Header_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            _headerRightClickedLocal = ReferenceEquals(element, LocalHeaderDate.Parent);
            HeaderContextMenu.ShowAt(element, e.GetPosition(element));
        }
    }

    private void SizeAllColumnsToFit_Click(object sender, RoutedEventArgs e)
    {
        var items = _headerRightClickedLocal ? _localFiles : _remoteFiles;

        double maxName = items.Any() ? items.Max(x => x.Name.Length) : 0;
        double maxDate = items.Any() ? items.Max(x => x.FormattedDate.Length) : 0;
        double maxType = items.Any() ? items.Max(x => x.Type.Length) : 0;
        double maxSize = items.Any() ? items.Max(x => x.FormattedSize.Length) : 0;

        double nameWidth = Math.Clamp((maxName * 8.0) + 56, 120, 420);
        double dateWidth = Math.Max(115, (maxDate * 7.5) + 24);
        double typeWidth = Math.Max(80, (maxType * 7.5) + 24);
        double sizeWidth = Math.Max(75, (maxSize * 7.5) + 24);

        if (_headerRightClickedLocal)
        {
            LocalNameColWidth = nameWidth;
            LocalDateColWidth = dateWidth;
            LocalTypeColWidth = typeWidth;
            LocalSizeColWidth = sizeWidth;
        }
        else
        {
            RemoteNameColWidth = nameWidth;
            RemoteDateColWidth = dateWidth;
            RemoteTypeColWidth = typeWidth;
            RemoteSizeColWidth = sizeWidth;
        }
    }

    private void ToggleColumn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem item)
        {
            if (item.Name == "MenuToggleDate") _showDateCol = item.IsChecked;
            if (item.Name == "MenuToggleType") _showTypeCol = item.IsChecked;
            if (item.Name == "MenuToggleSize") _showSizeCol = item.IsChecked;

            var dateVis = _showDateCol ? Visibility.Visible : Visibility.Collapsed;
            LocalHeaderDate.Visibility = dateVis;
            RemoteHeaderDate.Visibility = dateVis;

            var typeVis = _showTypeCol ? Visibility.Visible : Visibility.Collapsed;
            LocalHeaderType.Visibility = typeVis;
            RemoteHeaderType.Visibility = typeVis;

            var sizeVis = _showSizeCol ? Visibility.Visible : Visibility.Collapsed;
            LocalHeaderSize.Visibility = sizeVis;
            RemoteHeaderSize.Visibility = sizeVis;

            foreach (var file in _localFiles)
            {
                file.ShowDate = _showDateCol; file.ShowType = _showTypeCol; file.ShowSize = _showSizeCol;
            }
            foreach (var file in _remoteFiles)
            {
                file.ShowDate = _showDateCol; file.ShowType = _showTypeCol; file.ShowSize = _showSizeCol;
            }
        }
    }

    // --- Local Address Bar Logic ---

    private void LocalAddressBar_Tapped(object sender, TappedRoutedEventArgs e)
    {
        LocalPathContainer.Visibility = Visibility.Collapsed;
        LocalPathInput.Visibility = Visibility.Visible;
        LocalPathInput.Text = _currentLocalPath;
        LocalPathInput.Focus(FocusState.Programmatic);
        LocalPathInput.SelectAll();
    }

    private void LocalPathInput_LostFocus(object sender, RoutedEventArgs e)
    {
        LocalPathInput.Visibility = Visibility.Collapsed;
        LocalPathContainer.Visibility = Visibility.Visible;
    }

    private void LocalPathInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            string newPath = LocalPathInput.Text.Trim();

            LocalPathInput.Visibility = Visibility.Collapsed;
            LocalPathContainer.Visibility = Visibility.Visible;

            if (newPath != "")
            {
                newPath = newPath.Replace('/', '\\');
                if (newPath.StartsWith("\\") && newPath.Length >= 3 && newPath[2] == ':')
                    newPath = newPath.Substring(1);
            }

            if (newPath != _currentLocalPath) LoadLocalDirectory(newPath);
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            LocalPathInput.Visibility = Visibility.Collapsed;
            LocalPathContainer.Visibility = Visibility.Visible;
        }
    }

    // --- Remote Address Bar Logic ---
    private void RemoteAddressBar_Tapped(object sender, TappedRoutedEventArgs e)
    {
        RemotePathContainer.Visibility = Visibility.Collapsed;
        RemotePathInput.Visibility = Visibility.Visible;

        RemotePathInput.Text = _currentRemotePath;
        RemotePathInput.Focus(FocusState.Programmatic);
        RemotePathInput.SelectAll();
    }

    private void RemotePathInput_LostFocus(object sender, RoutedEventArgs e)
    {
        RemotePathInput.Visibility = Visibility.Collapsed;
        RemotePathContainer.Visibility = Visibility.Visible;
    }

    private void RemotePathInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            string newPath = RemotePathInput.Text.Trim();

            RemotePathInput.Visibility = Visibility.Collapsed;
            RemotePathContainer.Visibility = Visibility.Visible;

            if (!string.IsNullOrWhiteSpace(newPath))
            {
                newPath = newPath.Replace('\\', '/');
                if (!newPath.StartsWith("/"))
                    newPath = "/" + newPath;
                if (newPath.Length > 1)
                    newPath = newPath.TrimEnd('/');

                if (newPath != _currentRemotePath) Task.Run(() => LoadRemoteDirectory(newPath));
            }
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            RemotePathInput.Visibility = Visibility.Collapsed;
            RemotePathContainer.Visibility = Visibility.Visible;
        }
    }

    private async void ContextCalculateSize_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        var activeList = _isLocalFocused ? LocalFileList : RemoteFileList;

        var selectedFolders = activeList.SelectedItems.OfType<FileItem>()
                                      .Where(x => x.IsDirectory && x.Name != "..").ToList();

        if (selectedFolders.Count == 0) return;

        foreach (var folder in selectedFolders)
        {
            if (_isClosed) break;
            folder.Size = -1;

            if (_isLocalFocused)
            {
                await Task.Run(() =>
                {
                    long totalSize = CalculateLocalFolderSize(new DirectoryInfo(folder.FullPath));
                    if (!_isClosed)
                        DispatcherQueue.TryEnqueue(() => { if (!_isClosed) folder.Size = totalSize; });
                });
            }
            else
            {
                await Task.Run(() =>
                {
                    long totalSize = CalculateRemoteFolderSize(folder.FullPath);
                    if (!_isClosed)
                        DispatcherQueue.TryEnqueue(() => { if (!_isClosed) folder.Size = totalSize; });
                });
            }
        }
    }

    private long CalculateLocalFolderSize(DirectoryInfo dir)
    {
        long size = 0;
        try
        {
            foreach (var fi in dir.GetFiles()) size += fi.Length;
            foreach (var di in dir.GetDirectories()) size += CalculateLocalFolderSize(di);
        }
        catch { /* Silently ignore files/folders we don't have access to */ }
        return size;
    }

    private long CalculateRemoteFolderSize(string path)
    {
        long size = 0;
        try
        {
            var items = _sftpService.List(path);
            foreach (var item in items)
            {
                if (item.Name == "." || item.Name == "..") continue;

                if (item.IsDirectory) size += CalculateRemoteFolderSize(item.FullName);
                else size += item.Length;
            }
        }
        catch { /* Silently ignore SFTP permission errors */ }
        return size;
    }
    private void ContextResume_Click(object sender, RoutedEventArgs e)
    {
        FileContextMenu.Hide();
        Resume_Click(sender, e);
    }

    // --- Search Logic ---
    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        if (this.Content?.XamlRoot == null) return;

        var inputBox = new TextBox
        {
            Width = 320,
            PlaceholderText = "File or folder name (e.g. *.log)"
        };
        var recursiveCheck = new CheckBox
        {
            Content = "Search subfolders recursively",
            IsChecked = false,
            Margin = new Thickness(0, 10, 0, 0)
        };

        var dialog = new ContentDialog
        {
            Title = _isLocalFocused ? "Search Local Files" : "Search Remote Files",
            Content = new StackPanel { Children = { inputBox, recursiveCheck } },
            PrimaryButtonText = "Search",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = (this.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            XamlRoot = this.Content.XamlRoot
        };

        dialog.Opened += (_, _) => inputBox.Focus(FocusState.Programmatic);

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            string query = inputBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(query)) return;

            bool recursive = recursiveCheck.IsChecked ?? false;
            _isSearchLocal = _isLocalFocused;

            if (_isSearchLocal) await PerformLocalSearchAsync(query, recursive);
            else await PerformRemoteSearchAsync(query, recursive);
        }
    }

    private async Task PerformLocalSearchAsync(string query, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(_currentLocalPath)) return;
        string searchPattern = query.Contains("*") || query.Contains("?") ? query : $"*{query}*";

        await PerformCancellableTaskAsync($"Searching local files for '{searchPattern}'...", (token) =>
        {
            var results = new List<FileItem>();

            void SearchLocalDir(string path)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var dirInfo = new DirectoryInfo(path);
                    foreach (var d in dirInfo.GetDirectories(searchPattern, SearchOption.TopDirectoryOnly))
                    {
                        token.ThrowIfCancellationRequested();
                        results.Add(new FileItem { Name = d.Name, FullPath = d.FullName, IsDirectory = true, LastModified = d.LastWriteTime });
                    }
                    foreach (var f in dirInfo.GetFiles(searchPattern, SearchOption.TopDirectoryOnly))
                    {
                        token.ThrowIfCancellationRequested();
                        var item = new FileItem { Name = f.Name, FullPath = f.FullName, IsDirectory = false, LastModified = f.LastWriteTime, Size = f.Length };
                        results.Add(item);
                        _ = LoadFileIconAsync(item);
                    }
                    if (recursive)
                    {
                        foreach (var d in dirInfo.GetDirectories("*", SearchOption.TopDirectoryOnly)) SearchLocalDir(d.FullName);
                    }
                }
                catch { }
            }

            SearchLocalDir(_currentLocalPath);

            if (_isClosed) return Task.CompletedTask;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                _searchResults.Clear();
                foreach (var item in results) _searchResults.Add(item);
                SearchResultsTitle.Text = $"Local Search Results for '{searchPattern}'";
                SearchResultsOverlay.Visibility = Visibility.Visible;
            });

            return Task.CompletedTask;
        });
    }

    private async Task PerformRemoteSearchAsync(string query, bool recursive)
    {
        if (!_sftpService.IsConnected || string.IsNullOrWhiteSpace(_currentRemotePath)) return;

        string searchPattern = query.Contains("*") || query.Contains("?") ? query : $"*{query}*";
        var regex = WildcardToRegex(searchPattern);

        await PerformCancellableTaskAsync($"Searching remote files for '{searchPattern}'...", (token) =>
        {
            var results = new List<FileItem>();

            void SearchRemoteDirectory(string path)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var items = _sftpService.List(path);
                    foreach (var item in items)
                    {
                        token.ThrowIfCancellationRequested();
                        if (item.Name == "." || item.Name == "..") continue;

                        if (regex.IsMatch(item.Name))
                        {
                            var fileItem = new FileItem { Name = item.Name, FullPath = item.FullName, IsDirectory = item.IsDirectory, LastModified = item.LastWriteTime, Size = item.Length };
                            results.Add(fileItem);
                            if (!item.IsDirectory) _ = LoadFileIconAsync(fileItem);
                        }
                        if (recursive && item.IsDirectory) SearchRemoteDirectory(item.FullName);
                    }
                }
                catch { }
            }

            SearchRemoteDirectory(_currentRemotePath);

           if (_isClosed) return Task.CompletedTask;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                _searchResults.Clear();
                foreach (var item in results) _searchResults.Add(item);
                SearchResultsTitle.Text = $"Remote Search Results for '{searchPattern}'";
                SearchResultsOverlay.Visibility = Visibility.Visible;
            });

            return Task.CompletedTask;
        });
    }

    private static System.Text.RegularExpressions.Regex WildcardToRegex(string pattern)
    {
        // Escapes special regex characters, then converts DOS wildcards (* and ?) to regex equivalents
        string regexPattern = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
                                  .Replace("\\*", ".*")
                                  .Replace("\\?", ".") + "$";

        return new System.Text.RegularExpressions.Regex(regexPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
    // --- Search Results Overlay Handlers ---

    private void CloseSearchResults_Click(object sender, RoutedEventArgs e)
    {
        SearchResultsOverlay.Visibility = Visibility.Collapsed;
    }

    private void SearchResultsList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement element && element.DataContext is FileItem item)
        {
            SearchResultsList.SelectedItem = item;
            SearchResultsContextMenu.ShowAt(element, e.GetPosition(element));
        }
    }

    private void SearchResultsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // Double click does the same thing as clicking "Open"
        SearchResultOpen_Click(sender, e);
    }

    private async void SearchResultOpen_Click(object sender, RoutedEventArgs e)
    {
        if (SearchResultsList.SelectedItem is FileItem item)
        {
            if (item.IsDirectory)
            {
                // If they open a folder, navigate the main pane to it and close the search window
                SearchResultsOverlay.Visibility = Visibility.Collapsed;
                SetActivePane(_isSearchLocal);

                if (_isSearchLocal) LoadLocalDirectory(item.FullPath);
                else _ = Task.Run(() => LoadRemoteDirectory(item.FullPath));
            }
            else
            {
                // If they open a file, use the Windows shell execution we built earlier
                await OpenFileAsync(item, _isSearchLocal);
            }
        }
    }

    private void SearchResultGoToLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;

        if (SearchResultsList.SelectedItem is FileItem item)
        {
            SearchResultsOverlay.Visibility = Visibility.Collapsed;
            SetActivePane(_isSearchLocal);

            string parentPath;
            if (_isSearchLocal)
            {
                parentPath = Path.GetDirectoryName(item.FullPath) ?? _currentLocalPath;
                LoadLocalDirectory(parentPath);
            }
            else
            {
                parentPath = GetRemoteParentPath(item.FullPath);
                _ = Task.Run(() => LoadRemoteDirectory(parentPath));
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;

        // Strip out invalid Windows filename characters completely
        char[] invalidChars = Path.GetInvalidFileNameChars(); // <, >, :, ", /, \, |, ?, *
        foreach (char c in invalidChars)
        {
            name = name.Replace(c.ToString(), string.Empty);
        }

        // Trim trailing dots or spaces which cause filesystem corruption
        name = name.TrimEnd(' ', '.');

        return name;
    }

    private async Task ShowInvalidCharacterWarningAsync(string originalName)
    {
        if (_isShowingWarning || this.Content?.XamlRoot == null) return;

        _isShowingWarning = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "Invalid Name",
                Content = $"A file or folder name cannot contain any of the following characters:\n\\ / ? * : | \" < >\n\nYou typed: '{originalName}'",
                CloseButtonText = "OK",
                XamlRoot = this.Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        finally
        {
            _isShowingWarning = false;
        }
    }

    private async Task ShowAlertAsync(string title, string message)
    {
        if (_isClosed || _isDialogOpen || this.Content?.XamlRoot == null) return;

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
        catch { }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private static string GetRemoteParentPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return "/";
        int lastSlash = path.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : path.Substring(0, lastSlash);
    }

    private static bool IsSameOrSubPath(string candidateDest, string sourceFolder, char separator)
    {
        string normSrc = sourceFolder.TrimEnd(separator);
        string normDest = candidateDest.TrimEnd(separator);
        if (string.IsNullOrEmpty(normSrc)) return false;

        return string.Equals(normDest, normSrc, StringComparison.OrdinalIgnoreCase)
            || normDest.StartsWith(normSrc + separator, StringComparison.OrdinalIgnoreCase);
    }

    // --- Column Sorting Methods ---
    private void ColumnSplitter_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // Prevent clicking/dragging a column splitter from triggering a column sort
        e.Handled = true;
    }

    private void HeaderColumn_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid grid)
        {
            bool isDark = grid.ActualTheme == ElementTheme.Dark;
            grid.Background = new SolidColorBrush(isDark
                ? Microsoft.UI.ColorHelper.FromArgb(255, 45, 55, 68)
                : Microsoft.UI.ColorHelper.FromArgb(255, 220, 235, 250));
        }
    }

    private void HeaderColumn_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid grid)
            grid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void LocalHeader_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string column)
        {
            SetActivePane(true);
            if (_localSortColumn == column)
            {
                _localSortAscending = !_localSortAscending;
            }
            else
            {
                _localSortColumn = column;
                // Windows Explorer convention: A-Z first for Name/Type, newest/largest first for Date/Size
                _localSortAscending = (column == "Name" || column == "Type");
            }

            ApplyLocalSort();
        }
    }

    private void RemoteHeader_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string column)
        {
            SetActivePane(false);
            if (_remoteSortColumn == column)
            {
                _remoteSortAscending = !_remoteSortAscending;
            }
            else
            {
                _remoteSortColumn = column;
                _remoteSortAscending = (column == "Name" || column == "Type");
            }

            ApplyRemoteSort();
        }
    }

    private void ApplyLocalSort()
    {
        SortFileCollection(_localFiles, LocalFileList, _localSortColumn, _localSortAscending);
        UpdateSortHeaderIcons(isLocal: true);
    }

    private void ApplyRemoteSort()
    {
        SortFileCollection(_remoteFiles, RemoteFileList, _remoteSortColumn, _remoteSortAscending);
        UpdateSortHeaderIcons(isLocal: false);
    }

    private static void SortFileCollection(ObservableCollection<FileItem> collection, ListView listView, string sortColumn, bool ascending)
    {
        if (collection.Count == 0) return;

        var selectedItems = listView.SelectedItems.OfType<FileItem>().ToHashSet();
        var parentItem = collection.FirstOrDefault(x => x.Name == "..");

        var folders = SortItems(collection.Where(x => x.Name != ".." && x.IsDirectory), sortColumn, ascending).ToList();
        var files = SortItems(collection.Where(x => x.Name != ".." && !x.IsDirectory), sortColumn, ascending).ToList();

        collection.Clear();
        if (parentItem != null) collection.Add(parentItem);
        foreach (var folder in folders) collection.Add(folder);
        foreach (var file in files) collection.Add(file);

        foreach (var item in selectedItems)
        {
            if (collection.Contains(item))
                listView.SelectedItems.Add(item);
        }
    }

    private static IEnumerable<FileItem> SortItems(IEnumerable<FileItem> items, string sortColumn, bool ascending)
    {
        return sortColumn switch
        {
            "Date" => ascending
                ? items.OrderBy(x => x.LastModified ?? DateTime.MinValue).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(x => x.LastModified ?? DateTime.MinValue).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),

            "Type" => ascending
                ? items.OrderBy(x => x.Type, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(x => x.Type, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),

            "Size" => ascending
                ? items.OrderBy(x => x.Size).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(x => x.Size).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),

            _ => ascending
                ? items.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase),
        };
    }

    private void UpdateSortHeaderIcons(bool isLocal)
    {
        string activeCol = isLocal ? _localSortColumn : _remoteSortColumn;
        bool ascending = isLocal ? _localSortAscending : _remoteSortAscending;
        string glyph = ascending ? "\uE70E" : "\uE70D";

        var nameIcon = isLocal ? LocalSortIconName : RemoteSortIconName;
        var dateIcon = isLocal ? LocalSortIconDate : RemoteSortIconDate;
        var typeIcon = isLocal ? LocalSortIconType : RemoteSortIconType;
        var sizeIcon = isLocal ? LocalSortIconSize : RemoteSortIconSize;

        nameIcon.Visibility = activeCol == "Name" ? Visibility.Visible : Visibility.Collapsed;
        dateIcon.Visibility = activeCol == "Date" ? Visibility.Visible : Visibility.Collapsed;
        typeIcon.Visibility = activeCol == "Type" ? Visibility.Visible : Visibility.Collapsed;
        sizeIcon.Visibility = activeCol == "Size" ? Visibility.Visible : Visibility.Collapsed;

        if (activeCol == "Name") nameIcon.Glyph = glyph;
        else if (activeCol == "Date") dateIcon.Glyph = glyph;
        else if (activeCol == "Type") typeIcon.Glyph = glyph;
        else if (activeCol == "Size") sizeIcon.Glyph = glyph;
    }
    
   
    private void UpdateToolbarButtonsState()
    {
        bool isConnected = _sftpService.IsConnected;
        bool canModifyActivePane = _isLocalFocused ? !string.IsNullOrEmpty(_currentLocalPath) : isConnected;

        var localSelected = LocalFileList.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").ToList();
        var remoteSelected = RemoteFileList.SelectedItems.OfType<FileItem>().Where(x => x.Name != "..").ToList();
        var activeSelected = _isLocalFocused ? localSelected : remoteSelected;

        // Transfers: Upload requires Local focus + connection + selection; Download requires Remote focus + connection + selection
        ToolbarUploadButton.IsEnabled = _isLocalFocused && isConnected && !string.IsNullOrEmpty(_currentLocalPath) && localSelected.Count > 0;
        ToolbarDownloadButton.IsEnabled = !_isLocalFocused && isConnected && remoteSelected.Count > 0;

        // Resume: matches Resume_Click (requires connection + at least one file selected in the active pane)
        ToolbarResumeButton.IsEnabled = isConnected && activeSelected.Any(x => !x.IsDirectory);

        // Search: always available locally, requires connection on Remote
        ToolbarSearchButton.IsEnabled = _isLocalFocused || isConnected;

        // File Operations: require valid pane state + selection (exactly 1 item for Rename)
        ToolbarCutButton.IsEnabled = canModifyActivePane && activeSelected.Count > 0;
        ToolbarCopyButton.IsEnabled = canModifyActivePane && activeSelected.Count > 0;
        ToolbarDeleteButton.IsEnabled = canModifyActivePane && activeSelected.Count > 0;
        ToolbarRenameButton.IsEnabled = canModifyActivePane && activeSelected.Count == 1;

        // Paste: enabled only when clipboard has items from the SAME pane (since cross-pane paste is disabled)
        string activePaneName = _isLocalFocused ? "Local" : "Remote";
        ToolbarPasteButton.IsEnabled = canModifyActivePane && _clipboardFiles.Count > 0 && _clipboardSource == activePaneName;
    }
}