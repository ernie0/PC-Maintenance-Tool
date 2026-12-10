using System.Runtime.InteropServices;

namespace PcMaintenance.Remote.Viewer.Decoding;

/// <summary>
/// NV12 → BGRA（32bpp，WPF Bgra32 可直接用）。輸入可能帶列距（stride ≥ 寬）且編碼側會把高度補到 16 的倍數，
/// 所以只取左上 displayW×displayH（H.264 影像原點在左上、補邊在右下，裁左上就是原內容）。
/// 用 BT.601 有限範圍（Y 16..235）的反轉換，對上編碼側的 Nv12Converter。
/// </summary>
public static class Nv12ToBgra
{
    // 平行處理時每段的列數；取偶數，兩列共用一列色度，分段才不會切在中間。
    private const int RowsPerBand = 32;

    public static byte[] Convert(ReadOnlySpan<byte> nv12, int codedWidth, int codedHeight, int strideY,
        int displayWidth, int displayHeight)
    {
        int w = Math.Min(displayWidth, codedWidth);
        int h = Math.Min(displayHeight, codedHeight);
        byte[] bgra = new byte[w * h * 4];
        ConvertRows(nv12, strideY, strideY * codedHeight, w, 0, h, bgra);
        return bgra;
    }

    /// <summary>
    /// 轉到呼叫端給的緩衝區（長度至少 width×height×4，可重複使用），依列分段平行處理。
    /// width、height 要已經裁到不超過編碼尺寸。
    /// </summary>
    public static void ConvertInto(byte[] nv12, int codedHeight, int strideY, int width, int height, byte[] bgra)
    {
        int uvPlane = strideY * codedHeight; // UV 交錯平面緊接在 Y 平面後，列距同 strideY
        int bands = (height + RowsPerBand - 1) / RowsPerBand;
        Parallel.For(0, bands, i =>
            ConvertRows(nv12, strideY, uvPlane, width, i * RowsPerBand, Math.Min(height, (i + 1) * RowsPerBand), bgra));
    }

    private static void ConvertRows(ReadOnlySpan<byte> nv12, int strideY, int uvPlane, int w, int y0, int y1, Span<byte> bgra)
    {
        int uvLength = (w + 1) & ~1; // 寬度是奇數時，最後一個像素仍要讀到它那組 U、V
        for (int y = y0; y < y1; y++)
        {
            var yRow = nv12.Slice(y * strideY, w);
            var uvRow = nv12.Slice(uvPlane + (y >> 1) * strideY, uvLength);
            var outRow = MemoryMarshal.Cast<byte, uint>(bgra.Slice(y * w * 4, w * 4));
            for (int x = 0; x < w; x += 2)
            {
                int u = uvRow[x] - 128;
                int v = uvRow[x + 1] - 128;
                int rv = 409 * v + 128;
                int gu = -100 * u - 208 * v + 128;
                int bu = 516 * u + 128;

                int c = 298 * (yRow[x] - 16);
                outRow[x] = Pack(c, rv, gu, bu);
                if (x + 1 < w)
                {
                    c = 298 * (yRow[x + 1] - 16);
                    outRow[x + 1] = Pack(c, rv, gu, bu);
                }
            }
        }
    }

    // 記憶體裡依序是 B、G、R、A（Windows 一律是小端序）
    private static uint Pack(int c, int rv, int gu, int bu)
    {
        var clamp = ClampTable;
        return 0xFF000000u
            | (uint)clamp[((c + rv) >> 8) + ClampOffset] << 16
            | (uint)clamp[((c + gu) >> 8) + ClampOffset] << 8
            | clamp[((c + bu) >> 8) + ClampOffset];
    }

    // 查表取代比較，避免分支預測失誤。算出來的值落在 -276..536（Y、U、V 都是 0..255 時），表涵蓋 -384..639。
    private const int ClampOffset = 384;
    private static readonly byte[] ClampTable = BuildClampTable();

    private static byte[] BuildClampTable()
    {
        var table = new byte[1024];
        for (int i = 0; i < table.Length; i++) table[i] = (byte)Math.Clamp(i - ClampOffset, 0, 255);
        return table;
    }
}
