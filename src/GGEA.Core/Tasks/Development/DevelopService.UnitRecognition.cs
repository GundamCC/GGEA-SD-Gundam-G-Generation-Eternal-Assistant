using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class DevelopService
{
    /// <summary>
    /// 进入开发页，按作品和分图查找机体。手工配置入口仍使用其指定模板。
    /// </summary>
    /// <param name="serial">设备序列号。</param>
    /// <param name="mainLayout">主界面布局（用于开发入口 navDevelop）。</param>
    /// <param name="developLayout">开发页布局（第一个路线图位置）。</param>
    /// <param name="roadmapFirstTemplatePath">第一个路线图模板（用于确认已进入开发页）。</param>
    /// <param name="msTemplatePath">目标机体模板。</param>
    /// <param name="msLargeTemplatePath">目标机体大图模板（与小图共同覆盖不同缩放比例）；为空表示不启用。</param>
    /// <param name="developTitleTemplatePath">开发页左上角页面标题模板；为空表示不识别标题。</param>
    /// <param name="maxDragsPerDirection">显式限制每方向步数；0 表示按实际边界遍历。</param>
    /// <param name="dragDurationMs">单次拖动时长。</param>
    /// <param name="threshold">机体匹配置信度阈值。</param>
    /// <param name="stepDelayMs">点击后的页面切换等待时长。</param>
    /// <param name="networkSettleDelayMs">点击机体后等待网络加载完成的稳定时长。</param>
    /// <param name="titleThreshold">开发页标题匹配置信度阈值。</param>
    /// <param name="titleWaitMs">进入开发页后等待标题出现的总超时。</param>
    /// <param name="roadmapDisplaySettingsTitleTemplatePath">首次进入路线图时“开发路线图显示设置”标题模板；为空表示不处理。</param>
    /// <returns>找到并点击后返回匹配结果；未找到返回 null。</returns>
    public async Task<TemplateMatchResult?> FindAndTapMsAsync(
        string serial,
        UiLayout mainLayout,
        UiLayout developLayout,
        string roadmapFirstTemplatePath,
        string msTemplatePath,
        string msLargeTemplatePath,
        string developTitleTemplatePath,
        int maxDragsPerDirection = 0,
        int dragDurationMs = 700,
        double threshold = 0.86,
        int stepDelayMs = 2500,
        int networkSettleDelayMs = 3000,
        double titleThreshold = 0.84,
        int titleWaitMs = GameTiming.ShortRecognitionTimeoutMs,
        string roadmapDisplaySettingsTitleTemplatePath = "",
        CancellationToken ct = default)
    {
        var selected = await DevelopmentSearchBudget.RunAsync(SelectAsync, ct);
        if (selected is not null) await GameTiming.DelayIfPositiveAsync(networkSettleDelayMs, ct);
        return selected;

        async Task<TemplateMatchResult?> SelectAsync(CancellationToken token)
        {
            var navDevelop = mainLayout.Require("navDevelop", "主界面布局缺少 navDevelop 锚点");
            var firstRoadmap = developLayout.Require("firstRoadmap", "开发布局缺少 firstRoadmap 锚点");

            // 1. 从主界面进入开发页
            _log.Info($"进入开发页: ({navDevelop.CenterX}, {navDevelop.CenterY})");
            await _automation.TapAsync(serial, navDevelop.CenterX, navDevelop.CenterY, token);
            await Task.Delay(stepDelayMs, token);

            // 2. 内置配置识别目标作品卡；自定义入口沿用配置的模板与布局。
            var builtin = string.Equals(ConfigService.ResolvePath(roadmapFirstTemplatePath),
                ConfigService.ResolvePath("resources/templates/develop/dev_0079.png"), GGEA.App.IO.FileSystemPaths.Comparison);
            // 铁球固定在 0079 首张路线图。保留原入口点击后的切页等待，避免在过渡画面选分图。
            var isBall = string.Equals(ConfigService.ResolvePath(msTemplatePath),
                ConfigService.ResolvePath(BallFactoryService.UnitTemplate), GGEA.App.IO.FileSystemPaths.Comparison);
            var useSeriesNavigation = builtin && !isBall;
            if (builtin && string.IsNullOrWhiteSpace(developTitleTemplatePath))
                developTitleTemplatePath = ConfigService.ResolvePath("resources/templates/develop/title_develop.png");
            var known = builtin ? DevelopmentRequestIndex.RouteForTemplate(msTemplatePath) : null;
            var seriesId = known?.SeriesId ?? "10";
            if (useSeriesNavigation)
            {
                var navigator = new DevelopmentSeriesNavigator(_automation, _log);
                if (!await navigator.OpenAsync(serial, seriesId, token)) return null;
            }
            else
            {
                var roadmapWait = new WaitOptions
                {
                    TimeoutMs = GameTiming.ShortRecognitionTimeoutMs,
                    PollIntervalMs = GameTiming.RecognitionIntervalMs,
                    Threshold = 0.85,
                    Roi = firstRoadmap.Roi,
                };
                var roadmapFound = await _automation.WaitForImageAsync(
                    serial,
                    roadmapFirstTemplatePath,
                    roadmapWait,
                    token,
                    matchTarget: (screen, token) => MatchFirstRoadmapAsync(screen, roadmapFirstTemplatePath, roadmapWait, token));
                if (roadmapFound is null)
                {
                    // 入口偶发停留在未完整载入的中间页面；恢复点击会直接进入路线图页，
                    // 因此随后需要用标题或目标机体确认页面，而不能再次等待入口卡片模板。
                    _log.Warn(
                        $"未检测到开发路线图，点击 ({RoadmapRecoveryTapX},{RoadmapRecoveryTapY}) 后核验路线图");
                    await _automation.TapAsync(serial, RoadmapRecoveryTapX, RoadmapRecoveryTapY, token);
                    await Task.Delay(stepDelayMs, token);
                }
                else
                {
                    _log.Info($"点击第一个路线图: ({firstRoadmap.CenterX}, {firstRoadmap.CenterY})");
                    await _automation.TapAsync(serial, firstRoadmap.CenterX, firstRoadmap.CenterY, token);
                    await Task.Delay(stepDelayMs, token);
                }
            }

            // 3. 用路线图标题或目标机体确认页面；自定义入口可关闭这一步
            if (!string.IsNullOrEmpty(developTitleTemplatePath) && !await WaitForRoadmapAsync(
                    serial,
                    developTitleTemplatePath,
                    developLayout,
                    titleThreshold,
                    titleWaitMs,
                    roadmapDisplaySettingsTitleTemplatePath,
                    token, msTemplatePath, msLargeTemplatePath, threshold))
            {
                _log.Warn("未确认开发路线图标题或目标机体，流程中断");
                return null;
            }

            TemplateMatchResult? match = null;
            if (builtin)
            {
                var map = DevelopmentMaps.Get(seriesId);
                var tabs = new DevelopmentTabNavigator(_automation);
                var normal = map.Diagrams.Where(g => !g.Ultimate &&
                    (known is { } target ? g.Id == target.DiagramId : !isBall || g.Tab == 1));
                foreach (var diagram in normal)
                {
                    if (!isBall && map.Diagrams.Length > 1 && !await tabs.SelectAsync(serial, diagram, developTitleTemplatePath, titleThreshold, token,
                            png => MatchesRoadmapUnitAsync(png, msTemplatePath, msLargeTemplatePath, threshold, token)))
                        continue;
                    match = await SearchAsync(diagram);
                    if (match is not null) break;
                }
            }
            else match = await SearchAsync(null);

            Task<TemplateMatchResult?> SearchAsync(DevelopmentDiagram? diagram) => FindOnRoadmapCoreAsync(serial,
                msTemplatePath, msLargeTemplatePath, maxDragsPerDirection, dragDurationMs, threshold,
                isBall ? "" : developTitleTemplatePath, titleThreshold, token, preferLeftEdge: false, requestMap: null,
                selectedDiagram: diagram, checkVisibleTab: builtin && isBall);
            if (match is not null)
                await _automation.TapAsync(serial, match.CenterX, match.CenterY, token);
            return match;
        }
    }

    /// <summary>同帧优先识别原路线图，仅在未命中时补试未完成状态；共用入口 ROI、阈值与等待预算。</summary>
    internal async Task<TemplateMatchResult?> MatchFirstRoadmapAsync(ScreenImage screen, string templatePath,
        WaitOptions wait, CancellationToken ct)
    {
        var primary = await _automation.MatchImageAsync(screen, templatePath, wait, ct);
        if (primary is not null || !Path.GetFileName(templatePath).Equals("dev_0079.png", StringComparison.OrdinalIgnoreCase))
            return primary;

        // 只扩展 0079 卡片；自定义目录沿用同目录素材，不让其他路线图误用内置替补。
        var unfinished = ConfigService.ResolvePath(Path.Combine(Path.GetDirectoryName(templatePath) ?? "", "dev_0079_unfinished.png"));
        if (!File.Exists(unfinished)) return null;
        return await _automation.MatchImageAsync(screen, unfinished, wait, ct);
    }

    /// <summary>
    /// 默认以单张原生素材匹配大小两档，返回当前帧的命中结果与来源。
    /// 仅在用户另配了辅助模板时先检查辅助项，不再依赖随包的旧大小截图。
    /// </summary>
    private async Task<(string TemplatePath, TemplateMatchResult Match)?> FindMsMatchAsync(
        byte[] frame,
        string msLargeTemplatePath,
        string msTemplatePath,
        WaitOptions wait,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(msLargeTemplatePath))
        {
            var large = await _automation.MatchRoadmapImageAsync(frame, msLargeTemplatePath, wait, ct);
            if (large is not null)
            {
                _log.Info($"命中目标机体大图模板: {large}");
                return (msLargeTemplatePath, large);
            }
        }

        var target = await _automation.MatchRoadmapImageAsync(frame, msTemplatePath, wait, ct);
        if (target is not null)
        {
            _log.Info($"命中目标机体素材: {target}");
            return (msTemplatePath, target);
        }

        return null;
    }

}
