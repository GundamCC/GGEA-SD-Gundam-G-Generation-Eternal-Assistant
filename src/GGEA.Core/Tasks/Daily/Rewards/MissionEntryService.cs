using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>使命页导航只识别页面，不领取奖励。开发工具可额外从关卡菜单返回主页。</summary>
internal sealed class MissionEntryService(IAdbService adb, AutomationService automation)
{
    internal enum Result { Mission, HomeNotConfirmed, MissionNotConfirmed }

    /// <summary>确认使命页后只打开左栏的角色要求。解放弹窗和列表由角色要求流程接手。</summary>
    internal async Task<bool> OpenCharacterRequestsAsync(string serial, AppConfig config, UiLayout home, UiLayout mission,
        CancellationToken ct)
    {
        if (await OpenAsync(serial, config, home, mission, allowStageReturn: false, ct) != Result.Mission) return false;
        ct.ThrowIfCancellationRequested();
        await adb.TapAsync(serial, 144, 870, ct);
        return true;
    }

    internal async Task<Result> OpenAsync(string serial, AppConfig config, UiLayout home, UiLayout mission,
        bool allowStageReturn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entry = home.Find("navMission") ?? throw new InvalidOperationException("缺少 navMission 锚点");
        var claim = mission.Find("claimAll") ?? throw new InvalidOperationException("缺少 claimAll 锚点");
        if (home.ScreenWidth != GameResolution.BaseWidth || home.ScreenHeight != GameResolution.BaseHeight ||
            mission.ScreenWidth != GameResolution.BaseWidth || mission.ScreenHeight != GameResolution.BaseHeight)
            throw new InvalidOperationException("使命入口布局需要使用 1920×1080 基准");

        // 截图与输入必须使用同一设备实例，确保按当前游戏显示屏的分辨率换算坐标。
        var capture = new ScreenshotCapture(adb, automation.Log);
        async Task<ScreenImage> CaptureAsync() => (await capture.CaptureAsync(serial, ct)).Screen;

        var roi = config.MainScreenButtonRoi;
        var homeWait = new WaitOptions
        {
            Roi = new Roi(roi.X, roi.Y, roi.Width, roi.Height),
            Threshold = Math.Min(config.MainScreenThreshold, RecognitionRegions.MaximumButtonThreshold)
        };
        var wait = new WaitOptions
        {
            Roi = claim.Roi,
            Threshold = Math.Min(config.DefaultMatchThreshold, RecognitionRegions.MaximumButtonThreshold)
        };
        var dark = wait with { Threshold = Math.Clamp(wait.Threshold + .05, .5, RecognitionRegions.MaximumButtonThreshold) };
        async Task<bool> HasClaimAsync(ScreenImage frame) =>
            await automation.MatchImageAsync(frame, config.MissionClaimAllTemplate, wait, ct) is not null ||
            await automation.MatchImageAsync(frame, config.MissionClaimAllDisabledTemplate, dark, ct) is not null;

        // 使命页也会点亮底部主页。左栏分类图标和领取按钮同时出现才认作已到达。
        var category = new WaitOptions { Roi = new Roi(80, 450, 125, 130), Threshold = .90 };
        const string categoryPath = "resources/templates/mission/special_mission_icon.png";
        async Task<bool> IsMissionAsync(ScreenImage frame) =>
            await automation.MatchImageAsync(frame, categoryPath, category, ct) is not null && await HasClaimAsync(frame);

        var frame = await CaptureAsync();
        if (await IsMissionAsync(frame)) return Result.Mission;
        if (allowStageReturn)
        {
            var inactive = await automation.MatchImageAsync(frame, config.MainScreenInactiveTemplate, homeWait, ct);
            var stageTitle = new WaitOptions { Roi = StageMenuEntryService.TitleRegion, Threshold = .85 };
            if (inactive is not null && await automation.MatchImageAsync(frame,
                    StageMenuEntryService.TitleTemplate, stageTitle, ct) is not null)
            {
                await adb.TapAsync(serial, inactive.CenterX, inactive.CenterY, ct);
                frame = await CaptureAsync();
            }
        }

        var gift = home.Find("navGift") ?? throw new InvalidOperationException("主界面布局缺少 navGift 锚点");
        var giftWait = new WaitOptions { Roi = gift.Roi, Threshold = .88 };
        const string giftPath = "resources/templates/home/nav_gift_icon.png";
        var homeDeadline = adb.ActiveTickCount + GameTiming.ShortRecognitionTimeoutMs;
        while (true)
        {
            var active = await automation.MatchImageAsync(frame, config.MainScreenActivatedTemplate, homeWait, ct);
            if (active is not null && await automation.MatchImageAsync(frame, giftPath, giftWait, ct) is not null) break;
            if (!await GameTiming.WaitForNextObservationAsync(homeDeadline, config.MainScreenConfirmationIntervalMs,
                    ct, adb.ActiveTickCount))
            {
                var missing = active is null ? "navHome" : "navGift";
                automation.Log.Info($"{L.Text("未确认游戏主页")} (navMission, timeout, missing={missing})");
                return Result.HomeNotConfirmed;
            }
            frame = await CaptureAsync();
            if (await IsMissionAsync(frame)) return Result.Mission;
        }
        ct.ThrowIfCancellationRequested();
        await adb.TapAsync(serial, entry.CenterX, entry.CenterY, ct);
        var deadline = adb.ActiveTickCount + GameTiming.RecognitionTimeoutMs;
        do
        {
            frame = await CaptureAsync();
            if (await HasClaimAsync(frame)) return Result.Mission;
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, adb.ActiveTickCount));
        automation.Log.Info($"{L.Text("未确认使命页")} (navMission, timeout, missing=claimAll)");
        return Result.MissionNotConfirmed;
    }
}
