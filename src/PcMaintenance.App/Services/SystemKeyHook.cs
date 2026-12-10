using System.Runtime.InteropServices;

namespace PcMaintenance.App.Services;

/// <summary>
/// 遠端畫面在前景時，把平常會被本機 Windows 先處理掉的按鍵（Windows 鍵、Alt+Tab、Alt+Esc、Ctrl+Esc、
/// Ctrl+Shift+Esc、PrintScreen）改送給對方，像 Windows 遠端桌面一樣。
/// 用低階鍵盤攔截（WH_KEYBOARD_LL）並裝在自己的背景執行緒上：UI 忙的時候也不會拖慢整台電腦的鍵盤。
/// 只有 <see cref="Active"/> 為 true 且指定的視窗在前景時才攔，其他時候原封不動交給系統；不記錄任何按鍵。
/// </summary>
internal sealed class SystemKeyHook : IDisposable
{
    /// <summary>攔到一個要送給對方的按鍵（在攔截執行緒上呼叫，請自行切回 UI 執行緒）。</summary>
    public delegate void KeyHandler(ushort scanCode, bool extended, bool down);

    private readonly IntPtr _window;
    private readonly KeyHandler _onKey;
    private readonly LowLevelKeyboardProc _proc; // 保持參考，避免回呼被 GC 回收
    private readonly Thread _thread;
    private uint _threadId;
    private volatile bool _active;

    public SystemKeyHook(IntPtr window, KeyHandler onKey)
    {
        _window = window;
        _onKey = onKey;
        _proc = HookProc;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            IntPtr hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            ready.Set();
            if (hook == IntPtr.Zero) return; // 裝不上就維持原本行為：這些按鍵留在本機
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "遠端協助系統按鍵" };
        _thread.Start();
        ready.Wait();
    }

    /// <summary>遠端畫面有鍵盤焦點、連線中時設為 true。</summary>
    public bool Active
    {
        get => _active;
        set => _active = value;
    }

    public void Dispose()
    {
        _active = false;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _active && GetForegroundWindow() == _window)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (ShouldForward(k))
            {
                bool down = wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN;
                ushort scan = (ushort)k.scanCode;
                bool extended = (k.flags & LLKHF_EXTENDED) != 0;
                if (scan == 0) // 螢幕小鍵盤等程式模擬的按鍵可能沒帶掃描碼，依虛擬鍵碼補上
                {
                    (scan, extended) = k.vkCode switch
                    {
                        VK_LWIN => ((ushort)0x5B, true),
                        VK_RWIN => ((ushort)0x5C, true),
                        VK_SNAPSHOT => ((ushort)0x37, true),
                        _ => ((ushort)MapVirtualKey(k.vkCode, 0), false),
                    };
                }
                if (scan != 0) _onKey(scan, extended, down);
                return 1; // 本機不處理
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool ShouldForward(in KBDLLHOOKSTRUCT k)
    {
        bool alt = (k.flags & LLKHF_ALTDOWN) != 0;
        bool ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
        return k.vkCode switch
        {
            VK_LWIN or VK_RWIN or VK_SNAPSHOT => true,
            VK_TAB => alt,
            VK_ESCAPE => alt || ctrl,
            _ => false,
        };
    }

    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_QUIT = 0x0012;
    private static readonly IntPtr WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const uint LLKHF_EXTENDED = 0x01, LLKHF_ALTDOWN = 0x20;
    private const uint VK_TAB = 0x09, VK_ESCAPE = 0x1B, VK_SNAPSHOT = 0x2C, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const int VK_CONTROL = 0x11;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd, message, wParam, lParam;
        public uint time;
        public int x, y;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
