using System.Globalization;

namespace PcMaintenance.Mac.Core.Platform;

/// <summary>
/// Mac 的容量寫法：和 Finder、「關於這台 Mac」一樣以 1000 進位（500 GB 的 SSD 顯示 500 GB，不是 Windows 的 465 GB）。
/// </summary>
public static class MacSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes)
    {
        if (bytes < 1000) return $"{bytes} B";
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < Units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        return $"{value.ToString(value >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture)} {Units[unit]}";
    }
}
