using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PcMaintenance.Remote.AgentApp;

/// <summary>查視窗所在螢幕的可用範圍，用來把比螢幕高的視窗限制在螢幕內。</summary>
internal static class ScreenArea
{
    /// <summary>
    /// 視窗所在螢幕的工作區（扣掉工作列），單位是 WPF 的裝置無關像素。
    /// 視窗還沒有控制代碼或查不到時，回主螢幕的工作區。
    /// </summary>
    public static Rect WorkAreaOf(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero && PresentationSource.FromVisual(window)?.CompositionTarget is { } target)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(MonitorFromWindow(handle, MonitorDefaultToNearest), ref info))
            {
                Matrix toDip = target.TransformFromDevice;
                return new Rect(
                    toDip.Transform(new Point(info.Work.Left, info.Work.Top)),
                    toDip.Transform(new Point(info.Work.Right, info.Work.Bottom)));
            }
        }
        return SystemParameters.WorkArea;
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
