using GGEA.App.Automation;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class DevelopService
{
    internal async Task<bool> MatchesRoadmapUnitAsync(byte[] png, string unit, string large, double threshold, CancellationToken ct)
    {
        if (!File.Exists(unit) && !File.Exists(large)) return false;
        var options = new WaitOptions { Roi = new(150, 104, 1730, 836), Threshold = Math.Max(.86, threshold),
            RoadmapFixedScales = _fixedUnitScales, RoadmapAdaptiveSmall = _fixedUnitScales };
        return await FindMsMatchAsync(png, large, unit, options, ct) is not null;
    }

    /// <summary>
    /// 标题或当前任务机体任一命中即可确认路线图；退出时还须在同一帧确认返回按钮。
    /// </summary>
    private async Task<bool> WaitForRoadmapAsync(
        string serial,
        string developTitleTemplatePath,
        UiLayout developLayout,
        double titleThreshold,
        int titleWaitMs,
        string roadmapDisplaySettingsTitleTemplatePath,
        CancellationToken ct, string unitPath, string largeUnitPath, double unitThreshold, string? backPath = null)
    {
        var titleAnchor = developLayout.Find("developTitle");
        var titleWait = new WaitOptions
        {
            PollIntervalMs = GameTiming.RecognitionIntervalMs,
            Threshold = titleThreshold,
            Roi = titleAnchor?.Roi,
        };

        var settingsTitleAnchor = developLayout.Find("roadmapDisplaySettingsTitle");
        var settingsConfirm = developLayout.Find("roadmapDisplaySettingsConfirm");
        var settingsWait = new WaitOptions
        {
            PollIntervalMs = titleWait.PollIntervalMs,
            Threshold = titleThreshold,
            Roi = settingsTitleAnchor?.Roi,
        };
        var deadline = Environment.TickCount64 + titleWaitMs;
        var settingsHandled = false;

        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var png = await _automation.ScreenshotAsync(serial, ct);
            var frame = ImageCodec.DecodePng(png);
            var title = string.IsNullOrEmpty(developTitleTemplatePath) ? null :
                await _automation.MatchImageAsync(frame, developTitleTemplatePath, titleWait, ct);
            if (title is not null || await MatchesRoadmapUnitAsync(png, unitPath, largeUnitPath, unitThreshold, ct))
            {
                if (backPath is null)
                {
                    _log.Info(title is null ? "已通过目标机体确认开发路线图。" : $"已识别开发页标题: {title}");
                    return true;
                }
                var back = await _automation.MatchImageAsync(frame, backPath,
                    new WaitOptions { Roi = new(0, 0, 240, 130), Threshold = .89 }, ct);
                if (back is not null)
                {
                    await _automation.TapAsync(serial, back.CenterX, back.CenterY, ct);
                    return true;
                }
            }

            // 首次进入具体作品的路线图时，游戏会用全屏设置页阻挡真实路线图。
            // 只在专用标题模板命中后点击固定的底部确认锚点，避免误触其它弹窗。
            if (!settingsHandled && !string.IsNullOrEmpty(roadmapDisplaySettingsTitleTemplatePath))
            {
                var settingsMatch = await _automation.MatchImageAsync(
                    frame,
                    roadmapDisplaySettingsTitleTemplatePath,
                    settingsWait,
                    ct);
                if (settingsMatch is not null)
                {
                    if (settingsConfirm is null)
                    {
                        throw new InvalidOperationException(
                            "开发布局缺少 roadmapDisplaySettingsConfirm 锚点");
                    }

                    _log.Info($"检测到开发路线图显示设置: {settingsMatch}");
                    await _automation.TapAsync(serial, settingsConfirm.CenterX, settingsConfirm.CenterY, ct);
                    _log.Info($"已点击开发路线图显示设置的确定按钮: ({settingsConfirm.CenterX},{settingsConfirm.CenterY})");
                    settingsHandled = true;
                    await Task.Delay(RoadmapDisplaySettingsSettleDelayMs, ct);
                    // 设置页占用了原等待时间；关闭后重新给真实路线图完整的加载窗口。
                    deadline = Environment.TickCount64 + titleWaitMs;
                    continue;
                }
            }

            await Task.Delay(titleWait.PollIntervalMs, ct);
        }

        _log.Warn(backPath is null
            ? $"未识别到路线图标题或目标机体（{titleWaitMs}ms）。"
            : $"未在同一帧确认路线图和返回按钮（{titleWaitMs}ms）。");
        return false;
    }

    /// <summary>
    /// 失败退出前识别一次当前页面左上角标题并记入日志，便于判断失败时停留在哪个页面。
    /// 标题模板未配置时跳过。
    /// </summary>
    private async Task RecognizePageTitleOnceAsync(
        string serial,
        string developTitleTemplatePath,
        double titleThreshold,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(developTitleTemplatePath))
        {
            _log.Warn("未配置开发页标题模板，失败时跳过标题识别");
            return;
        }

        var match = await _automation.FindImageAsync(
            serial,
            developTitleTemplatePath,
            new WaitOptions { Threshold = titleThreshold },
            ct);
        _log.Info(match is not null
            ? $"失败时页面标题仍可识别: {match}"
            : "失败时页面标题未识别到（可能已离开开发页）");
    }
}
