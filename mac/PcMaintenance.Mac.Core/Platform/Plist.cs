using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PcMaintenance.Mac.Core.Platform;

/// <summary>
/// 讀 macOS 的 plist 設定檔（XML 與二進位 bplist00 兩種格式），不必呼叫 plutil。
/// 結果：字典是 Dictionary&lt;string, object?&gt;，陣列是 List&lt;object?&gt;，其餘是 string、long、double、bool、DateTime、byte[]。
/// </summary>
public static class Plist
{
    public static Dictionary<string, object?>? LoadDictionary(string path)
    {
        try
        {
            return Parse(File.ReadAllBytes(path)) as Dictionary<string, object?>;
        }
        // 損壞的檔案（長度或位置超出範圍）一律當成讀不到，不讓整頁失敗
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or XmlException
                                       or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    public static object? Parse(byte[] data)
    {
        if (data.Length >= 8 && Encoding.ASCII.GetString(data, 0, 8) == "bplist00") return new BinaryReader(data).Read();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(data), settings);
        var doc = XDocument.Load(reader);
        var root = doc.Root ?? throw new FormatException("plist 是空的");
        var first = root.Name.LocalName == "plist" ? root.Elements().FirstOrDefault() : root;
        return first is null ? null : FromXml(first);
    }

    private static object? FromXml(XElement e) => e.Name.LocalName switch
    {
        "dict" => XmlDict(e),
        "array" => e.Elements().Select(FromXml).ToList(),
        "string" => e.Value,
        "integer" => long.TryParse(e.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0L,
        "real" => double.TryParse(e.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0d,
        "true" => true,
        "false" => false,
        "date" => DateTime.TryParse(e.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null,
        "data" => TryBase64(e.Value),
        _ => null,
    };

    private static Dictionary<string, object?> XmlDict(XElement e)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        string? key = null;
        foreach (var child in e.Elements())
        {
            if (child.Name.LocalName == "key") { key = child.Value; continue; }
            if (key is null) continue;
            result[key] = FromXml(child);
            key = null;
        }
        return result;
    }

    private static byte[]? TryBase64(string text)
    {
        try { return Convert.FromBase64String(string.Concat(text.Where(c => !char.IsWhiteSpace(c)))); }
        catch (FormatException) { return null; }
    }

    // 二進位格式：https://opensource.apple.com/source/CF/CF-1153.18/CFBinaryPList.c 的說明
    private sealed class BinaryReader(byte[] data)
    {
        private int _offsetSize, _refSize;
        private long[] _offsets = [];
        private int _depth;

        public object? Read()
        {
            if (data.Length < 40) throw new FormatException("bplist 太短");
            var trailer = data.AsSpan(data.Length - 32);
            _offsetSize = trailer[6];
            _refSize = trailer[7];
            long count = (long)BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]);
            long top = (long)BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]);
            long tableOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]);
            if (_offsetSize is < 1 or > 8 || _refSize is < 1 or > 8 || count <= 0 || count > data.Length
                || tableOffset < 8 || tableOffset + count * _offsetSize > data.Length - 32 || top >= count)
                throw new FormatException("bplist 格式不正確");
            _offsets = new long[count];
            for (long i = 0; i < count; i++) _offsets[i] = ReadSized((int)(tableOffset + i * _offsetSize), _offsetSize);
            return ReadObject(top);
        }

        private long ReadSized(int at, int size)
        {
            if (at < 0 || at + size > data.Length) throw new FormatException("bplist 超出範圍");
            long value = 0;
            for (int i = 0; i < size; i++) value = (value << 8) | data[at + i];
            return value;
        }

        private object? ReadObject(long index)
        {
            if (index < 0 || index >= _offsets.Length) throw new FormatException("bplist 物件編號不正確");
            if (++_depth > 64) throw new FormatException("bplist 巢狀太深");
            try
            {
                int at = checked((int)_offsets[index]);
                if (at < 8 || at >= data.Length - 32) throw new FormatException("bplist 物件位置不正確");
                byte marker = data[at];
                int type = marker >> 4, info = marker & 0x0F;
                switch (type)
                {
                    case 0x0:
                        return info switch { 0x8 => false, 0x9 => true, _ => null };
                    case 0x1:
                        return ReadInt(at + 1, 1 << info);
                    case 0x2:
                        return info == 2
                            ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + 1, 4)))
                            : BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at + 1, 8)));
                    case 0x3:
                        var seconds = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at + 1, 8)));
                        return new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
                    case 0x4:
                        { var (len, start) = Length(at, info); return data.AsSpan(start, len).ToArray(); }
                    case 0x5:
                        { var (len, start) = Length(at, info); return Encoding.ASCII.GetString(data, start, len); }
                    case 0x6:
                        { var (len, start) = Length(at, info); return Encoding.BigEndianUnicode.GetString(data, start, checked(len * 2)); }
                    case 0x8:
                        return ReadInt(at + 1, info + 1);
                    case 0xA:
                        {
                            var (len, start) = Length(at, info);
                            var list = new List<object?>(len);
                            for (int i = 0; i < len; i++) list.Add(ReadObject(ReadSized(start + i * _refSize, _refSize)));
                            return list;
                        }
                    case 0xD:
                        {
                            var (len, start) = Length(at, info);
                            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                            for (int i = 0; i < len; i++)
                            {
                                var key = ReadObject(ReadSized(start + i * _refSize, _refSize)) as string ?? throw new FormatException("bplist 字典的鍵不是文字");
                                dict[key] = ReadObject(ReadSized(start + (len + i) * _refSize, _refSize));
                            }
                            return dict;
                        }
                    default:
                        return null;
                }
            }
            finally { _depth--; }
        }

        private long ReadInt(int at, int size) => size switch
        {
            1 => data[at],
            2 => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at, 2)),
            4 => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4)),
            8 => BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at, 8)),
            16 => BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at + 8, 8)),
            _ => throw new FormatException("bplist 整數長度不正確"),
        };

        private (int Length, int Start) Length(int at, int info)
        {
            if (info != 0xF) return (info, at + 1);
            byte marker = data[at + 1];
            if (marker >> 4 != 0x1) throw new FormatException("bplist 長度格式不正確");
            int size = 1 << (marker & 0x0F);
            long len = ReadInt(at + 2, size);
            if (len < 0 || len > data.Length) throw new FormatException("bplist 長度不正確");
            return ((int)len, at + 2 + size);
        }
    }

    public static string? Text(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v as string : null;
    public static bool Flag(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) && v is true;
}
