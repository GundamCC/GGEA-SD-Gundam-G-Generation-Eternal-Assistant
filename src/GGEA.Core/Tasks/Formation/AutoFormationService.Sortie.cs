using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class AutoFormationService
{
    // 使用墙钟限制旧坐标，涵盖截图、识别、暂停和设备输入排队。暂停不能为一次消费延长授权。
    private const int SortiePointLifetimeMs = 2000;

    /// <summary>编制已通过。仅未下发的输入可重新定位一次，返回的原帧只属于真正发出的那次点击。</summary>
    internal async Task<ScreenImage?> TrySendSortieAsync(string serial, AutoFormationSession session,
        Action<string> report, CancellationToken ct)
    {
        var deadline = _automation.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        var offer = new SeriesCompleteOffer();
        ScreenImage? rejected = null;
        ScreenImage? last = null;
        var observation = "未见可用的出击按钮";
        var polls = Math.Min(_maxPolls, GameTiming.RecognitionTimeoutMs / GameTiming.ConfirmationIntervalMs);
        for (var poll = 0; poll < polls; poll++)
        {
            // 首次在编制/切队结束后给游戏一次刷新输入状态的机会。延时放在取图之前，命中即使用当帧坐标。
            var remaining = deadline - _automation.ActiveTickCount;
            if (remaining <= 0) break;
            await _delay((int)Math.Min(remaining, GameTiming.ConfirmationIntervalMs), ct);
            ct.ThrowIfCancellationRequested();
            remaining = deadline - _automation.ActiveTickCount;
            if (remaining <= 0) break;
            var started = Environment.TickCount64;
            var frame = last = await CaptureAsync(serial, ct);
            if (await offer.HandleAsync(serial, frame, _automation, ct))
            {
                observation = "仍有系列完成奖励包遮挡";
                continue;
            }
            var hit = await Task.Run(() => TemplateFallback.Match(_paths.Sortie, path =>
                ChallengePreparationPage.LocateForSend(_matcher, frame, Load(path), IsChallenge, ct), ct), ct);
            if (hit is null)
            {
                observation = "出击按钮、亮度或消耗栏未就绪";
                continue;
            }
            var tabs = session.SeriesOnly ? ExpertTeamTabs.Read(frame) : null;
            if (session.SeriesOnly && tabs is null)
            {
                observation = "EXPERT 部队选中标记暂时不可读";
                continue;
            }
            if ((tabs is { } selected && (selected.Selected != session.CurrentTeam || selected.Dual != session.HasSecondSeriesTeam))
                || (rejected is not null && !SameUnitCards(rejected, frame)))
            {
                observation = "部队已变化，原编制检查失效";
                break;
            }

            var expiresAt = started + Math.Min(SortiePointLifetimeMs, remaining);
            // false 才能证明输入未发出。发送异常、回执丢失和成功下发都不得回到此循环补点。
            bool StillSafe(ScreenImage current)
            {
                last = current;
                return ChallengePreparationPage.CanSendAt(current, hit, IsChallenge) && SameUnitCards(frame, current)
                    && (tabs is null || ExpertTeamTabs.Read(current) is not { } now || now == tabs);
            }
            if (await _automation.TryTapNavigationAsync(serial, hit.CenterX, hit.CenterY, expiresAt, StillSafe, ct))
            {
                _log.Info($"自动推图出击已发送 ({hit.CenterX},{hit.CenterY})，取帧至下发耗时 {Environment.TickCount64 - started} ms。");
                return frame;
            }
            observation = Environment.TickCount64 > expiresAt ? "落点已过期" : "输入前落点或部队已变化";
            if (rejected is not null) break;
            rejected = frame;
            _log.Info($"出击前复核：{observation}，已放弃坐标 ({hit.CenterX},{hit.CenterY})。");
            report(L.Text("尚未发送出击指令，正在重新定位按钮。"));
        }
        ct.ThrowIfCancellationRequested();
        _log.Warn($"出击前检查未通过，最后观察：{observation}，未发送出击。");
        if (last is not null)
            await _automation.RecognitionEvidence.SaveContextAsync("progress-sortie-ready", serial, last,
                new { step = "出击前检查", observation, sortieSent = false, relocated = rejected is not null });
        return null;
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
