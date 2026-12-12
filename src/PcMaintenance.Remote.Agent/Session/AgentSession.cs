using System.Collections.Concurrent;
using PcMaintenance.Remote.Agent.Capture;
using PcMaintenance.Remote.Agent.Clipboard;
using PcMaintenance.Remote.Agent.Encoding;
using PcMaintenance.Remote.Agent.Files;
using PcMaintenance.Remote.Agent.Input;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Core.Transport;

namespace PcMaintenance.Remote.Agent.Session;

public sealed record AgentSessionOptions
{
    public int Fps { get; init; } = 30;
    public int BitrateKbps { get; init; } = 4000;
    public int StartMonitorIndex { get; init; } = 0;

    /// <summary>建立擷取器（測試用來模擬擷取暫時失敗）。</summary>
    internal Func<int, DesktopDuplicator> CreateCapturer { get; init; } = index => new DesktopDuplicator(index);
}

/// <summary>
/// 被控端一條連線的全部流程：對已連上的串流做交握（回應端），持續擷取→編碼→送影像，
/// 同時收控制端的輸入事件打進本機、依要求切換螢幕。編碼器中途故障時就地重建並補關鍵影格，
/// 擷取不到畫面（UAC 權限確認、鎖定畫面等安全桌面）時持續重試並告訴控制端，都不讓整條連線掛掉。
/// 連線期間讓這台電腦不進入睡眠、不關螢幕。連線關閉或取消時收尾。非重複使用：一條連線一個實例。
/// </summary>
public sealed class AgentSession : IAsyncDisposable
{
    private readonly ISecureLink _link;
    private readonly AgentSessionOptions _opts;
    private readonly InputInjector _injector = new();
    private readonly ClipboardBridge _clipboard = new();
    private readonly FileReassembler _fileReceiver = new(
        Environment.GetEnvironmentVariable("PCM_REMOTE_DOWNLOADS") ?? FileReassembler.DefaultDirectory);
    // 送出分兩條：控制訊息（螢幕清單、剪貼簿、連線品質）一定送、優先送；畫面由 VideoFlow 控制拍攝速度，
    // 編好的畫面一張都不丟（丟了中間的畫面，後面會花掉直到下一張關鍵影格）。
    private readonly ConcurrentQueue<(FrameType Type, byte[] Payload)> _control = new();
    private readonly ConcurrentQueue<(long Ts, byte[] Payload)> _video = new();
    private readonly SemaphoreSlim _sendSignal = new(0);
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly VideoFlow _flow;
    private int _videoPending; // 編好但還沒送完的張數

    private DesktopDuplicator? _capturer; // null＝目前擷取不到畫面，擷取迴圈會定時重試
    private int _monitorIndex;
    private H264Encoder? _encoder;
    private volatile int _switchRequest = -1;
    private long _inputsReceived;
    private CancellationToken _ct;

    /// <summary>畫面連續這麼久沒變化就不再編碼（之前那段讓編碼器把剛停下的畫面補清楚）。</summary>
    private const double IdleAfterMs = 2000;

    /// <summary>擷取不到畫面時，第一次重試前等多久；之後每次加倍，最長 <see cref="MaxRetryMs"/>。</summary>
    private const double FirstRetryMs = 250, MaxRetryMs = 2000;

    // 診斷用：設環境變數 PCM_REMOTE_DEBUG=<檔路徑> 才會寫；正式版不設即完全無作用。
    private static readonly string? DebugLog = Environment.GetEnvironmentVariable("PCM_REMOTE_DEBUG");
    private static void Dbg(string m)
    {
        if (DebugLog is null) return;
        try { System.IO.File.AppendAllText(DebugLog, $"{DateTime.Now:HH:mm:ss.fff} {m}{System.Environment.NewLine}"); } catch { }
    }

    public AgentSession(ISecureLink link, AgentSessionOptions? options = null)
    {
        _link = link;
        _opts = options ?? new AgentSessionOptions();
        _flow = new VideoFlow(_opts.BitrateKbps, 0);
    }

    private double NowMs => _clock.Elapsed.TotalMilliseconds;

    private void EnqueueControl(FrameType type, byte[] payload)
    {
        _control.Enqueue((type, payload));
        _sendSignal.Release();
    }

    /// <summary>兩端可核對的六位數驗證碼，連線建立時觸發一次，給上層顯示。</summary>
    public event Action<string>? VerificationCodeReady;

