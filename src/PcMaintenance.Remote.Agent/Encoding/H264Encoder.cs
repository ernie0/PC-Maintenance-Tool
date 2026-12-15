using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace PcMaintenance.Remote.Agent.Encoding;

/// <summary>
/// 把 NV12 畫面編成 H.264（Annex B）。開始時做自我測試，挑一個真的會吐出畫面的編碼器：
/// 先試硬體（P0 發現某些 Intel 內顯的 MF 編碼器會收了畫面卻不輸出），再退回軟體。
/// 畫面以系統記憶體樣本餵入（P0 證實 NVIDIA 硬體 MFT 可接受），不需綁 D3D 裝置。
/// 編好的片段由 <see cref="FrameEncoded"/> 在背景執行緒回呼。本型別非執行緒安全：
/// 由單一執行緒呼叫 <see cref="Submit"/>。
/// </summary>
public sealed unsafe class H264Encoder : IDisposable
{
    private readonly int _width, _height, _fps, _bitrateKbps;
    private IMFTransform? _mft;
    private bool _isAsync;
    private Thread? _worker;
    private Thread? _eventPump;
    private readonly BlockingCollection<(byte[] data, long ts)> _input = new(boundedCapacity: 8);
    private readonly BlockingCollection<IMFMediaEvent> _events = new();
    private volatile bool _faulted;
    private IntPtr _codecApi;
    private volatile int _pendingBitrateKbps;
    private volatile bool _keyframeRequested;

    // 每張畫面送進編碼器到吐出來的耗時（量編碼器本身，不含排隊）。以時間戳對應，掉的畫面定期清掉。
    private readonly ConcurrentDictionary<long, long> _fedAt = new();
    private long _latencyTicks, _latencyCount;

    /// <summary>
    /// 這台電腦上連線中判定「跟不上」的編碼器（名稱 → 當時每張平均毫秒）。之後建立編碼器時先跳過它們；
    /// 全部都跟不上時，挑當時最快的那個。程序結束就重來（換了驅動程式或設定可能就好了）。
    /// </summary>
    private static readonly ConcurrentDictionary<string, double> SlowEncoders = new(StringComparer.Ordinal);

    /// <summary>
    /// 關鍵影格間隔（秒）。畫面走 TCP 不會掉，不需要靠定期關鍵影格復原；編碼器預設每秒一張，
    /// 捲動網頁時一張就有 150～400 KB，慢網路上每來一張就塞車一次。拉長到 60 秒，換螢幕或編碼器重建時本來就會從關鍵影格開始。
    /// </summary>
    public const int KeyframeIntervalSeconds = 60;

    public H264Encoder(int width, int height, int fps, int bitrateKbps)
    {
        if ((width & 1) != 0 || (height & 1) != 0) throw new ArgumentException("寬與高必須是偶數");
        _width = width; _height = height; _fps = fps; _bitrateKbps = bitrateKbps;
    }

    /// <summary>還沒送進編碼器的畫面張數（呼叫端用來判斷是否塞車）。</summary>
    public int PendingInput => _input.Count;

    /// <summary>編碼中途改位元率；在下一張畫面送進編碼器前套用。編碼器不支援時不會有作用。</summary>
    public void SetBitrate(int kbps) => _pendingBitrateKbps = kbps;

    /// <summary>下一張畫面編成關鍵影格。</summary>
    public void RequestKeyframe() => _keyframeRequested = true;

    public event Action<EncodedFrame>? FrameEncoded;
    public string EncoderName { get; private set; } = "";
    public bool IsHardware { get; private set; }

    /// <summary>背景編碼執行緒若因例外停止，保留該例外供呼叫端診斷。</summary>
    public Exception? FaultException { get; private set; }

