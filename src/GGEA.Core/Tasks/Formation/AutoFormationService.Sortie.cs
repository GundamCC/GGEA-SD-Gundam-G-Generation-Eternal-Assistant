using GGEA.App.Automation;
using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class AutoFormationService
{
    // 限制已收到的画面能授权输入多久。设备取图占用整个步骤的预算，不消耗尚未产生的坐标。
    private const int SortiePointLifetimeMs = 10000;
    private const int SortieReadyTimeoutMs = 45000;

    /// <summary>编制帧只用于否决换队。按钮、消耗栏和发送坐标一律取自本次设备新帧。</summary>
    internal async Task<(ScreenImage? Frame, string Failure)> TrySendSortieAsync(string serial,
        AutoFormationSession session, ScreenImage roster, Action<string> report, CancellationToken ct)
    {
        var deadline = _automation.ActiveTickCount + SortieReadyTimeoutMs;
        var offer = new SeriesCompleteOffer();
        ScreenImage? last = null;
        var relocated = false;
        var timedOut = false;
        var observation = "未见可用的出击按钮";
        var polls = Math.Min(_maxPolls, SortieReadyTimeoutMs / GameTiming.ConfirmationIntervalMs);
        for (var poll = 0; poll < polls; poll++)
        {
            var remaining = deadline - _automation.ActiveTickCount;
            if (remaining <= 0) { timedOut = true; break; }
            // 编制或切队刚结束时等待一次输入刷新。识别命中之后不再等下一帧。
            await _delay((int)Math.Min(remaining, GameTiming.ConfirmationIntervalMs), ct);
            ct.ThrowIfCancellationRequested();
            remaining = deadline - _automation.ActiveTickCount;
            if (remaining <= 0) { timedOut = true; break; }

            var started = Environment.TickCount64;
            long received = started, located = 0;
            var teamChanged = false;
            SeriesCompleteOffer.Observation? overlay = null;
            TemplateMatchResult? hit = null;
            ExpertTeamTabs? tabs = null;
            ScreenImage? candidate = null;
            (int X, int Y)? Locate(ScreenImage frame)
            {
                received = Environment.TickCount64;
                last = frame;
                overlay = offer.Observe(frame, ct);
                if (overlay is not null)
                {
                    observation = "仍有系列完成奖励包遮挡";
                    return null;
                }
                hit = TemplateFallback.Match(_paths.Sortie, path =>
                    ChallengePreparationPage.LocateForSend(_matcher, frame, Load(path), IsChallenge, ct), ct);
                if (hit is null)
                {
                    observation = SameUnitCards(roster, frame)
                        ? "出击按钮、亮度或消耗栏未就绪" : "出击准备画面已变化或被遮挡";
                    return null;
                }
                tabs = session.SeriesOnly ? ExpertTeamTabs.Read(frame) : null;
                if (session.SeriesOnly && tabs is null)
                {
                    observation = "EXPERT 部队选中标记暂时不可读";
                    return null;
                }
                if ((tabs is { } selected && (selected.Selected != session.CurrentTeam || selected.Dual != session.HasSecondSeriesTeam))
                    || !SameUnitCards(roster, frame))
                {
                    teamChanged = true;
                    return null;
                }
                candidate = frame;
                located = Environment.TickCount64;
                return (hit.CenterX, hit.CenterY);
            }

            // 仅旧设备接口另有预检图，允许它否决操作，不要求流光中的文字再次命中。
            bool StillSafe(ScreenImage current)
            {
                last = current;
                if (hit is null || !ChallengePreparationPage.CanSendAt(current, hit, IsChallenge)) return false;
                teamChanged = !SameUnitCards(roster, current) ||
                    (tabs is not null && ExpertTeamTabs.Read(current) is { } now && now != tabs);
                return !teamChanged;
            }

            var result = await _automation.TryTapFreshAsync(serial, started + remaining, SortiePointLifetimeMs,
                Locate, StillSafe, ct);
            var finished = Environment.TickCount64;
            if (result == FrameTapResult.Sent)
            {
                _log.Info($"自动推图出击已发送 ({hit!.CenterX},{hit.CenterY})，取帧至下发耗时 {finished - started} ms。" +
                    $"取图及预检 {received - started} ms，定位 {located - received} ms，输入 {finished - located} ms。");
                return (candidate!, "");
            }
            ct.ThrowIfCancellationRequested();
            if (teamChanged)
            {
                observation = "部队已变化，原编制检查失效";
                break;
            }
            if (finished >= started + remaining)
            {
                timedOut = true;
                if (candidate is not null) observation = "落点已过期";
                break;
            }
            if (result == FrameTapResult.NotFound)
            {
                if (overlay is not null) await SeriesCompleteOffer.CloseAsync(serial, overlay, _automation, ct);
                continue;
            }

            // 只有设备明确未发出时才能再定位一次。发送异常直接向上传播，不能当作未点击。
            observation = result == FrameTapResult.Expired ? "落点已过期" : "输入前画面已变化";
            if (located == 0) located = finished;
            _log.Info($"出击前复核：{observation}，取图及预检 {received - started} ms，定位 {located - received} ms，输入 {finished - located} ms。");
            if (relocated) break;
            relocated = true;
            report(L.Text("尚未发送出击指令，正在重新定位按钮。"));
        }
        ct.ThrowIfCancellationRequested();
        var reason = timedOut ? L.Format($"出击前检查超时，最后观察为{L.Text(observation)}") : L.Text(observation);
        _log.Warn($"出击前检查{(timedOut ? "超时" : "未通过")}，最后观察：{observation}，未发送出击。");
        if (last is not null)
            await _automation.RecognitionEvidence.SaveContextAsync("progress-sortie-ready", serial, last,
                new { step = "出击前检查", observation, sortieSent = false, relocated, timedOut });
        return (null, L.Format($"未发送「出击」，{reason}。"));
    }

    // 仅否决换队、切页和大面积遮挡。避开卡框流光、滚动标题和交替显示的战力数值。
    private static bool SameUnitCards(ScreenImage original, ScreenImage current)
    {
        if (current.Width != original.Width || current.Height != original.Height) return false;
        for (var slot = 0; slot < 5; slot++)
        {
            var changed = 0;
            var left = 365 + slot * 315;
            for (var y = 280; y < 520; y += 8)
            for (var x = left; x < left + 224; x += 8)
            {
                var i = (y * current.Width + x) * 4;
                if (Math.Abs(current.Bgra[i] - original.Bgra[i]) > 32 ||
                    Math.Abs(current.Bgra[i + 1] - original.Bgra[i + 1]) > 32 ||
                    Math.Abs(current.Bgra[i + 2] - original.Bgra[i + 2]) > 32)
                    changed++;
            }
            if (changed > 30 * 28 / 5) return false;
        }
        return true;
    }
}
