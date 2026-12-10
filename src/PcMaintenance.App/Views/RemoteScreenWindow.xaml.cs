using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
    private ViewerClient? _client;
    private WriteableBitmap? _bitmap;
    private string? _clipLastSeen;
    private bool _shown, _sessionEnded;

    private bool _fullScreen;
    private WindowState _savedState;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResize;

    public RemoteScreenWindow(RemoteAssistViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        WindowState = WindowState.Maximized; // 預設最大化；還原後是 1280×800，可自由拖曳大小

        // 剪貼簿雙向同步：輪詢本機剪貼簿有變更就送到被控端
        _clipTimer.Tick += (_, _) => PollLocalClipboard();
        _clipTimer.Start();
        _hintTimer.Tick += (_, _) => { _hintTimer.Stop(); Hint.Visibility = Visibility.Collapsed; };

        Screen.MouseMove += OnMouseMove;
        Screen.MouseLeftButtonDown += (_, e) => OnButton(e, CoreMouseButton.Left, true);
        Screen.MouseLeftButtonUp += (_, e) => OnButton(e, CoreMouseButton.Left, false);
        Screen.MouseRightButtonDown += (_, e) => OnButton(e, CoreMouseButton.Right, true);
        Screen.MouseRightButtonUp += (_, e) => OnButton(e, CoreMouseButton.Right, false);
        Screen.MouseWheel += OnWheel;
        Screen.MouseDown += (_, _) => Screen.Focus();
        Screen.KeyDown += (_, e) => OnKey(e, true);
        Screen.KeyUp += (_, e) => OnKey(e, false);
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += (_, e) => { if (IsFullScreenShortcut(e)) e.Handled = true; }; // 放開也不送，免得對方收到沒按下就放開的鍵
        PreviewMouseMove += OnPreviewMouseMove;
        Activated += (_, _) => Screen.Focus();
    }

    // ---- 連線（重連時換一個 ViewerClient）----

    public void Attach(ViewerClient client)
    {
        Detach();
        _client = client;
        _client.FrameRendered += OnFrame;
        _client.ClipboardReceived += OnClipboardReceived;
        UpdateOverlay();
    }

    public void Detach()
    {
        if (_client is not null)
        {
            _client.FrameRendered -= OnFrame;
            _client.ClipboardReceived -= OnClipboardReceived;
        }
        _client = null;
        Interlocked.Exchange(ref _pendingFrame, null);
        UpdateOverlay(); // 保留最後一張畫面，上面疊「重連中…」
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
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _clipTimer.Stop();
        _hintTimer.Stop();
        Detach();
        base.OnClosed(e);
    }

    // ---- 畫面 ----

    // 等著畫的最新一張。UI 忙不過來時只換成新畫面、不再多排一次，避免每張數 MB 的畫面在佇列裡越積越多。
    private RenderedFrame? _pendingFrame;

    private void OnFrame(RenderedFrame frame)
    {
        if (Interlocked.Exchange(ref _pendingFrame, frame) is not null) return;
        Dispatcher.BeginInvoke(() =>
        {
            var f = Interlocked.Exchange(ref _pendingFrame, null);
            if (f is null || _client is null) return;
            bool first = _bitmap is null;
            if (_bitmap is null || _bitmap.PixelWidth != f.Width || _bitmap.PixelHeight != f.Height)
            {
                _bitmap = new WriteableBitmap(f.Width, f.Height, 96, 96, PixelFormats.Bgra32, null);
                Screen.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, f.Width, f.Height), f.Bgra, f.Width * 4, 0);
            if (first) UpdateOverlay();
            if (!_shown) { ShowOnce(); Activate(); } // 對方按允許、收到第一張畫面才開視窗
        }, DispatcherPriority.Render);
    }

    private void UpdateOverlay() =>
        Overlay.Visibility = _client is null || _bitmap is null ? Visibility.Visible : Visibility.Collapsed;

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

    // ---- 傳送檔案到被控端 ----

    private async void OnSendFileClick(object sender, RoutedEventArgs e)
    {
        var client = _client;
        if (client is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "選擇要傳到被控端的檔案" };
        if (dlg.ShowDialog(this) != true) return;
        try { await client.SendFileAsync(dlg.FileName); } catch { }
        Screen.Focus();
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

    private void OnButton(MouseButtonEventArgs e, CoreMouseButton button, bool down)
    {
        if (_client is null) return;
        Screen.Focus();
        if (down) Screen.CaptureMouse(); else Screen.ReleaseMouseCapture();
        if (TryNormalize(e.GetPosition(Screen), out var nx, out var ny))
            _ = _client.SendInputAsync(InputEvent.Move(nx, ny));
        _ = _client.SendInputAsync(down ? InputEvent.MouseDown(button) : InputEvent.MouseUp(button));
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null) return;
        _ = _client.SendInputAsync(InputEvent.Wheel((short)e.Delta));
    }

    private void OnKey(KeyEventArgs e, bool down)
    {
        if (_client is null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        uint scan = MapVirtualKey((uint)vk, 0);
        if (scan == 0) return;
        _ = _client.SendInputAsync(down
            ? InputEvent.KeyDown((ushort)scan, IsExtended(key))
            : InputEvent.KeyUp((ushort)scan, IsExtended(key)));
        e.Handled = true;
    }

    private static bool IsExtended(Key k) => k is Key.Right or Key.Left or Key.Up or Key.Down
        or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Insert or Key.Delete
        or Key.RightCtrl or Key.RightAlt or Key.NumLock or Key.PrintScreen or Key.Apps;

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