    /// <summary>自我測試後選定編碼器並啟動背景編碼。選不到可用編碼器時丟例外。</summary>
    public void Start()
    {
        int? which = SelectEncoderIndex();
        if (which is null)
            throw new InvalidOperationException("找不到任何能正常輸出的 H.264 編碼器");

        // 必須重新列舉拿到乾淨的 activate：同一個 IMFActivate 在自我測試時已 ActivateObject 過，
        // 再呼叫一次會回傳同一個已關閉的物件（不發事件）。重新列舉會得到全新的 COM 物件。
        var chosen = Enumerate().ElementAt(which.Value);
        (EncoderName, IsHardware) = (chosen.Name, chosen.Hardware);
        _mft = CreateConfigured(chosen.Activate, chosen.Hardware, out _isAsync);
        _codecApi = CodecApi.Query(_mft.NativePointer);
        if (_isAsync)
        {
            var gen = _mft.QueryInterface<IMFMediaEventGenerator>();
            _eventPump = new Thread(() => PumpEvents(gen)) { IsBackground = true, Name = "h264-events" };
            _eventPump.Start();
        }
        _worker = new Thread(RunWorker) { IsBackground = true, Name = "h264-encode" };
        _worker.Start();
    }

    /// <summary>送一張 NV12 畫面去編碼。內部複製一份，呼叫端的緩衝區可立即重用。</summary>
    public void Submit(ReadOnlySpan<byte> nv12, long timestampTicks)
    {
        if (_faulted) throw new InvalidOperationException("編碼器已發生錯誤", FaultException);
        if (_input.IsAddingCompleted) return;
        byte[] copy = nv12.ToArray();
        try { _input.Add((copy, timestampTicks)); }
        catch (InvalidOperationException) { /* 已停止 */ }
    }

    /// <summary>停止：排空剩餘畫面後結束背景執行緒。</summary>
    public void Stop()
    {
        if (!_input.IsAddingCompleted) _input.CompleteAdding();
        // 加逾時，避免編碼器異常時卡死呼叫端；背景執行緒會隨程序結束。
        _worker?.Join(TimeSpan.FromSeconds(5));
        _eventPump?.Join(TimeSpan.FromSeconds(2));
    }

    // ---- 編碼器選擇與自我測試 ----

    /// <summary>
    /// 取出並歸零「上次取出以來」每張畫面的平均編碼耗時與張數（連線中每秒取一次，判斷是不是跟不上）。
    /// </summary>
    public (double AverageMs, int Frames) TakeLatency()
    {
        long ticks = Interlocked.Exchange(ref _latencyTicks, 0);
        long count = Interlocked.Exchange(ref _latencyCount, 0);
        return count == 0 ? (0, 0) : (ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / count, (int)count);
    }

    /// <summary>
    /// 記下這個編碼器跟不上，下次建立編碼器時改用別的。還有沒試過的編碼器時回傳 true（值得換）；
    /// 全部都試過、都跟不上時回傳 false（換了也沒用，維持目前這個）。
    /// </summary>
    public static bool MarkSlow(string encoderName, double averageMs)
    {
        SlowEncoders[encoderName] = averageMs;
        // 和 SelectEncoderIndex 一樣只列舉、不另外釋放（MF 物件多放一次會提早消失，之前就因此閃退過）。
        return Enumerate().Any(cand => !SlowEncoders.ContainsKey(cand.Name));
    }

    /// <summary>
    /// 回傳選用的編碼器在 <see cref="Enumerate"/> 順序中的序號：第一個通過自我測試、而且沒被判定跟不上的；
    /// 都被判定跟不上時，依當時的耗時由快到慢挑第一個通過自我測試的。
    /// </summary>
    private int? SelectEncoderIndex()
    {
        int index = 0;
        var slow = new List<(int Index, double Ms)>();
        foreach (var cand in Enumerate())
        {
            if (SlowEncoders.TryGetValue(cand.Name, out double ms)) slow.Add((index, ms));
            else if (Probe(cand.Activate, cand.Hardware)) return index;
            index++;
        }
        foreach (var (slowIndex, _) in slow.OrderBy(x => x.Ms))
        {
            var cand = Enumerate().ElementAt(slowIndex);
            if (Probe(cand.Activate, cand.Hardware)) return slowIndex;
        }
        return null;
    }

