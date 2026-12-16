using System.Text;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Tests;

public class PlistTests
{
    // 用 Python plistlib（FMT_BINARY）產生，與 Mac 寫出的 bplist00 相同格式
    private const string BinaryFixture =
        "YnBsaXN0MDDaAQIDBAUGBwgJCgsMDQ4SExYXGBlTQmlnVERhdGFVTGFiZWxUTGlzdFROYW1lXxAQUHJvZ3JhbUFyZ3VtZW50c1VSYXRpb1lSdW5BdExvYWRdU3RhcnRJbnRlcnZhbFRXaGVuEwAAAQAAAAAAQgECXxARY29tLmV4YW1wbGUuYWdlbnSjDxAREAFTdHdvCGR7xE+LegtfD6IUFV8QLy9BcHBsaWNhdGlvbnMvRXhhbXBsZS5hcHAvQ29udGVudHMvTWFjT1MvaGVscGVyVy0tcXVpZXQjP+AAAAAAAAAJEQ4QM0HHg7aSgAAACB0hJiwxNklPWWdsdXiMkJKWl6Cj1d3m5+oAAAAAAAABAQAAAAAAAAAaAAAAAAAAAAAAAAAAAAAA8w==";

    [Fact]
    public void Binary_plist_values_are_read()
    {
        var d = Assert.IsType<Dictionary<string, object?>>(Plist.Parse(Convert.FromBase64String(BinaryFixture)));
        Assert.Equal("com.example.agent", d["Label"]);
        Assert.Equal("範例程式", d["Name"]);
        Assert.Equal(true, d["RunAtLoad"]);
        Assert.Equal(3600L, d["StartInterval"]);
        Assert.Equal(1L << 40, d["Big"]);
        Assert.Equal(0.5, d["Ratio"]);
        Assert.Equal(new byte[] { 1, 2 }, d["Data"]);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), d["When"]);
        Assert.Equal(new List<object?> { "/Applications/Example.app/Contents/MacOS/helper", "--quiet" }, d["ProgramArguments"]);
        Assert.Equal(new List<object?> { 1L, "two", false }, d["List"]);
    }

    [Fact]
    public void Xml_plist_values_are_read_and_damaged_files_return_null()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>CFBundleIdentifier</key><string>com.example.app</string>
              <key>LSUIElement</key><true/>
              <key>Count</key><integer>42</integer>
              <key>Args</key><array><string>a</string><string>b</string></array>
            </dict></plist>
            """;
        var d = Assert.IsType<Dictionary<string, object?>>(Plist.Parse(Encoding.UTF8.GetBytes(xml)));
        Assert.Equal("com.example.app", d.Text("CFBundleIdentifier"));
        Assert.True(d.Flag("LSUIElement"));
        Assert.Equal(42L, d["Count"]);
        Assert.Equal(2, Assert.IsType<List<object?>>(d["Args"]).Count);

        var file = Path.Combine(Path.GetTempPath(), "bad-" + Guid.NewGuid().ToString("N") + ".plist");
        try
        {
            var broken = Convert.FromBase64String(BinaryFixture);
            Array.Clear(broken, broken.Length - 20, 12); // 把物件表位置弄壞
            File.WriteAllBytes(file, broken);
            Assert.Null(Plist.LoadDictionary(file));
            File.WriteAllText(file, "<plist><dict><key>");
            Assert.Null(Plist.LoadDictionary(file));
        }
        finally { File.Delete(file); }
    }
}
