using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PcMaintenance.App.Services;

/// <summary>
/// 「傳屏大屏」的本機靜態網頁伺服器：把內嵌的 screen-remote 網頁檔以 http 來源（127.0.0.1）
/// 供本機瀏覽器開啟。網頁用 ES module 與 Service Worker，不能從 file:// 載入，所以要走 http；
/// 綁 127.0.0.1（loopback 視為安全來源，PWA / WebRTC 可用）。用 port 0 讓 OS 配空閒埠，
/// 避開 Windows 保留範圍。只服務 GET、只回根目錄底下的檔案（擋路徑穿越）。
/// </summary>
public sealed class ScreenCastServer(string rootDirectory) : IDisposable
{
    private readonly string _root = Path.GetFullPath(rootDirectory);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly object _lock = new();

    /// <summary>已啟動時的基底網址（如 http://127.0.0.1:50321/），未啟動為 null。</summary>
    public string? BaseUrl { get; private set; }

    public bool IsRunning => BaseUrl is not null;

    /// <summary>啟動（已啟動則直接回原網址）。回傳基底網址。</summary>
    public string Start()
    {
        lock (_lock)
        {
            if (BaseUrl is not null) return BaseUrl;

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _cts = new CancellationTokenSource();
            BaseUrl = $"http://127.0.0.1:{port}/";
            _ = AcceptLoopAsync(listener, _cts.Token);
            return BaseUrl;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _cts = null;
            BaseUrl = null;
        }
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { break; } // 已停止
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.LingerState = new LingerOption(true, 2); // 優雅關閉，別把未送完的回應 RST 掉
                using var stream = client.GetStream();
                string? requestLine = await ReadRequestAsync(stream, ct);
                if (requestLine is null) return;

                // GET /path HTTP/1.1
                var parts = requestLine.Split(' ');
                if (parts.Length < 2 || !parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(stream, 405, "Method Not Allowed", ct);
                    await FinishAsync(stream, client, ct);
                    return;
                }

                string target = parts[1];
                int q = target.IndexOf('?');
                if (q >= 0) target = target[..q];
                if (target.Length == 0 || target == "/") target = "/index.html";

                string? file = ResolveFile(target);
                if (file is null)
                {
                    await WriteStatusAsync(stream, 404, "Not Found", ct);
                    await FinishAsync(stream, client, ct);
                    return;
                }

                byte[] body = await File.ReadAllBytesAsync(file, ct);
                await WriteFileAsync(stream, body, ContentType(file), ct);
                await FinishAsync(stream, client, ct);
            }
            catch { /* 連線中斷等，忽略 */ }
        }
    }

    /// <summary>把 URL 路徑對應到根目錄底下的實體檔；越界或不存在回 null。</summary>
    private string? ResolveFile(string urlPath)
    {
        string decoded = Uri.UnescapeDataString(urlPath).Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(_root, decoded));
        // 擋路徑穿越：必須仍在根目錄底下
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !full.Equals(_root, StringComparison.OrdinalIgnoreCase))
            return null;
        return File.Exists(full) ? full : null;
    }

    /// <summary>讀出請求起始行，並把後續標頭讀到空行為止（讓對端送完整個請求，回應後關閉才不會對撞被 RST）。</summary>
    private static async Task<string?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        string? requestLine = null;
        var sb = new StringBuilder(256);
        var one = new byte[1];
        int totalLines = 0;
        int total = 0;
        while (total++ < 65536 && totalLines < 200)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (n == 0) break; // 對端關閉
            if (one[0] == (byte)'\n')
            {
                string line = sb.ToString();
                sb.Clear();
                totalLines++;
                if (requestLine is null) requestLine = line;
                else if (line.Length == 0) break; // 空行：標頭結束
            }
            else if (one[0] != (byte)'\r')
            {
                sb.Append((char)one[0]);
            }
        }
        return requestLine;
    }

    /// <summary>回應寫完後優雅收尾：排空、半關送出端、再讓對端關閉，避免 RST 截斷回應。</summary>
    private static async Task FinishAsync(NetworkStream stream, TcpClient client, CancellationToken ct)
    {
        try { await stream.FlushAsync(ct); } catch { }
        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
        try
        {
            var tmp = new byte[512];
            while (await stream.ReadAsync(tmp, ct) > 0) { } // 排空到對端關閉
        }
        catch { }
    }

    private static async Task WriteFileAsync(NetworkStream stream, byte[] body, string contentType, CancellationToken ct)
    {
        string head =
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
    }

    private static async Task WriteStatusAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes($"{code} {reason}");
        string head =
            $"HTTP/1.1 {code} {reason}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(body, ct);
    }

    private static string ContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".webmanifest" => "application/manifest+json; charset=utf-8",
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };
}
