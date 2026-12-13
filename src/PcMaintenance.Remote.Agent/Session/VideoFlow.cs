using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>
/// 被控端的畫面流量控制（純邏輯，時間由呼叫端傳入毫秒數）。
/// <para>
/// 何時拍下一張：控制端每解完一張就回報（<see cref="FrameType.VideoAck"/>）。送出但還沒回報的畫面裡，
/// 最舊那張等得比「最短來回時間＋<see cref="QueueAllowanceMs"/>」久，代表網路上正在排隊，先不拍；
/// 等它送到再拍最新的畫面。這樣延遲不會越積越多，也不必丟掉編好的畫面（丟了畫面會花掉）。
/// 舊版控制端不回報，只看本機還沒送出的張數。
/// </para>
/// <para>
/// 位元率：一秒內想拍的畫面有兩成以上因塞車跳過，就把位元率往實際送達量的九成調降（每張變小，張數就回得來）；
/// 之後連續兩秒順暢、而且確實用到頻寬，就調高 25%，直到回到原本的設定。
/// </para>
/// <para>
/// 新版控制端一連上就先送一個時間戳為 <see cref="StreamFeedback.HelloTimestamp"/> 的回報，表示「我會回報」，
/// 被控端從第一張畫面起就照回報控制，不會在剛連上時把網路塞滿。
/// </para>
/// </summary>
public sealed class VideoFlow
{
    public const int MinBitrateKbps = 300;
    /// <summary>允許比最短來回時間多出的排隊時間。</summary>
    public const double QueueAllowanceMs = 150;
    /// <summary>超過這麼久沒有回報，就當作控制端不回報了，改回只看本機。</summary>
    public const double AckTimeoutMs = 5000;
    private const int MaxTracked = 120;
    private const double WindowMs = 1000;
    private const double MinRttWindowMs = 10_000;

    private readonly object _gate = new();
    private readonly int _maxKbps;
    private readonly Queue<(long Ts, double SentAt, int Bytes)> _inFlight = new();
    private bool _acksSeen;
    private double _lastAckAt;
    private double _minRttCurrent = double.MaxValue, _minRttPrevious = double.MaxValue, _minRttWindowStart;
    private double _smoothRtt;
    private double _windowStart;
    private int _wanted, _skipped, _sentFrames, _goodWindows;
    private long _sentBytes, _ackedBytes;
    private StreamStats _stats;

    public VideoFlow(int maxBitrateKbps, double nowMs)
    {
        _maxKbps = Math.Max(MinBitrateKbps, maxBitrateKbps);
        BitrateKbps = _maxKbps;
        _windowStart = _minRttWindowStart = nowMs;
        _stats = new StreamStats(0, BitrateKbps, 0, false);
    }

    public int BitrateKbps { get; private set; }

    /// <summary>控制端是否會回報（新版控制端）。</summary>
    public bool AcksSeen { get { lock (_gate) return _acksSeen; } }

    /// <summary>上一個一秒區間的連線品質，給控制端顯示。</summary>
    public StreamStats Stats { get { lock (_gate) return _stats; } }

    private double MinRtt => Math.Min(_minRttCurrent, _minRttPrevious);

    /// <summary>
    /// 到了該拍下一張的時間，問現在能不能拍。localBacklog＝本機還沒送出（含還在編碼器裡）的張數。
    /// </summary>
    public bool ShouldCapture(int localBacklog, double nowMs)
    {
        lock (_gate)
        {
            _wanted++;
            bool go = localBacklog < 2;
            if (go && _acksSeen && _inFlight.Count > 0)
            {
                if (nowMs - _lastAckAt > AckTimeoutMs)
                {
                    _acksSeen = false; // 控制端不再回報（或卡住了）：改回只看本機，不讓畫面永遠停住
                    _inFlight.Clear();
                }
                else
                {
                    double allowed = (MinRtt == double.MaxValue ? 300 : MinRtt) + QueueAllowanceMs;
                    go = nowMs - _inFlight.Peek().SentAt <= allowed;
                }
            }
            if (!go) _skipped++;
            return go;
        }
    }

    public void OnFrameSent(long timestampTicks, int bytes, double nowMs)
    {
        lock (_gate)
        {
            _sentFrames++;
            _sentBytes += bytes;
            _inFlight.Enqueue((timestampTicks, nowMs, bytes));
            while (_inFlight.Count > MaxTracked) _inFlight.Dequeue();
        }
    }

    /// <summary>控制端回報解完時間戳為 timestampTicks 的畫面；更早送出的也一併當作已送到。</summary>
    public void OnAck(long timestampTicks, double nowMs)
    {
        lock (_gate)
        {
            _acksSeen = true;
            _lastAckAt = nowMs;
            while (_inFlight.Count > 0 && _inFlight.Peek().Ts <= timestampTicks)
            {
                var f = _inFlight.Dequeue();
                _ackedBytes += f.Bytes;
                if (f.Ts != timestampTicks) continue;
                double rtt = nowMs - f.SentAt;
                _minRttCurrent = Math.Min(_minRttCurrent, rtt);
                _smoothRtt = _smoothRtt == 0 ? rtt : _smoothRtt * 0.8 + rtt * 0.2;
            }
        }
    }

    /// <summary>
    /// 每次迴圈呼叫；滿一秒時結算，位元率要改時回傳新值（kbps），否則回傳 null。
    /// </summary>
    public int? Tick(double nowMs)
    {
        lock (_gate)
        {
            if (nowMs - _minRttWindowStart >= MinRttWindowMs)
            {
                // 最短來回時間只看最近 10～20 秒，網路路徑變了（例如切換 VPN）才跟得上
                _minRttPrevious = _minRttCurrent;
                _minRttCurrent = double.MaxValue;
                _minRttWindowStart = nowMs;
            }

            double elapsed = nowMs - _windowStart;
            if (elapsed < WindowMs) return null;
            double seconds = elapsed / 1000;
            double sentKbps = _sentBytes * 8 / seconds / 1000;
            double deliveredKbps = (_acksSeen ? _ackedBytes : _sentBytes) * 8 / seconds / 1000;
            bool congested = _wanted >= 5 && _skipped >= _wanted * 0.2;

            int next = BitrateKbps;
            if (congested)
            {
                // 往實際送得到的量靠攏，但一次最多降一半、最少降 15%：剛連上時幾秒內就能從 4 Mbps 降到合適值，
                // 之後偶爾一張大畫面造成的短暫塞車也不會一口氣砍過頭。
                _goodWindows = 0;
                double target = deliveredKbps * 0.9;
                next = (int)Math.Clamp(Math.Clamp(target, BitrateKbps * 0.5, BitrateKbps * 0.85), MinBitrateKbps, _maxKbps);
            }
            else if (_skipped <= _wanted * 0.05)
            {
                if (sentKbps >= BitrateKbps * 0.5) _goodWindows++;
                if (_goodWindows >= 2 && BitrateKbps < _maxKbps)
                {
                    next = Math.Min(_maxKbps, (int)(BitrateKbps * 1.25));
                    _goodWindows = 0;
                }
            }
            else _goodWindows = 0;

            _stats = new StreamStats((int)Math.Round(_smoothRtt), next, (int)Math.Round(_sentFrames / seconds), next < _maxKbps * 0.9);
            _windowStart = nowMs;
            _wanted = _skipped = _sentFrames = 0;
            _sentBytes = _ackedBytes = 0;

            if (next == BitrateKbps) return null;
            BitrateKbps = next;
            return next;
        }
    }
}
