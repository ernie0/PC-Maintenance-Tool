namespace PcMaintenance.Remote.Agent.Encoding;

/// <summary>
/// 連線中判斷編碼器是不是跟不上：每秒回報一次「這一秒每張畫面的平均編碼耗時與張數」，
/// 連續 <c>secondsToJudge</c> 秒都超過每張畫面可用的時間（1000 ÷ 每秒張數）就判定太慢。
/// 畫面沒在動（張數太少）的那幾秒不判斷、也不重新計算，避免靜止畫面把判斷拖長或誤判。
/// </summary>
public sealed class EncoderWatch(double frameBudgetMs, int secondsToJudge = 3, int minFrames = 5)
{
    private int _slowSeconds;

    /// <summary>回報一秒的結果；回傳 true 表示已判定太慢（之後要呼叫 <see cref="Reset"/> 重新開始）。</summary>
    public bool Report(double averageMs, int frames)
    {
        if (frames < minFrames) return false;
        _slowSeconds = averageMs > frameBudgetMs ? _slowSeconds + 1 : 0;
        return _slowSeconds >= secondsToJudge;
    }

    public void Reset() => _slowSeconds = 0;
}
