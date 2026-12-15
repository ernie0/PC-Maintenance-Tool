using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PcMaintenance.App.Services;
using PcMaintenance.App.ViewModels;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Viewer.Net;
using CoreMouseButton = PcMaintenance.Remote.Core.Protocol.MouseButton;

namespace PcMaintenance.App.Views;

/// <summary>
/// 遠端畫面視窗：顯示對方桌面、把本機滑鼠鍵盤送過去，可以縮放、最大化或切成全螢幕。
/// 一次連線一個視窗，重連時沿用同一個視窗；由 <see cref="RemoteSessionWindows"/> 依連線狀態開關。
/// </summary>
public partial class RemoteScreenWindow : Window
{
    private readonly RemoteAssistViewModel _vm;
    private readonly DispatcherTimer _clipTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _qualityTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ViewerClient? _client;
    private WriteableBitmap? _bitmap;
    private SystemKeyHook? _keyHook;
    private string? _clipLastSeen;
    private bool _shown, _sessionEnded, _restoreFullScreen, _actualSize;

    // 連線品質：本機每秒算張數與流量；延遲與是否降畫質來自被控端（舊版被控端不送）
    private long _lastBytes, _lastFrames;
    private StreamStats? _stats;
    private DateTime _statsAt;

    private bool _fullScreen;
    private WindowState _savedState;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResize;

    // 已送「按下」、還沒送「放開」的按鍵與滑鼠鍵。切到別的視窗時本機收不到放開，要代送，否則對方的 Alt、Ctrl 會卡住。
    private readonly HashSet<(ushort Scan, bool Extended)> _heldKeys = [];
    private readonly HashSet<CoreMouseButton> _heldButtons = [];

    public RemoteScreenWindow(RemoteAssistViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        WindowState = WindowState.Maximized; // 預設最大化；還原後是 1280×800，可自由拖曳大小
        RestorePlacement();
        SetActualSize(_actualSize);
        _qualityTimer.Tick += (_, _) => UpdateQuality();

        // 剪貼簿雙向同步：輪詢本機剪貼簿有變更就送到被控端
        _clipTimer.Tick += (_, _) => PollLocalClipboard();
        _clipTimer.Start();
        _hintTimer.Tick += (_, _) => { _hintTimer.Stop(); Hint.Visibility = Visibility.Collapsed; };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };

        Screen.MouseMove += OnMouseMove;
        Screen.MouseDown += OnMouseButton;
        Screen.MouseUp += OnMouseButton;
        Screen.MouseWheel += OnWheel;
        Screen.KeyDown += (_, e) => OnKey(e, true);
        Screen.KeyUp += (_, e) => OnKey(e, false);
        Screen.GotKeyboardFocus += (_, _) => UpdateKeyCapture();
        Screen.LostKeyboardFocus += (_, _) => { ReleaseHeld(); UpdateKeyCapture(); };
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += (_, e) => { if (IsFullScreenShortcut(e)) e.Handled = true; }; // 放開也不送，免得對方收到沒按下就放開的鍵
        PreviewMouseMove += OnPreviewMouseMove;
        Activated += (_, _) => { Screen.Focus(); UpdateKeyCapture(); };
        Deactivated += (_, _) => { ReleaseHeld(); UpdateKeyCapture(); };
        SourceInitialized += (_, _) =>
            _keyHook = new SystemKeyHook(new WindowInteropHelper(this).Handle,
                (scan, ext, down) => Dispatcher.BeginInvoke(() => SendKey(scan, ext, down)));
    }

    // ---- 連線（重連時換一個 ViewerClient）----

    public void Attach(ViewerClient client)
    {
        Detach();
        _client = client;
        _client.FrameRendered += OnFrame;
        _client.ClipboardReceived += OnClipboardReceived;
        _client.StatsReceived += OnStats;
        _client.SecureDesktopStateChanged += OnSecureDesktopState;
        _secureState = SecureDesktopState.Normal;
        _lastBytes = client.ReceivedVideoBytes;
        _lastFrames = client.DecodedFrames;
        _stats = null;
        _qualityTimer.Start();
        UpdateOverlay();
        UpdateKeyCapture();
    }

    public void Detach()
    {
        if (_client is not null)
        {
            _client.FrameRendered -= OnFrame;
            _client.ClipboardReceived -= OnClipboardReceived;
            _client.StatsReceived -= OnStats;
            _client.SecureDesktopStateChanged -= OnSecureDesktopState;
        }
        _client = null;
        _qualityTimer.Stop();
        QualityText.Text = "";
        ReducedBadge.Visibility = Visibility.Collapsed;
        BlockedNotice.Visibility = Visibility.Collapsed;
        SecureBadge.Visibility = Visibility.Collapsed;
        _heldKeys.Clear(); // 斷線時被控端會自己把按著的鍵放開
        _heldButtons.Clear();
        Interlocked.Exchange(ref _pendingFrame, null)?.Recycle();
        UpdateOverlay(); // 保留最後一張畫面，上面疊「重連中…」
        UpdateKeyCapture();
    }

    /// <summary>從分頁按「顯示遠端畫面」或「全螢幕」。</summary>
    public void ShowSession(bool fullScreen)
    {
        ShowOnce();
        if (WindowState == WindowState.Minimized) WindowState = _fullScreen ? WindowState.Maximized : WindowState.Normal;
        Activate();
        if (fullScreen) SetFullScreen(true);
    }

    /// <summary>連線已結束（中斷、被拒、重連失敗）：直接關閉，不再詢問。</summary>
    public void CloseForSessionEnd()
    {
        _sessionEnded = true;
        Close();
    }

    private void ShowOnce()
    {
        if (_shown) return;
        _shown = true;
        Show();
        if (_restoreFullScreen) SetFullScreen(true);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_sessionEnded && _vm.IsConnected)
        {
            var answer = MessageBox.Show(this, "關閉遠端畫面會中斷和對方的連線。確定嗎？", "中斷連線",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (answer != MessageBoxResult.OK) { e.Cancel = true; return; }
            _sessionEnded = true;
            _vm.DisconnectCommand.Execute(null);
        }
        if (_shown) SavePlacement();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _clipTimer.Stop();
        _hintTimer.Stop();
        _toastTimer.Stop();
        _qualityTimer.Stop();
        _keyHook?.Dispose();
        Detach();
        base.OnClosed(e);
    }

    // ---- 畫面 ----

    // 等著畫的最新一張。UI 忙不過來時只換成新畫面、不再多排一次，避免每張數 MB 的畫面在佇列裡越積越多。
    private RenderedFrame? _pendingFrame;

    private void OnFrame(RenderedFrame frame)
    {
        var replaced = Interlocked.Exchange(ref _pendingFrame, frame);
        if (replaced is not null) { replaced.Recycle(); return; } // 上一張還沒畫就被新的取代：已經排過繪製了
        Dispatcher.BeginInvoke(() =>
        {
            var f = Interlocked.Exchange(ref _pendingFrame, null);
            if (f is null) return;
            if (_client is null) { f.Recycle(); return; }
            bool first = _bitmap is null;
            if (_bitmap is null || _bitmap.PixelWidth != f.Width || _bitmap.PixelHeight != f.Height)
            {
                _bitmap = new WriteableBitmap(f.Width, f.Height, 96, 96, PixelFormats.Bgra32, null);
                Screen.Source = _bitmap;
                ApplyScale(); // 切換螢幕後解析度可能不同
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, f.Width, f.Height), f.Bgra, f.Width * 4, 0);
            f.Recycle();
            if (first) UpdateOverlay();
            if (!_shown) { ShowOnce(); Activate(); } // 對方按允許、收到第一張畫面才開視窗
        }, DispatcherPriority.Render);
    }

    private void UpdateOverlay() =>
        Overlay.Visibility = _client is null || _bitmap is null ? Visibility.Visible : Visibility.Collapsed;

    // ---- 實際大小／符合視窗 ----

    private void OnScaleClick(object sender, RoutedEventArgs e) => SetActualSize(!_actualSize);

    private void SetActualSize(bool on)
    {
        _actualSize = on;
        var bars = on ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ScreenScroll.HorizontalScrollBarVisibility = bars;
        ScreenScroll.VerticalScrollBarVisibility = bars;
        ScaleButton.Content = on ? "符合視窗" : "實際大小";
        ApplyScale();
        Screen.Focus();
    }

    // 實際大小：依這個螢幕的縮放比例換算，讓一個遠端像素剛好對一個本機像素（125%、150% 縮放也不會被放大變糊）。
    private void ApplyScale()
    {
        if (_actualSize && _bitmap is not null)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            Screen.Stretch = Stretch.Fill;
            Screen.Width = _bitmap.PixelWidth / dpi.DpiScaleX;
            Screen.Height = _bitmap.PixelHeight / dpi.DpiScaleY;
        }
        else
        {
            Screen.Stretch = Stretch.Uniform;
            Screen.Width = Screen.Height = double.NaN;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyScale(); // 視窗拖到縮放比例不同的螢幕
    }

    // ---- 連線品質 ----

    private void OnStats(StreamStats stats) => Dispatcher.BeginInvoke(() => { _stats = stats; _statsAt = DateTime.UtcNow; });

    // ---- 安全桌面（UAC、鎖定畫面）----

    private SecureDesktopState _secureState = SecureDesktopState.Normal;

    private void OnSecureDesktopState(SecureDesktopState state) => Dispatcher.BeginInvoke(() => { _secureState = state; UpdateQuality(); });

    /// <summary>畫面看不到時，依對方回報的原因說明怎麼辦。</summary>
    internal static string BlockedReasonText(SecureDesktopState state) => state switch
    {
        SecureDesktopState.NotLocked =>
            "對方出現了權限確認視窗（UAC）或鎖定畫面。對方的無人值守設定沒有由系統管理員鎖定，所以不開放遠端操作這些畫面；請對方在電腦前處理，處理完畫面會自動恢復。",
        SecureDesktopState.NotPaired =>
            "對方出現了權限確認視窗（UAC）或鎖定畫面。這台電腦不在對方（系統管理員鎖定的）已配對清單裡，所以不開放遠端操作這些畫面；請對方在電腦前處理，或請系統管理員核准這台電腦。",
        SecureDesktopState.NotDirect =>
            "對方出現了權限確認視窗（UAC）或鎖定畫面。要用區網或 VPN 直接連到對方，才能遠端操作這些畫面（經伺服器轉送、或經路由器轉接的連線不支援）；請對方在電腦前處理。",
        SecureDesktopState.Unavailable =>
            "對方出現了權限確認視窗（UAC）或鎖定畫面，正在確認這邊能不能遠端操作…",
        _ =>
            "對方可能出現了權限確認視窗（UAC）、鎖定畫面或登入畫面，這些畫面無法遠端看到或操作。請對方在電腦前處理，處理完畫面會自動恢復，連線不會中斷。"
            + "（對方安裝被控端服務、由系統管理員鎖定無人值守設定並配對這台電腦後，就能遠端操作這些畫面。）",
    };

    private void OnCtrlAltDelClick(object sender, RoutedEventArgs e)
    {
        if (_client is { } client) _ = client.SendCtrlAltDelAsync();
        Screen.Focus();
    }

    private void UpdateQuality()
    {
        if (_client is not { } client) return;
        long bytes = client.ReceivedVideoBytes, frames = client.DecodedFrames;
        long fps = frames - _lastFrames;
        double mbps = (bytes - _lastBytes) * 8 / 1e6;
        _lastBytes = bytes;
        _lastFrames = frames;

        bool fresh = _stats is not null && DateTime.UtcNow - _statsAt < TimeSpan.FromSeconds(3);
        bool blocked = fresh && _stats!.Value.ScreenBlocked;
        var parts = new List<string>();
        if (fresh && _stats!.Value.RttMs > 0) parts.Add($"延遲 {_stats.Value.RttMs} ms");
        if (blocked) parts.Add("對方畫面暫時看不到");
        else if (frames == 0 && _stats is null) { } // 還在連線或重連中，什麼都還沒收到：不要寫「畫面靜止」誤導
        else if (fps == 0) parts.Add("畫面靜止");
        else parts.Add($"每秒 {fps} 張　{Math.Max(mbps, 0.1):0.0} Mbps");
        QualityText.Text = string.Join("　", parts);
        ReducedBadge.Visibility = fresh && !blocked && _stats!.Value.Reduced ? Visibility.Visible : Visibility.Collapsed;
        BlockedNotice.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        if (blocked) BlockedReason.Text = BlockedReasonText(_secureState);
        SecureBadge.Visibility = !blocked && _secureState == SecureDesktopState.Controllable ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- 全螢幕 ----

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => SetFullScreen(!_fullScreen);

    private void SetFullScreen(bool on)
    {
        if (on == _fullScreen) return;
        _fullScreen = on;
        if (on)
        {
            _savedState = WindowState; _savedStyle = WindowStyle; _savedResize = ResizeMode;
            WindowState = WindowState.Normal; // 先還原再最大化，無邊框的視窗才會蓋過工作列
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            Grid.SetRow(ScreenArea, 0);
            Grid.SetRowSpan(ScreenArea, 2);
            ToolBar.Visibility = Visibility.Collapsed;
            FullScreenButton.Content = "結束全螢幕";
            ShowHint("全螢幕：滑鼠移到畫面最上方會出現工具列，按 Ctrl+Alt+Break 結束全螢幕");
        }
        else
        {
            WindowStyle = _savedStyle;
            ResizeMode = _savedResize;
            WindowState = _savedState == WindowState.Minimized ? WindowState.Normal : _savedState;
            Grid.SetRow(ScreenArea, 1);
            Grid.SetRowSpan(ScreenArea, 1);
            ToolBar.Visibility = Visibility.Visible;
            FullScreenButton.Content = "全螢幕";
            Hint.Visibility = Visibility.Collapsed;
        }
        Screen.Focus();
    }

    private void ShowHint(string text)
    {
        HintText.Text = text;
        Hint.Visibility = Visibility.Visible;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    // 全螢幕時工具列平常藏起來，滑鼠碰到最上緣才出現，離開工具列一段距離再收起。
    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_fullScreen) return;
        double y = e.GetPosition(this).Y;
        if (ToolBar.Visibility != Visibility.Visible)
        {
            if (y > 2) return;
            ToolBar.Visibility = Visibility.Visible;
            _hintTimer.Stop();
            Hint.Visibility = Visibility.Collapsed;
        }
        else if (y > ToolBar.ActualHeight + 24 && !MonitorPicker.IsDropDownOpen)
        {
            ToolBar.Visibility = Visibility.Collapsed;
            Screen.Focus();
        }
    }

    // Ctrl+Alt+Break 切換全螢幕（和 Windows 遠端桌面相同）；這組按鍵不送到對方。
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsFullScreenShortcut(e)) return;
        SetFullScreen(!_fullScreen);
        e.Handled = true;
    }

    private static bool IsFullScreenShortcut(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        const ModifierKeys ctrlAlt = ModifierKeys.Control | ModifierKeys.Alt;
        return key is Key.Cancel or Key.Pause && (Keyboard.Modifiers & ctrlAlt) == ctrlAlt;
    }

    // ---- 記住視窗位置、大小與全螢幕 ----

    private static readonly string PlacementFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcMaintenance", "remote-window.txt");

    private void RestorePlacement()
    {
        try
        {
            var p = File.ReadAllText(PlacementFile).Trim().Split(',');
            if (p.Length < 6) return;
            double left = Parse(p[0]), top = Parse(p[1]), width = Parse(p[2]), height = Parse(p[3]);
            if (width < MinWidth || height < MinHeight) return;
            // 螢幕配置變了（例如拔掉外接螢幕），標題列不在任何螢幕範圍內就不套用位置
            var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (!desktop.Contains(new Point(left + Math.Min(width / 2, 200), top + 16))) return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowState = WindowState.Normal;
            Left = left; Top = top; Width = width; Height = height;
            WindowState = p[4] == "1" ? WindowState.Maximized : WindowState.Normal; // 最大化會開在上次那個螢幕
            _restoreFullScreen = p[5] == "1";
            _actualSize = p.Length > 6 && p[6] == "1"; // 0.8.5 起多記「實際大小」
        }
        catch { /* 第一次使用或檔案壞掉：用預設（主螢幕最大化） */ }

        static double Parse(string s) => double.Parse(s, CultureInfo.InvariantCulture);
    }

    private void SavePlacement()
    {
        try
        {
            var bounds = RestoreBounds;
            if (bounds.IsEmpty) return;
            var state = _fullScreen ? _savedState : WindowState;
            string line = string.Join(",",
                bounds.Left.ToString(CultureInfo.InvariantCulture), bounds.Top.ToString(CultureInfo.InvariantCulture),
                bounds.Width.ToString(CultureInfo.InvariantCulture), bounds.Height.ToString(CultureInfo.InvariantCulture),
                state == WindowState.Maximized ? "1" : "0", _fullScreen ? "1" : "0", _actualSize ? "1" : "0");
            Directory.CreateDirectory(Path.GetDirectoryName(PlacementFile)!);
            File.WriteAllText(PlacementFile, line);
        }
        catch { /* 記不住只影響下次開的位置 */ }
    }

    // ---- 傳送檔案到被控端：按「傳檔」或把檔案拖到遠端畫面上，依序傳送 ----

    private readonly Queue<string> _sendQueue = new();
    private bool _sending;

    private void OnSendFileClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "選擇要傳到對方的檔案（可以多選）", Multiselect = true };
        if (dlg.ShowDialog(this) == true) EnqueueFiles(dlg.FileNames);
        Screen.Focus();
    }

    private void OnScreenDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _client is not null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnScreenDrop(object sender, DragEventArgs e)
    {
        if (_client is not null && e.Data.GetData(DataFormats.FileDrop) is string[] paths) EnqueueFiles(paths);
        e.Handled = true;
        Activate();
        Screen.Focus();
    }

    /// <summary>檔案直接排入；資料夾在輪到時先壓成 zip 再傳。磁碟根目錄不傳。</summary>
    private void EnqueueFiles(IEnumerable<string> paths)
    {
        bool skippedFolder = false;
        foreach (var path in paths)
        {
            if (File.Exists(path) || FolderPackage.CanPackage(path)) _sendQueue.Enqueue(path);
            else skippedFolder |= Directory.Exists(path);
        }
        if (_sendQueue.Count == 0)
        {
            if (skippedFolder && !_sending) ShowToast("整個磁碟不能直接傳，請選裡面的資料夾或檔案", autoHide: true);
            return;
        }
        if (!_sending) _ = SendQueuedFilesAsync(skippedFolder);
    }

    private async Task SendQueuedFilesAsync(bool skippedFolder)
    {
        _sending = true;
        var sent = new List<string>();
        string? failure = null;
        while (_sendQueue.Count > 0)
        {
            var client = _client;
            if (client is null) { failure = "連線中斷，剩下的檔案沒有傳。"; break; }
            string path = _sendQueue.Dequeue(), name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            string Remaining() => _sendQueue.Count > 0 ? $"　（還有 {_sendQueue.Count} 個）" : "";
            string? zip = null;
            if (Directory.Exists(path))
            {
                ShowToast($"正在壓縮資料夾「{name}」{Remaining()}", autoHide: false);
                try { zip = await Task.Run(() => FolderPackage.CreateZip(path)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    failure = $"資料夾「{name}」裡有檔案讀不到（可能正被其他程式使用或沒有權限），整個資料夾已略過。";
                    continue;
                }
                name += ".zip";
                if (_client is null) { FolderPackage.Delete(zip); failure = "連線中斷，剩下的檔案沒有傳。"; break; }
            }
            // 先確認讀得到再送：讀不到的檔案略過，送到一半出錯就是連線斷了
            else if (!CanRead(path)) { failure = $"「{name}」讀不到（可能正被其他程式使用或沒有權限），已略過。"; continue; }
            ShowToast($"正在傳送「{name}」{Remaining()}", autoHide: false);
            var progress = new Progress<double>(v => ShowToast($"正在傳送「{name}」　{v:P0}{Remaining()}", autoHide: false));
            try
            {
                await client.SendFileAsync(zip ?? path, progress);
                sent.Add(name);
            }
            catch
            {
                failure = "連線中斷，剩下的檔案沒有傳。";
                break;
            }
            finally
            {
                if (zip is not null) FolderPackage.Delete(zip);
            }
        }
        _sendQueue.Clear();
        _sending = false;

        string done = sent.Count switch
        {
            0 => "",
            1 => $"已送出「{sent[0]}」，對方存在「下載\\遠端協助收到的檔案」。",
            _ => $"已送出 {sent.Count} 個檔案，對方存在「下載\\遠端協助收到的檔案」。",
        };
        if (skippedFolder) done += "整個磁碟沒有傳。";
        ShowToast(failure is null ? done : (done + failure).Trim(), autoHide: true);
    }

    private static bool CanRead(string path)
    {
        try { using (File.OpenRead(path)) return true; } // 和傳送時同樣的開檔方式
        catch { return false; }
    }

    private void ShowToast(string text, bool autoHide)
    {
        if (string.IsNullOrEmpty(text)) return;
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        if (autoHide) _toastTimer.Start();
    }

    // ---- 剪貼簿雙向同步 ----

    private void OnClipboardReceived(string text) => Dispatcher.BeginInvoke(() => SetLocalClipboard(text));

    private void PollLocalClipboard()
    {
        var client = _client;
        if (client is null) return;
        string? text = SafeGetClipboardText();
        if (text is null || text == _clipLastSeen) return;
        _clipLastSeen = text;
        _ = client.SendClipboardAsync(text);
    }

    private static string? SafeGetClipboardText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch { return null; }
    }

    private void SetLocalClipboard(string text)
    {
        _clipLastSeen = text; // 避免又被輪詢當成本機變更回送
        try { Clipboard.SetText(text); } catch { }
    }

    // ---- 本機輸入 → 遠端桌面的 0..65535 比例值 ----

    private bool TryNormalize(Point p, out ushort nx, out ushort ny)
    {
        nx = ny = 0;
        if (_bitmap is null) return false;
        double cw = Screen.ActualWidth, ch = Screen.ActualHeight;
        if (cw <= 0 || ch <= 0) return false;

        double scale = Math.Min(cw / _bitmap.PixelWidth, ch / _bitmap.PixelHeight);
        double dispW = _bitmap.PixelWidth * scale, dispH = _bitmap.PixelHeight * scale;
        double offX = (cw - dispW) / 2, offY = (ch - dispH) / 2;
        double u = (p.X - offX) / dispW, v = (p.Y - offY) / dispH;
        if (u < 0 || u > 1 || v < 0 || v > 1) return false;

        nx = (ushort)Math.Round(u * 65535);
        ny = (ushort)Math.Round(v * 65535);
        return true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_client is null) return;
        if (TryNormalize(e.GetPosition(Screen), out var nx, out var ny))
            _client.QueueMouseMove(nx, ny); // 合流：只保留最新位置、定頻送出
    }

    // 左、右、中鍵與側鍵（上一頁／下一頁）都送給對方
    private void OnMouseButton(object sender, MouseButtonEventArgs e)
    {
        Screen.Focus();
        CoreMouseButton? button = e.ChangedButton switch
        {
            System.Windows.Input.MouseButton.Left => CoreMouseButton.Left,
            System.Windows.Input.MouseButton.Right => CoreMouseButton.Right,
            System.Windows.Input.MouseButton.Middle => CoreMouseButton.Middle,
            System.Windows.Input.MouseButton.XButton1 => CoreMouseButton.X1,
            System.Windows.Input.MouseButton.XButton2 => CoreMouseButton.X2,
            _ => null,
        };
        if (_client is not { } client || button is not { } b) return;
        bool down = e.ButtonState == MouseButtonState.Pressed;
        if (down) { _heldButtons.Add(b); Screen.CaptureMouse(); }
        else { _heldButtons.Remove(b); if (_heldButtons.Count == 0) Screen.ReleaseMouseCapture(); }
        if (TryNormalize(e.GetPosition(Screen), out var nx, out var ny))
            _ = client.SendInputAsync(InputEvent.Move(nx, ny));
        _ = client.SendInputAsync(down ? InputEvent.MouseDown(b) : InputEvent.MouseUp(b));
        e.Handled = true; // 側鍵不要在本機觸發「上一頁」
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null) return;
        _ = _client.SendInputAsync(InputEvent.Wheel((short)e.Delta));
        e.Handled = true; // 實際大小時，滾輪是捲對方的畫面，不是捲這邊的捲軸
    }

    private void OnKey(KeyEventArgs e, bool down)
    {
        if (_client is null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        uint scan = MapVirtualKey((uint)vk, 0);
        if (scan == 0) return;
        SendKey((ushort)scan, IsExtended(key), down);
        e.Handled = true;
    }

    private void SendKey(ushort scan, bool extended, bool down)
    {
        if (_client is not { } client) return;
        if (down) _heldKeys.Add((scan, extended)); else _heldKeys.Remove((scan, extended));
        _ = client.SendInputAsync(down ? InputEvent.KeyDown(scan, extended) : InputEvent.KeyUp(scan, extended));
    }

    /// <summary>本機不會再收到放開的鍵（切到別的視窗、焦點離開遠端畫面）：替對方把按著的鍵和滑鼠鍵放開。</summary>
    private void ReleaseHeld()
    {
        if (_client is { } client)
        {
            foreach (var (scan, extended) in _heldKeys) _ = client.SendInputAsync(InputEvent.KeyUp(scan, extended));
            foreach (var button in _heldButtons) _ = client.SendInputAsync(InputEvent.MouseUp(button));
        }
        _heldKeys.Clear();
        _heldButtons.Clear();
        if (Screen.IsMouseCaptured) Screen.ReleaseMouseCapture();
    }

    // Windows 鍵、Alt+Tab 等只在遠端畫面有焦點、連線中時送給對方；焦點在工具列或切到別的視窗就還給本機
    private void UpdateKeyCapture()
    {
        if (_keyHook is not null) _keyHook.Active = _client is not null && IsActive && Screen.IsKeyboardFocused;
    }

    private static bool IsExtended(Key k) => k is Key.Right or Key.Left or Key.Up or Key.Down
        or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Insert or Key.Delete
        or Key.RightCtrl or Key.RightAlt or Key.NumLock or Key.PrintScreen or Key.Apps
        or Key.LWin or Key.RWin or Key.Divide;

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);
}

