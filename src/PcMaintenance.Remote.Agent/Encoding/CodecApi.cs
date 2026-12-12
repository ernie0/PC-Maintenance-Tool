using System.Runtime.InteropServices;

namespace PcMaintenance.Remote.Agent.Encoding;

/// <summary>
/// 編碼器的 ICodecAPI（Vortice 沒有包）：只用到設定 UINT32 參數。
/// GUID 已在系統的 mfh264enc.dll 裡核對過；NVIDIA 與 Microsoft 軟體編碼器都接受編碼中途改位元率與強制關鍵影格。
/// </summary>
internal static unsafe class CodecApi
{
    private static readonly Guid Iid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");   // CODECAPI_AVEncCommonMeanBitRate
    public static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345"); // CODECAPI_AVEncVideoForceKeyFrame
    public static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");       // CODECAPI_AVEncMPVGOPSize

    [StructLayout(LayoutKind.Sequential)]
    private struct Variant { public ushort Vt; public ushort Reserved1, Reserved2, Reserved3; public ulong Value; public ulong Padding; }

    /// <summary>取得 ICodecAPI；編碼器不支援時回傳 0。拿到的指標要用 <see cref="Marshal.Release"/> 放掉。</summary>
    public static IntPtr Query(IntPtr transform) =>
        Marshal.QueryInterface(transform, in Iid, out var api) == 0 ? api : IntPtr.Zero;

    /// <summary>設定一個 UINT32 參數（vtable 第 9 個：SetValue）。回傳是否成功。</summary>
    public static bool SetUInt(IntPtr api, Guid parameter, uint value)
    {
        if (api == IntPtr.Zero) return false;
        var v = new Variant { Vt = 19, Value = value }; // VT_UI4
        var setValue = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)(*(void***)api)[9];
        return setValue(api, &parameter, &v) >= 0;
    }
}
