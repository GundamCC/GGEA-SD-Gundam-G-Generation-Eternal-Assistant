using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>
/// 只累计出击后仍清楚显示 AP 和自动编制的时间。任一加载帧、弹窗或剧情都会打断观察，
/// 避免把正常加载的耗时算成停留。超时只能请求退出核对，不能授权再次出击。
/// </summary>
internal sealed class ProgressPreparationWatch(AutomationService automation, TimeProvider? testClock)
{
    private readonly ChallengePreparationPage _page = new();
    // API 暂停期间设备不再产生观察，暂停时长不能单独授权返回。
    private long Now => testClock is null ? automation.ActiveTickCount :
        (long)testClock.GetElapsedTime(0, testClock.GetTimestamp()).TotalMilliseconds;
    private long _since;
    private bool _reported;
    private int _frame, _observed = -1;

    internal void BeginFrame() => _frame++;

    internal bool Observe(ScreenImage screen, CancellationToken ct)
    {
        if (!_page.IsApPreparation(screen, ct)) return false;
        if (_observed != _frame - 1)
        {
            _since = Now;
            ProgressTrace.Stage("preparation-wait");
            if (!_reported)
            {
                _reported = true;
                automation.Log.Info("出击已发送，当前仍显示 AP 消耗，等待弹窗或转场，不重复点击。");
            }
        }
        _observed = _frame;
        return true;
    }

    internal bool Stalled => _observed == _frame && Now - _since >= GameTiming.RecognitionTimeoutMs;
}
