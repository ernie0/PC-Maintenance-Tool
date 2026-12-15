namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>
/// 二進位資料框的類型（<see cref="Crypto.SecureChannel.Seal"/> 的第一個 byte）。
/// 這個 byte 納入 AES-GCM 的 AAD，在線上被改會驗證失敗。
/// </summary>
public enum FrameType : byte
{
    /// <summary>H.264 影像片段。P1。</summary>
    Video = 1,

    /// <summary>滑鼠或鍵盤事件（控制端 → 被控端）。P1。</summary>
    Input = 2,

    /// <summary>游標形狀或位置更新（被控端 → 控制端）。P1。</summary>
    Cursor = 3,

    /// <summary>螢幕清單（被控端 → 控制端）。P1。</summary>
    MonitorList = 4,

    /// <summary>切換要擷取的螢幕（控制端 → 被控端）。P1。</summary>
    MonitorSwitch = 5,

    /// <summary>剪貼簿內容。P3。</summary>
    Clipboard = 6,

    /// <summary>檔案傳輸片段。P3。</summary>
    FileChunk = 7,

    /// <summary>文字對話。P3。</summary>
    Chat = 8,

    /// <summary>遠端檔案瀏覽：清單要求／清單回應／拉檔要求（配合 <see cref="FileChunk"/> 回傳）。</summary>
    RemoteFiles = 10,

    /// <summary>區網直連的連線驗證：控制端送密碼或重連票，被控端回等待／通過／拒絕。見 <see cref="DirectAuth"/>。</summary>
    Auth = 11,

    /// <summary>控制端解完一張畫面後回報（控制端 → 被控端），被控端據此估延遲、控制送出量。見 <see cref="StreamFeedback"/>。</summary>
    VideoAck = 12,

    /// <summary>連線品質：延遲、位元率、是否因網路慢而降畫質（被控端 → 控制端）。見 <see cref="StreamFeedback"/>。</summary>
    StreamStats = 13,

    /// <summary>
    /// 安全桌面（UAC 權限確認、鎖定畫面）：被控端轉來的身分題目、控制端的簽章回覆、目前狀態、Ctrl+Alt+Del 要求。
    /// 見 <see cref="SecureDesktopProtocol"/>。舊版程式收到會略過。
    /// </summary>
    SecureDesktop = 14,

    /// <summary>被控端的基本資訊（代碼、名稱、網路卡位址），驗證通過後送一次，控制端記下來供網路喚醒。見 <see cref="AgentInfoProtocol"/>。</summary>
    AgentInfo = 15,
}