    public async Task RunAsync(CancellationToken ct)
    {
        VerificationCodeReady?.Invoke(_link.VerificationCode);
        using var awake = KeepAwake.TryStart("遠端協助：有人正在操作這台電腦"); // 對方停手看安裝進度時，這台不會睡著讓連線斷掉

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;
        _ct = token;

        // 螢幕清單先送一次
        EnqueueMonitorList();

        // 被控端剪貼簿有新文字就送往控制端
        _clipboard.TextCopied += text => EnqueueControl(FrameType.Clipboard, System.Text.Encoding.UTF8.GetBytes(text));
        _fileReceiver.FileSaved += path => Dbg("file saved: " + path);

        var captureThread = new Thread(() => CaptureLoop(token)) { IsBackground = true, Name = "agent-capture" };
        captureThread.Start();

        var sendPump = SendPumpAsync(_link, token);
        var receiveLoop = ReceiveLoopAsync(_link, token);

        // 任一邊結束（連線關閉、取消、送出失敗）就收掉整條連線
        await Task.WhenAny(sendPump, receiveLoop).ConfigureAwait(false);
        Dbg($"WhenAny done: sendPump={sendPump.Status} receiveLoop={receiveLoop.Status}");
        linked.Cancel();
        captureThread.Join(TimeSpan.FromSeconds(3));
        await Task.WhenAll(
            sendPump.ContinueWith(_ => { }, TaskScheduler.Default),
            receiveLoop.ContinueWith(_ => { }, TaskScheduler.Default)).ConfigureAwait(false);

        Dbg($"session end: inputs received = {_inputsReceived}");
        // 收尾：放開連線期間還按著的鍵與滑鼠鍵，避免遠端卡住（例如按著 Ctrl 時斷線）。
        try { _injector.ReleaseAll(); } catch { }
    }