    private static IEnumerable<(IMFActivate Activate, string Name, bool Hardware)> Enumerate()
    {
        var input = new RegisterTypeInfo { GuidMajorType = Mf.Video, GuidSubtype = Mf.NV12 };
        var output = new RegisterTypeInfo { GuidMajorType = Mf.Video, GuidSubtype = Mf.H264 };
        foreach (var (flags, hw) in new[] { (Mf.EnumHardware | Mf.EnumSortAndFilter, true), (Mf.EnumSync | Mf.EnumSortAndFilter, false) })
        {
            IMFActivateCollection col;
            try { col = MediaFactory.MFTEnumEx(Mf.CatVideoEncoder, flags, input, output); }
            catch { continue; }
            foreach (var a in col)
            {
                string name;
                try { name = a.GetString(Mf.FriendlyName); } catch { name = "未命名"; }
                yield return (a, name, hw);
            }
        }
    }

    /// <summary>用全丟棄的實例餵兩張黑畫面，2 秒內有輸出才算可用（避開 P0 的 Intel 卡住）。</summary>
    private bool Probe(IMFActivate activate, bool hardware)
    {
        IMFTransform? mft = null;
        try
        {
            mft = CreateConfigured(activate, hardware, out bool async);
            byte[] black = new byte[Capture.Nv12Converter.RequiredSize(_width, _height)];
            Array.Fill(black, (byte)16, 0, _width * _height);
            Array.Fill(black, (byte)128, _width * _height, black.Length - _width * _height);

            var deadline = DateTime.UtcNow.AddSeconds(2);
            bool gotOutput = false;
            if (async)
            {
                // 用抽取執行緒把事件丟進佇列，主流程以有逾時的 TryTake 取。
                // 關鍵：不可直接在這裡呼叫會阻塞的 GetEvent——P0 的某些 Intel 編碼器完全不發事件，
                // 直接 GetEvent 會永遠卡住、逾時判斷跑不到。抽取執行緒卡住沒關係（背景、開始時只一次）。
                var gen = mft.QueryInterface<IMFMediaEventGenerator>();
                var queue = new BlockingCollection<IMFMediaEvent>();
                var pump = new Thread(() =>
                {
                    try
                    {
                        while (true)
                        {
                            var ev = gen.GetEvent(0);
                            queue.Add(ev);
                            if ((int)ev.EventType == Mf.DrainComplete) break;
                        }
                    }
                    catch { }
                    finally { try { queue.CompleteAdding(); } catch { } }
                }) { IsBackground = true, Name = "h264-probe" };
                pump.Start();

                int fed = 0;
                while (DateTime.UtcNow < deadline && !gotOutput)
                {
                    if (!queue.TryTake(out var ev, 100)) continue;
                    using (ev)
                    {
                        int type = (int)ev.EventType;
                        if (type == Mf.NeedInput && fed < 3)
                            FeedFrame(mft, black, fed++ * TimeSpan.TicksPerSecond / _fps);
                        else if (type == Mf.HaveOutput)
                            gotOutput = DrainOne(mft) is not null;
                    }
                }
            }
            else
            {
                for (int i = 0; i < 3 && !gotOutput; i++)
                {
                    FeedFrame(mft, black, (long)i * TimeSpan.TicksPerSecond / _fps);
                    gotOutput = DrainOne(mft) is not null;
                }
            }
            return gotOutput;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { mft?.ProcessMessage((TMessageType)Mf.MsgEndStreaming, 0); } catch { }
            mft?.Dispose();
            try { activate.ShutdownObject(); } catch { } // 釋放自我測試用的實例
        }
    }

    // ---- 建立與設定 ----

