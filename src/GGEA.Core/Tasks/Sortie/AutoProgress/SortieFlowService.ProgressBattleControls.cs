using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class SortieFlowService
{
    // 只在已确认开启后处理矛盾的模式读数。中途出现剧情、按钮消失、换色或切入巡查，
    // 都不能把两段不相干的灰色/红色累计为持续关闭。首次发现关闭仍使用当前画面。
    private sealed class BattleModeGuard<T>(TimeProvider clock) where T : struct, Enum
    {
        private long _since;
        private long _frame = -2;
        private T _mode;
        internal bool Confirmed { get; private set; }

        internal void SetConfirmed(bool confirmed)
        {
            Confirmed = confirmed;
            _frame = -2;
        }

        internal bool CanCorrect(T mode, long frame)
        {
            if (!Confirmed) return true;
            if (_frame != frame - 1 || !EqualityComparer<T>.Default.Equals(mode, _mode))
            {
                _since = clock.GetTimestamp();
                _mode = mode;
            }
            _frame = frame;
            return clock.GetElapsedTime(_since).TotalMilliseconds >= GameTiming.RecognitionIntervalMs;
        }
    }

    // 点击间隔与重试次数属于本次出击，退出关卡时随轮询一起释放。
    private sealed class ProgressBattleControls(SortieFlowService flow, string serial,
        SortieStallWatchdog watchdog, int actionDelayMs, int pollIntervalMs, TimeProvider clock)
    {
        private long _nextAutoClick;
        private long _nextSpeedClick;
        private bool _warnedUnknownAuto;
        private long _frame;
        private long _lastEnemyFrame = -2;
        private readonly BattleModeGuard<AutoButtonState> _auto = new(clock);
        private readonly BattleModeGuard<SpeedButtonState> _speed = new(clock);
        private AutoButtonState? _lastAutoInput;
        private bool _speedPending;
        private SpeedButtonState? _lastSpeedObservation;
        private int _autoToggleAttempts;
        public ScreenImage? ChangedFrame { get; private set; }
        public void BeginFrame() { _frame++; ChangedFrame = null; }
        // 剧情操作和巡查重采样会跳过本帧的常规配置。只记已开启，不在此处点击或延长战斗时限。
        public void ObserveEnabledModes(ScreenImage screen, AutoButtonState? auto, CancellationToken ct)
        {
            if (auto == AutoButtonState.All) ConfirmAllAuto();
            if (flow.RecognizeSpeed(screen, ct)?.State == SpeedButtonState.On)
                ObserveSpeed(SpeedButtonState.On);
        }

        private void ConfirmAllAuto()
        {
            if (_lastAutoInput is not null) flow._log.Info("已确认蓝色 AUTO（全部自动），无需继续切换。");
            _auto.SetConfirmed(true);
            _lastAutoInput = null;
            _autoToggleAttempts = 0;
        }

        private void ObserveSpeed(SpeedButtonState state)
        {
            if (state == SpeedButtonState.On) _speed.SetConfirmed(true);
            if (!_speedPending || Environment.TickCount64 < _nextSpeedClick) return;
            if (state != _lastSpeedObservation) flow.LogSpeedVerification(state);
            _lastSpeedObservation = state;
            if (state == SpeedButtonState.On) _speedPending = false;
        }

        // 两分钟检查只重新开放一次有限尝试。切换授权和点击前留证仍走本关的常规入口。
        public void BeginRecovery()
        {
            _frame++;
            _lastAutoInput = null;
            _autoToggleAttempts = 0;
        }
        // 返回 true 表示本帧已处理或正在等候复核，调用方应重新截图。
        public async Task<bool> TryConfigureAsync(ScreenImage screen, AutoButtonMatch? auto, bool menuVisible, CancellationToken ct)
        {
            if (auto?.State == AutoButtonState.All)
            {
                ConfirmAllAuto();
                // 每次常规轮询的健康证据都有效，避免两分钟检查恰逢动画隐藏控件时误停长战斗。
                // 只续期无进展检测，不改变本关总截止时间，也不提供通关证据。
                watchdog.ConfirmProgress();
            }
            if (auto?.State == AutoButtonState.Unknown)
            {
                if (!_warnedUnknownAuto)
                {
                    _warnedUnknownAuto = true;
                    flow._log.Warn($"自动推图已识别 AUTO 字形但状态证据不足，暂不切换，等待重新确认。（字形 {auto.Match.Confidence:P1}，区域 {auto.Match.Region}）");
                }
            }
            // 战斗演出会短暂隐藏按钮。消失不代表已恢复，仍逐帧复查，直到真实状态出现才结束本次告警。
            else if (auto is not null) _warnedUnknownAuto = false;
            // 先记录同帧已经开启的速度，避免先处理 AUTO 后遗漏这次确认。
            var speed = menuVisible ? null : flow.RecognizeSpeed(screen, ct);
            var state = speed?.State ?? SpeedButtonState.Unknown;
            if (!menuVisible) ObserveSpeed(state);
            // 已发出的切换不能在旧帧上重发。只有从敌军前进到关闭才需要第二次切换；
            // 蓝色确认后才结束本次纠正。长时间无变化仍由原有的有界停滞巡查处理。
            if (auto is { State: AutoButtonState.Close or AutoButtonState.Enemy } &&
                (_lastAutoInput is null || _lastAutoInput == AutoButtonState.Enemy && auto.State == AutoButtonState.Close) &&
                Environment.TickCount64 >= _nextAutoClick && (!menuVisible || !_auto.Confirmed) &&
                _auto.CanCorrect(auto.State, _frame))
            {
                if (auto.State == AutoButtonState.Enemy && !_auto.Confirmed)
                {
                    var consecutive = _lastEnemyFrame == _frame - 1;
                    _lastEnemyFrame = _frame;
                    if (!consecutive)
                    {
                        await Task.Delay(Math.Max(1, Math.Min(pollIntervalMs, GameTiming.ConfirmationIntervalMs)), ct);
                        var fresh = await flow.CaptureProgressScreenAsync(serial, ct);
                        // 完全相同的新帧沿用本轮已检查的弹窗/剧情优先级；画面变化时交还主循环重新判断。
                        if (!screen.Bgra.AsSpan().SequenceEqual(fresh.Bgra))
                        {
                            ChangedFrame = fresh;
                            return true;
                        }
                        screen = fresh;
                    }
                }
                if (_autoToggleAttempts >= 3)
                {
                    await Task.Delay(Math.Max(1, pollIntervalMs), ct);
                    return true; // 等两分钟恢复检测后才允许新的有限重试，仍不点击未知 AUTO 状态。
                }
                flow.SaveAutoToggleEvidence(screen, auto);
                await flow._automation.TapAsync(serial, AutoButtonCenter.X, AutoButtonCenter.Y, ct);
                watchdog.Observe(SortiePage.Battle);
                _auto.SetConfirmed(false);
                _lastAutoInput = auto.State;
                _lastEnemyFrame = -2;
                _autoToggleAttempts++;
                flow._log.Info($"自动推图识别 AUTO 状态为 {auto.State}（字形 {auto.Match.Confidence:P1}，区域 {auto.Match.Region}），切换一次并在下一帧复查。");
                _nextAutoClick = Environment.TickCount64 + Math.Max(1, actionDelayMs);
                await Task.Delay(Math.Max(1, actionDelayMs), ct);
                return true;
            }
            // 点击后灰色旧帧不能证明失败。只在确认青色后重新允许处理真正的关闭。
            if (!_speedPending && speed is { State: SpeedButtonState.Off } &&
                Environment.TickCount64 >= _nextSpeedClick && _speed.CanCorrect(state, _frame))
            {
                await flow.TapSpeedAsync(serial, screen, speed, ct);
                _speed.SetConfirmed(false);
                _speedPending = true;
                _lastSpeedObservation = null;
                flow._log.Info("自动推图颜色确认二倍速关闭，已点击，等待后续画面确认开启。");
                _nextSpeedClick = Environment.TickCount64 + Math.Max(1, actionDelayMs);
                await Task.Delay(Math.Max(1, actionDelayMs), ct);
                return true;
            }
            return false;
        }
    }
}
