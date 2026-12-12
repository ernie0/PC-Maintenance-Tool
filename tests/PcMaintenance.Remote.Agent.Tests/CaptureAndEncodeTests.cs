using PcMaintenance.Remote.Agent.Capture;
using PcMaintenance.Remote.Agent.Encoding;

namespace PcMaintenance.Remote.Agent.Tests;

public class Nv12ConverterTests
{
    private static byte[] SolidBgra(int w, int h, byte b, byte g, byte r, int stride)
    {
        byte[] buf = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = y * stride + x * 4;
                buf[o] = b; buf[o + 1] = g; buf[o + 2] = r; buf[o + 3] = 255;
            }
        return buf;
    }

    [Fact]
    public void Black_maps_to_y16_uv128()
    {
        const int w = 8, h = 4, stride = w * 4;
        byte[] dst = new byte[Nv12Converter.RequiredSize(w, h)];
        Nv12Converter.Convert(SolidBgra(w, h, 0, 0, 0, stride), stride, w, h, dst);

        Assert.All(dst[..(w * h)], y => Assert.Equal(16, y));
        Assert.All(dst[(w * h)..], uv => Assert.Equal(128, uv));
    }

    [Fact]
    public void White_maps_to_y235()
    {
        const int w = 8, h = 4, stride = w * 4;
        byte[] dst = new byte[Nv12Converter.RequiredSize(w, h)];
        Nv12Converter.Convert(SolidBgra(w, h, 255, 255, 255, stride), stride, w, h, dst);
        Assert.All(dst[..(w * h)], y => Assert.Equal(235, y));
    }

    [Fact]
    public void Honours_source_stride_with_padding()
    {
        const int w = 4, h = 2;
        int stride = w * 4 + 64; // 列尾有填充，模擬 Desktop Duplication 的列距
        byte[] dst = new byte[Nv12Converter.RequiredSize(w, h)];
        Nv12Converter.Convert(SolidBgra(w, h, 255, 255, 255, stride), stride, w, h, dst);
        Assert.All(dst[..(w * h)], y => Assert.Equal(235, y));
    }

    [Fact]
    public void Odd_dimensions_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            Nv12Converter.Convert(new byte[100], 12, 3, 2, new byte[100]));
    }

    [Fact]
    public void Too_small_destination_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            Nv12Converter.Convert(new byte[8 * 4 * 4], 8 * 4, 8, 4, new byte[4]));
    }
}