    private IMFTransform CreateConfigured(IMFActivate activate, bool hardware, out bool isAsync)
    {
        var mft = activate.ActivateObject<IMFTransform>();
        isAsync = hardware;
        if (hardware) mft.Attributes.Set(Mf.AsyncUnlock, 1u).CheckError();
        try { mft.Attributes.Set(Mf.LowLatency, 1u); } catch { }
        var api = CodecApi.Query(mft.NativePointer);
        if (api != IntPtr.Zero)
        {
            CodecApi.SetUInt(api, CodecApi.GopSize, (uint)(_fps * KeyframeIntervalSeconds));
            Marshal.Release(api);
        }

        var outType = MediaFactory.MFCreateMediaType();
        outType.Set(Mf.MajorType, Mf.Video);
        outType.Set(Mf.Subtype, Mf.H264);
        outType.Set(Mf.AvgBitrate, (uint)(_bitrateKbps * 1000));
        outType.Set(Mf.FrameSize, Mf.Pack(_width, _height));
        outType.Set(Mf.FrameRate, Mf.Pack(_fps, 1));
        outType.Set(Mf.PixelAspect, Mf.Pack(1, 1));
        outType.Set(Mf.Interlace, 2u); // progressive
        outType.Set(Mf.Profile, Mf.MainProfile);
        mft.SetOutputType(0, outType, 0);

        var inType = MediaFactory.MFCreateMediaType();
        inType.Set(Mf.MajorType, Mf.Video);
        inType.Set(Mf.Subtype, Mf.NV12);
        inType.Set(Mf.FrameSize, Mf.Pack(_width, _height));
        inType.Set(Mf.FrameRate, Mf.Pack(_fps, 1));
        inType.Set(Mf.PixelAspect, Mf.Pack(1, 1));
        inType.Set(Mf.Interlace, 2u);
        mft.SetInputType(0, inType, 0);

        mft.ProcessMessage((TMessageType)Mf.MsgBeginStreaming, 0);
        mft.ProcessMessage((TMessageType)Mf.MsgStartOfStream, 0);
        return mft;
    }

    // ---- 背景編碼 ----

    private void PumpEvents(IMFMediaEventGenerator gen)
    {
        try
        {
            while (true)
            {
                var ev = gen.GetEvent(0);
                int type = (int)ev.EventType;
                _events.Add(ev);
                if (type == Mf.DrainComplete) break;
            }
        }
        catch { }
        finally { _events.CompleteAdding(); gen.Dispose(); }
    }

    private void RunWorker()
    {
        try
        {
            if (_isAsync) RunAsync();
            else RunSync();
        }
        catch (Exception ex)
        {
            FaultException = ex;
            _faulted = true;
        }
    }

    private void RunAsync()
    {
        bool drainSent = false;
        foreach (var ev in _events.GetConsumingEnumerable())
        {
            using (ev)
            {
                int type = (int)ev.EventType;
                if (type == Mf.NeedInput)
                {
                    if (TryTakeInput(out var frame))
                    {
                        ApplyPendingControls();
                        MarkFed(frame.ts);
                        FeedFrame(_mft!, frame.data, frame.ts);
                    }
                    else if (!drainSent)
                    {
                        _mft!.ProcessMessage((TMessageType)Mf.MsgDrain, 0);
                        drainSent = true;
                    }
                }
                else if (type == Mf.HaveOutput)
                {
                    EmitIfAny(DrainOne(_mft!));
                }
                else if (type == Mf.DrainComplete)
                {
                    break;
                }
            }
        }
    }

    private void RunSync()
    {
        foreach (var (data, ts) in _input.GetConsumingEnumerable())
        {
            ApplyPendingControls();
            MarkFed(ts);
            FeedFrame(_mft!, data, ts);
            EmitIfAny(DrainOne(_mft!));
        }
        _mft!.ProcessMessage((TMessageType)Mf.MsgDrain, 0);
        while (EmitIfAny(DrainOne(_mft!))) { }
    }

    // 在編碼執行緒上、下一張送進去之前套用，不和 ProcessInput 同時呼叫編碼器。
    private void ApplyPendingControls()
    {
        int kbps = Interlocked.Exchange(ref _pendingBitrateKbps, 0);
        if (kbps > 0) CodecApi.SetUInt(_codecApi, CodecApi.MeanBitRate, (uint)kbps * 1000);
        if (_keyframeRequested)
        {
            _keyframeRequested = false;
            CodecApi.SetUInt(_codecApi, CodecApi.ForceKeyFrame, 1);
        }
    }