    private async Task SendPumpAsync(ISecureLink link, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _sendSignal.WaitAsync(ct).ConfigureAwait(false);
                if (_control.TryDequeue(out var c))
                {
                    await link.SendAsync(c.Type, c.Payload, ct).ConfigureAwait(false);
                }
                else if (_video.TryDequeue(out var v))
                {
                    _flow.OnFrameSent(v.Ts, v.Payload.Length, NowMs); // 從開始送出算起，本機排隊也算在延遲裡
                    try { await link.SendAsync(FrameType.Video, v.Payload, ct).ConfigureAwait(false); }
                    finally { Interlocked.Decrement(ref _videoPending); }
                }
            }
        }
        catch (OperationCanceledException) { Dbg("sendpump: cancelled"); }
        catch (Exception ex) { Dbg("sendpump ex: " + ex); /* 連線斷了，交由 RunAsync 收尾 */ }
    }

    private async Task ReceiveLoopAsync(ISecureLink link, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await link.ReceiveAsync(ct).ConfigureAwait(false);
                if (msg is null) { Dbg("receiveloop: peer closed (null)"); break; } // 控制端關閉連線
                Dispatch(msg.Value.Type, msg.Value.Payload);
            }
        }
        catch (OperationCanceledException) { Dbg("receiveloop: cancelled"); }
        catch (Exception ex) { Dbg("receiveloop ex: " + ex); /* 連線斷了 */ }
    }

    private void Dispatch(FrameType type, byte[] payload)
    {
        // 單一事件處理失敗（例如某次 SendInput 失敗）只略過這一筆，不讓整條連線斷掉。
        try
        {
            switch (type)
            {
                case FrameType.Input:
                    if (InputEvent.TryDecode(payload, out var ev)) { _injector.Inject(ev); _inputsReceived++; }
                    break;
                case FrameType.MonitorSwitch:
                    if (MonitorProtocol.TryDecodeSwitch(payload, out int idx)) _switchRequest = idx;
                    break;
                case FrameType.Clipboard:
                    _clipboard.SetText(System.Text.Encoding.UTF8.GetString(payload));
                    Dbg($"clipboard in: {payload.Length} bytes");
                    break;
                case FrameType.FileChunk:
                    _fileReceiver.Handle(payload);
                    break;
                case FrameType.RemoteFiles:
                    _ = HandleRemoteFilesAsync(payload);
                    break;
                case FrameType.VideoAck:
                    if (StreamFeedback.TryDecodeAck(payload, out long ackTs)) _flow.OnAck(ackTs, NowMs);
                    break;
            }
        }
        catch (Exception ex) { Dbg("dispatch ex (已略過該事件): " + ex.Message); }
    }

    // 遠端檔案瀏覽／拉檔：清單與檔案都直接走 link 送回（避開會丟影格的影像佇列，確保可靠）。
    private async Task HandleRemoteFilesAsync(byte[] payload)
    {
        try
        {
            switch (RemoteFilesProtocol.PeekKind(payload))
            {
                case RemoteFilesKind.ListRequest:
                    if (RemoteFilesProtocol.TryDecodeListRequest(payload, out var listPath))
                    {
                        var entries = RemoteFileService.List(listPath);
                        await _link.SendAsync(FrameType.RemoteFiles,
                            RemoteFilesProtocol.EncodeListResponse(listPath, entries), _ct).ConfigureAwait(false);
                    }
                    break;
                case RemoteFilesKind.PullRequest:
                    if (RemoteFilesProtocol.TryDecodePullRequest(payload, out var filePath) && File.Exists(filePath))
                        await FileSender.SendAsync(_link, filePath, null, _ct).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) { Dbg("remotefiles ex: " + ex.Message); }
    }

    // ---- 擷取與編碼（獨立執行緒）----

    private void CaptureLoop(CancellationToken ct)
    {
        try
        {
            Vortice.MediaFoundation.MediaFactory.MFStartup(false).CheckError();
            _monitorIndex = _opts.StartMonitorIndex;

            byte[] nv12 = [];
            long frameTicks = TimeSpan.TicksPerSecond / _opts.Fps;
            double frameMs = 1000.0 / _opts.Fps;
            long frame = 0;              // 排程上的第幾格；時間戳＝格數×每格時間，跳過的格子就不送
            double lastChange = NowMs;   // 上次畫面有變（或剛換編碼器）的時間
            double nextStats = NowMs + 1000;
            double nextRetry = 0, retryDelay = FirstRetryMs;

            while (!ct.IsCancellationRequested)
            {
                int req = Interlocked.Exchange(ref _switchRequest, -1);
                if (req >= 0)
                {
                    _monitorIndex = req;
                    LoseCapture();       // 換螢幕：照常走下面的重建
                    nextRetry = 0;
                }

                // 擷取不到畫面（UAC 權限確認、鎖定畫面、螢幕剛拔掉…）：定時重試，期間照常回報讓控制端知道
                if (_capturer is null)
                {
                    double t = NowMs;
                    if (t >= nextRetry)
                    {
                        if (TryStartCapture())
                        {
                            nv12 = new byte[_capturer!.Nv12Size];
                            EnqueueMonitorList();
                            lastChange = NowMs;
                            retryDelay = FirstRetryMs;
                            frame = (long)(NowMs / frameMs); // 不補拍這段時間的格子
                            continue;
                        }
                        nextRetry = t + retryDelay;
                        retryDelay = Math.Min(retryDelay * 2, MaxRetryMs);
                    }
                    if (t >= nextStats)
                    {
                        EnqueueStats(screenBlocked: true);
                        nextStats = t + 1000;
                    }
                    ct.WaitHandle.WaitOne(100);
                    continue;
                }

                // 等到這一格的時間。Sleep 可能多睡十幾毫秒，但下一格仍照排程算，平均維持設定的張數。
                // （舊版只睡一次就拍，實際每秒約 47 張，比設定多出五成流量與 CPU。）
                double due = frame * frameMs, now;
                while ((now = NowMs) < due) Thread.Sleep(Math.Max(1, (int)(due - now)));
                if (now - due > frameMs * 2) frame = (long)(now / frameMs); // 落後太多就接到現在，不連拍補回

                if (_flow.Tick(now) is int kbps)
                {
                    _encoder?.SetBitrate(kbps);
                    Dbg($"captureloop: bitrate -> {kbps} kbps ({_flow.Stats})");
                }
                if (now >= nextStats)
                {
                    EnqueueStats(screenBlocked: false);
                    nextStats = now + 1000;
                }

                // 網路上還有畫面在排隊就先不拍；之後拍到的會是最新的畫面
                if (!_flow.ShouldCapture(Volatile.Read(ref _videoPending) + (_encoder?.PendingInput ?? 0), now))
                {
                    frame++;
                    continue;
                }

                bool updated;
                try
                {
                    if (!_capturer.TryGetNv12(5, nv12, out updated))
                    {
                        // 存取遺失後已就地重建（例如解析度改了）：編碼器跟著換尺寸，下一張是關鍵影格
                        Dbg($"captureloop: capture rebuilt @frame {frame}");
                        nv12 = new byte[_capturer.Nv12Size];
                        RebuildEncoder();
                        EnqueueMonitorList();
                        lastChange = NowMs;
                        frame++;
                        continue;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 擷取不到了（多半是切到安全桌面）：放掉擷取與編碼器，交給上面的重試
                    Dbg($"captureloop: capture lost @frame {frame}: {ex.GetType().Name} {ex.Message}");
                    LoseCapture();
                    nextRetry = NowMs + FirstRetryMs;
                    retryDelay = FirstRetryMs;
                    continue;
                }

                if (updated) lastChange = now;
                // 畫面停下後再送一小段，讓編碼器把剛才快速變動時較糊的畫面補清楚；之後沒變就不再編碼
                if (now - lastChange <= IdleAfterMs)
                {
                    try { _encoder!.Submit(nv12, frame * frameTicks); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 編碼器故障（偶發硬體錯誤）→ 就地重建，下一張會是關鍵影格把畫面補回來；重建不了就當擷取不到，交給重試
                        Dbg($"captureloop: encoder fault @frame {frame}, rebuild. {ex.Message} | {_encoder?.FaultException}");
                        try { RebuildEncoder(); }
                        catch (Exception rex) when (rex is not OperationCanceledException)
                        {
                            Dbg("captureloop: encoder rebuild failed: " + rex.Message);
                            LoseCapture();
                        }
                        lastChange = NowMs;
                    }
                }
                frame++;
            }
            Dbg($"captureloop: exited cleanly @frame {frame}");
        }
        catch (OperationCanceledException) { Dbg("captureloop: cancelled"); }
        catch (Exception ex) { Dbg("captureloop ex: " + ex); /* 擷取執行緒結束，連線會隨之收尾 */ }
        finally
        {
            LoseCapture();
        }
    }

    private void EnqueueStats(bool screenBlocked) =>
        EnqueueControl(FrameType.StreamStats, StreamFeedback.EncodeStats(
            screenBlocked ? _flow.Stats with { FramesPerSecond = 0, ScreenBlocked = true } : _flow.Stats));

    /// <summary>開始擷取 <see cref="_monitorIndex"/> 並建好編碼器；失敗（例如目前是安全桌面）時全部放掉、回傳 false。</summary>
    private bool TryStartCapture()
    {
        try
        {
            _capturer = _opts.CreateCapturer(_monitorIndex);
            var m = _capturer.Monitor;
            _injector.SetMonitorBounds(m.Left, m.Top, m.Width, m.Height);
            BuildEncoder();
            Dbg($"captureloop: capture started on monitor {_monitorIndex}");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Dbg($"captureloop: capture unavailable: {ex.GetType().Name} {ex.Message}");
            LoseCapture();
            return false;
        }
    }

    private void LoseCapture()
    {
        DropEncoder();
        var old = _capturer;
        _capturer = null;
        try { old?.Dispose(); } catch { }
    }

    private void RebuildEncoder()
    {
        DropEncoder();
        BuildEncoder();
    }

    // 先把欄位清掉再釋放：重建失敗時，收尾不會再去停一個已釋放的編碼器（會丟例外、讓擷取執行緒以例外結束）。
    private void DropEncoder()
    {
        var old = _encoder;
        _encoder = null;
        try { old?.Stop(); old?.Dispose(); } catch { }
    }

    private void BuildEncoder()
    {
        // 用目前調過的位元率：網路慢時切換螢幕，不會又從最高畫質開始塞車
        var enc = new H264Encoder(_capturer!.Width, _capturer.Height, _opts.Fps, _flow.BitrateKbps);
        enc.FrameEncoded += OnFrameEncoded;
        enc.Start();
        _encoder = enc;
    }

    private void OnFrameEncoded(EncodedFrame f)
    {
        Interlocked.Increment(ref _videoPending);
        _video.Enqueue((f.TimestampTicks, VideoPayload.Encode(f.TimestampTicks, f.IsKeyframe, f.Data)));
        _sendSignal.Release();
    }

    private void EnqueueMonitorList()
    {
        var monitors = DesktopDuplicator.ListMonitors()
            .Select(m => new MonitorDescriptor
            {
                Index = m.Index,
                Width = m.Width,
                Height = m.Height,
                IsPrimary = m.IsPrimary,
                Name = $"螢幕 {m.Index + 1}（{m.Width}×{m.Height}）{(m.IsPrimary ? " 主" : "")}",
            })
            .ToList();
        EnqueueControl(FrameType.MonitorList, MonitorProtocol.EncodeList(monitors));
    }

    public ValueTask DisposeAsync()
    {
        _clipboard.Dispose();
        _fileReceiver.Dispose();
        _link.Dispose();
        return ValueTask.CompletedTask;
    }
}
