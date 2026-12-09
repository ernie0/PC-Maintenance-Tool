using System.Windows;
using System.Windows.Threading;
using PcMaintenance.Remote.Agent.Session;

namespace PcMaintenance.Remote.AgentApp;

/// <summary>
/// 有人要連進來時的「允許／拒絕」視窗。顯示對方名稱與驗證碼（兩邊核對一致才代表中間沒有人攔截）；
/// 倒數結束、按拒絕或關掉視窗都當作拒絕。
/// </summary>
public partial class ConsentWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _secondsLeft;
    private bool _decided;

    public ConsentWindow(ConsentRequest request, TimeSpan timeout)
    {
        InitializeComponent();
        TitleText.Text = $"「{request.AdminName}」要遠端連線到這台電腦";
        string code = request.VerificationCode;
        CodeText.Text = code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
        SourceText.Text = string.IsNullOrEmpty(request.RemoteAddress) ? "" : $"來自 {request.RemoteAddress}";

        _secondsLeft = (int)timeout.TotalSeconds;
        UpdateDenyText();
        _timer.Tick += (_, _) =>
        {
            if (--_secondsLeft <= 0) { Finish(false); Close(); }
            else UpdateDenyText();
        };
        _timer.Start();
        Closed += (_, _) => Finish(false);
    }

    /// <summary>使用者決定（或倒數結束、關掉視窗）時觸發一次。</summary>
    public event Action<bool>? Decided;

    private void UpdateDenyText() => DenyButton.Content = $"拒絕（{_secondsLeft}）";

    private void Finish(bool allowed)
    {
        if (_decided) return;
        _decided = true;
        _timer.Stop();
        Decided?.Invoke(allowed);
    }

    private void OnAllowClick(object sender, RoutedEventArgs e) { Finish(true); Close(); }

    private void OnDenyClick(object sender, RoutedEventArgs e) { Finish(false); Close(); }
}