    private bool TryTakeInput(out (byte[] data, long ts) frame)
    {
        try { frame = _input.Take(); return true; }
        catch (InvalidOperationException) { frame = default; return false; } // 已完成且排空
    }

    private void MarkFed(long ts)
    {
        if (_fedAt.Count > 64) _fedAt.Clear(); // 編碼器丟掉的畫面不會有輸出，別讓它們一直留著
        _fedAt[ts] = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private bool EmitIfAny(EncodedFrame? f)
    {
        if (f is null) return false;
        if (_fedAt.TryRemove(f.TimestampTicks, out long fedAt))
        {
            Interlocked.Add(ref _latencyTicks, System.Diagnostics.Stopwatch.GetTimestamp() - fedAt);
            Interlocked.Increment(ref _latencyCount);
        }
        FrameEncoded?.Invoke(f);
        return true;
    }

    private static void FeedFrame(IMFTransform mft, byte[] nv12, long tsTicks)
    {
        var buffer = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
        buffer.Lock(out var p, out _, out _);
        new Span<byte>(nv12).CopyTo(new Span<byte>((void*)p, nv12.Length));
        buffer.Unlock();
        buffer.CurrentLength = nv12.Length;
        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = tsTicks;
        sample.SampleDuration = TimeSpan.TicksPerSecond / 30;
        mft.ProcessInput(0, sample, 0);
        buffer.Dispose();
        sample.Dispose();
    }

    private static EncodedFrame? DrainOne(IMFTransform mft)
    {
        var info = mft.GetOutputStreamInfo(0);
        bool provides = (info.Flags & 0x300) != 0;
        var buf = new OutputDataBuffer { StreamID = 0 };
        IMFSample? alloc = null;
        if (!provides)
        {
            alloc = MediaFactory.MFCreateSample();
            // 樣本會自己持有緩衝區；這裡的參考不釋放，軟體編碼器每張畫面都會漏一塊原生記憶體
            using (var outBuffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, 1)))
                alloc.AddBuffer(outBuffer);
            buf.Sample = alloc;
        }
        var r = mft.ProcessOutput(ProcessOutputFlags.None, 1, ref buf, out _);
        buf.Events?.Dispose();
        if (r.Code == Mf.NeedMoreInput || r.Failure) { ReleaseOutput(buf.Sample, alloc); return null; }

        var outSample = buf.Sample!;
        try
        {
            bool keyframe = true;
            try { keyframe = outSample.GetUInt32(Mf.CleanPoint) != 0; } catch { }
            long ts = outSample.SampleTime;
            using var contiguous = outSample.ConvertToContiguousBuffer();
            contiguous.Lock(out var p, out _, out var len);
            byte[] data = new byte[len];
            new Span<byte>((void*)p, len).CopyTo(data);
            contiguous.Unlock();
            return new EncodedFrame { Data = data, TimestampTicks = ts, IsKeyframe = keyframe };
        }
        finally { ReleaseOutput(outSample, alloc); }
    }

    /// <summary>
    /// 放掉一次 ProcessOutput 用到的樣本。Vortice 會把回傳的樣本包成新物件，即使它就是我們配的 alloc
    /// （同一個原生樣本、沒有多加參考）；兩個都 Dispose 會多 Release 一次、提早釋放原生樣本。
    /// 所以依原生指標判斷，同一個樣本只放一次。
    /// </summary>
    private static void ReleaseOutput(IMFSample? returned, IMFSample? alloc)
    {
        if (returned is not null && returned.NativePointer != (alloc?.NativePointer ?? IntPtr.Zero)) returned.Dispose();
        alloc?.Dispose();
    }

    public void Dispose()
    {
        Stop();
        try { _mft?.ProcessMessage((TMessageType)Mf.MsgEndStreaming, 0); } catch { }
        if (_codecApi != IntPtr.Zero) { Marshal.Release(_codecApi); _codecApi = IntPtr.Zero; }
        _mft?.Dispose();
        _input.Dispose();
        _events.Dispose();
    }
}
