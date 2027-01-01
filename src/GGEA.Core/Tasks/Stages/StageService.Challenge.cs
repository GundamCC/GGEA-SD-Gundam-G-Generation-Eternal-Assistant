using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class StageService
{
    /// <summary>与作品配置共用 ID，不按普通画布的顺序或坐标选关。</summary>
    public static IReadOnlyList<int> ChallengeWorkIds =>
        ChallengeStageCatalog.Load().CreatePositions().Positions.Select(point => point.Id).ToArray();

    /// <summary>从主页或已打开的主要关卡地图进入挑战轨道。始终清除 AP 导航上下文，由挑战流程读取关卡。</summary>
    public Task<StageNavigationResult> OpenChallengeTrackAsync(string serial, UiLayout mainLayout,
        UiLayout stageLayout, IReadOnlyList<HardStageEntry> works, HardStageEntry work,
        CancellationToken ct = default, bool fromMap = false)
        => OpenChallengeTrackAsync(serial, mainLayout, stageLayout, works, work, ct, fromMap, null);

    internal async Task<StageNavigationResult> OpenChallengeTrackAsync(string serial, UiLayout mainLayout,
        UiLayout stageLayout, IReadOnlyList<HardStageEntry> works, HardStageEntry work,
        CancellationToken ct, bool fromMap, Func<CancellationToken, Task>? recoverHome)
    {
        ct.ThrowIfCancellationRequested();
        Context.Invalidate();
        _mainLayout = null;
        if (_logoNavigator is null)
            return StageNavigationResult.Fail(StageNavigationFailure.UnsupportedMode, "挑战模式需要作品 Logo 导航");

        // 坐标只用于规划拖动，点击仍取实际 Logo。目录和位置必须来自同一次加载。
        var positions = ChallengeStageCatalog.Load().CreatePositions();
        var available = positions.Positions.Join(works, p => p.Id, w => w.Id, (_, w) => w).ToArray();
        var target = available.FirstOrDefault(item => item.Id == work.Id);
        if (target is null || string.IsNullOrWhiteSpace(target.Screenshot))
            return StageNavigationResult.Fail(StageNavigationFailure.WorkNotConfigured, $"挑战地图未配置作品 {work.Id} 或其 Logo");
        var track = new TemplateImages("resources/templates/stage/challenge_track.png");
        if (!fromMap)
        {
            var entry = await _menuEntry.OpenFromHomeAsync(serial, mainLayout, _options.PageSettleMs, ct, recoverHome);
            if (!entry.Success) return entry;
            var main = stageLayout.Require("mainStage", "关卡布局缺少 mainStage");
            await _automation.TapAsync(serial, main.CenterX, main.CenterY, ct);
            await GameTiming.DelayIfPositiveAsync(_options.PageSettleMs, ct);
        }

        var opened = await _logoNavigator.OpenChallengeAsync(serial, mainLayout, stageLayout, positions, available, target, ct);
        if (!opened.Result.Success) return opened.Result;

        // 即使刚才点击了正确作品的“选择”，仍要排除普通轨道和停在详情的旧帧，不能据点击推定成功。
        var matcher = new TemplateMatcher();
        var deadline = _automation.ActiveTickCount + Math.Max(0, _options.TitleWaitTimeoutMs);
        do
        {
            var png = await _automation.ScreenshotAsync(serial, ct);
            var continuation = await _automation.GlobalScreens.HandleContinuationAsync(serial, png, ct,
                allowSkip: false, tapRegion: RecognitionRegion.ProgressTapToNext, allowRewardIcon: false);
            if (continuation != GlobalScreenResult.None) continue;
            var frame = ImageCodec.DecodePng(png);
            if (track.Match(template => WorkLogoVision.MatchControlTemplate(matcher, frame, template,
                    WorkLogoVision.ChallengeTrackRoi, .90, false, ct), ct) is not null)
                return StageNavigationResult.Ok($"已确认挑战选关页：{target.Work}");
        } while (await GameTiming.WaitForNextObservationAsync(deadline,
            Math.Min(_options.TitlePollIntervalMs, GameTiming.ConfirmationIntervalMs), ct, _automation.ActiveTickCount));

        return StageNavigationResult.Fail(StageNavigationFailure.TitleNotRecognized,
            $"等待 {target.Work} 挑战选关页超时，未识别到选关页 CHALLENGE 标记");
    }
}