/// <summary>
/// 依連線狀態開關遠端畫面視窗。分頁的 View 會隨切頁重建，所以視窗不掛在分頁上，改由這裡跟著 ViewModel 的連線事件管理：
/// 連上（含重連）就把新的 ViewerClient 交給視窗，斷線只先卸下、保留視窗，整段連線結束才關。
/// </summary>
public static class RemoteSessionWindows
{
    private static readonly HashSet<RemoteAssistViewModel> Tracked = [];
    private static readonly Dictionary<RemoteAssistViewModel, RemoteScreenWindow> Open = [];

    public static void Track(RemoteAssistViewModel vm)
    {
        if (!Tracked.Add(vm)) return;
        vm.ClientConnected += () =>
        {
            if (vm.Client is not { } client) return;
            if (!Open.TryGetValue(vm, out var window))
            {
                window = new RemoteScreenWindow(vm);
                window.Closed += (_, _) => { if (Open.TryGetValue(vm, out var w) && w == window) Open.Remove(vm); };
                Open[vm] = window;
            }
            window.Attach(client);
        };
        vm.ClientDisconnected += () => { if (Open.TryGetValue(vm, out var w)) w.Detach(); };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RemoteAssistViewModel.IsConnected) && !vm.IsConnected && vm.Client is null
                && Open.Remove(vm, out var w))
                w.CloseForSessionEnd();
        };
    }

    /// <summary>把遠端畫面視窗叫到前面（可選擇直接全螢幕）。沒有連線時不做事。</summary>
    public static void Show(RemoteAssistViewModel vm, bool fullScreen)
    {
        if (Open.TryGetValue(vm, out var window)) window.ShowSession(fullScreen);
    }
}
