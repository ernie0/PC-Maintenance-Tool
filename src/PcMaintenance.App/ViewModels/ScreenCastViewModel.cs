using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.App.Services;

namespace PcMaintenance.App.ViewModels;

/// <summary>
/// 傳屏大屏分頁：把內嵌的第三方開源網頁工具「班務大屏傳屏助手」交給本機瀏覽器開啟，
/// 手機掃碼即可投影、傳檔、白板標註（經 Firebase 信令＋WebRTC P2P 跨網連線）。
/// 重點：手機端要能連，網站必須是「可公開連到的 https 網址」（部署到 Vercel/Netlify），
/// 因為手機相機等功能需安全來源；本機內建網頁只用來預覽介面或 PC 自我測試。
/// 出處與授權見 Assets/screencast/ATTRIBUTION.md（MIT）。
/// </summary>
public sealed partial class ScreenCastViewModel : PageViewModel
{
    public ScreenCastViewModel(AppServices services)
    {
        _services = services;
        _siteUrl = LoadSavedUrl();
    }

    private readonly AppServices _services;
    private ScreenCastServer? _server;

    private static string WebRoot => Path.Combine(AppContext.BaseDirectory, "Assets", "screencast");
    private static string UrlStorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcMaintenance", "screencast-url.txt");

    public override string Title => "傳屏大屏";
    public override string Subtitle => "手機掃碼投影到大屏：傳檔、PDF/照片簡報、實物鏡頭、白板標註（開瀏覽器）";

    /// <summary>正式使用的部署網址（手機與大屏共用的 https 來源）。</summary>
    [ObservableProperty] private string _siteUrl;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _firebaseReady;
    [ObservableProperty] private string _firebaseHint = "";

    public override void OnNavigatedTo() => RefreshFirebaseState();

    private void RefreshFirebaseState()
    {
        try
        {
            string cfg = Path.Combine(WebRoot, "firebase-config.js");
            string text = File.Exists(cfg) ? File.ReadAllText(cfg) : "";
            FirebaseReady = text.Length > 0 && !text.Contains("YOUR_API_KEY");
            FirebaseHint = FirebaseReady
                ? "本機內建網頁的 Firebase 已設定。"
                : "本機內建網頁尚未設定 Firebase（私用請先設定，手機與大屏才配對得起來）。";
        }
        catch { FirebaseReady = false; }
    }

    /// <summary>開啟部署網址的大屏接收端（正式使用）。</summary>
    [RelayCommand]
    private void OpenSite()
    {
        string url = SiteUrl.Trim();
        if (url.Length == 0)
        {
            Status = "請先填入已部署的傳屏大屏網址（https 開頭）。";
            return;
        }
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;

        SaveUrl(url);
        OpenInBrowser(url);
        Status = $"已在瀏覽器開啟大屏接收端：{url}";
    }

    /// <summary>用本機內建網頁開啟（loopback），僅供看介面或 PC 自我測試；手機連不到 127.0.0.1。</summary>
    [RelayCommand]
    private void OpenLocalPreview()
    {
        try
        {
            if (!Directory.Exists(WebRoot))
            {
                Status = "找不到內建網頁檔，請重新安裝本工具。";
                return;
            }
            _server ??= new ScreenCastServer(WebRoot);
            string baseUrl = _server.Start();
            OpenInBrowser(baseUrl + "screen.html");
            Status = $"本機預覽已開啟：{baseUrl}screen.html（僅本機；手機正式連線請用上方部署網址）";
        }
        catch (Exception ex)
        {
            Status = "本機預覽啟動失敗：" + ex.Message;
        }
    }

    /// <summary>開啟內建網頁的 Firebase 設定檔讓使用者填入自己的金鑰。</summary>
    [RelayCommand]
    private void ConfigureFirebase()
    {
        string cfg = Path.Combine(WebRoot, "firebase-config.js");
        if (!File.Exists(cfg)) { Status = "找不到 firebase-config.js。"; return; }
        Status = OpenInNotepad(cfg)
            ? "已用記事本開啟 firebase-config.js。這份只影響本機預覽；正式使用請改部署出去的那份（步驟見部署說明）。"
            : "無法開啟記事本。";
    }

    /// <summary>開啟部署與 Firebase 設定說明（README）。</summary>
    [RelayCommand]
    private void OpenDeployGuide()
    {
        string readme = Path.Combine(WebRoot, "README.md");
        if (!File.Exists(readme)) { Status = "找不到部署說明（README.md），請重新安裝本工具。"; return; }
        Status = OpenInNotepad(readme) ? "已用記事本開啟部署與 Firebase 設定說明。" : "無法開啟記事本。";
    }

    // 一律用記事本開：.js 在 Windows 預設關聯 Windows Script Host，用 ShellExecute 開會被當成腳本執行；.md 常沒有關聯程式。
    private static bool OpenInNotepad(string file)
    {
        try
        {
            var psi = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(file);
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    private static void OpenInBrowser(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { /* 無關聯程式等 */ }
    }

    private static string LoadSavedUrl()
    {
        try { return File.Exists(UrlStorePath) ? File.ReadAllText(UrlStorePath).Trim() : ""; }
        catch { return ""; }
    }

    private void SaveUrl(string url)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UrlStorePath)!);
            File.WriteAllText(UrlStorePath, url);
            SiteUrl = url;
        }
        catch { /* 存不了不影響使用 */ }
    }

    public override void OnNavigatedFrom() => _server?.Stop();
}
