using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.IO;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>在开发作品列表按原生 Logo 选择作品，用滚动条确认移动和边界。</summary>
internal sealed class DevelopmentSeriesNavigator(AutomationService automation, IGgeaLog log)
{
    private readonly TemplateImages _list = new("resources/templates/develop/series_list_header.png");
    private readonly TemplateImages _unitCatalog = new("resources/templates/develop/unit_catalog_card.png");
    private readonly TemplateMatcher _matcher = new();
    private sealed record CatalogView(int Top, int End, Roi? Banner, bool FromUnitCatalog, byte[] Frame);

    // 预检与实际导航共用入口判定，避免要求内置入口仍然提供旧版整卡截图。
    internal static bool IsBuiltInEntry(string path) => FileSystemPaths.Comparer.Equals(
        ConfigService.ResolvePath(path), ConfigService.ResolvePath(AppConfig.DefaultRoadmapFirstTemplate));

    internal async Task<bool> OpenAsync(string serial, string series, CancellationToken ct, Action<int, byte[]>? recordMissing = null)
    {
        var banner = new DevelopmentSeriesLogo(series);
        var view = await ReadListAsync(serial, banner, ct);
        List<byte[]>? pages = recordMissing is null ? null : [];
        // 开发列表可能沿用上次的滚动位置。先查当前屏，再从顶部向下覆盖所有作品。
        foreach (var down in new[] { false, true })
        {
            if (down) pages?.Add(view.Frame);
            var stalled = 0;
            var furthest = view.Top;
            while (view.Banner is null && (down ? view.End < 884 : view.Top > 266))
            {
                await automation.DragAsync(serial, 930, down ? 775 : 397, 930, down ? 405 : 767, 450, ct);
                // 拖动后卡片仍随惯性滚动。滑块停止时才使用该帧的作品坐标。
                int? previousTop = null;
                view = await ReadListAsync(serial, banner, ct, v =>
                {
                    bool settled = previousTop is int previous && Math.Abs(v.Top - previous) <= 1;
                    previousTop = v.Top;
                    return settled;
                });
                bool progressed = down ? view.Top > furthest + 1 : view.Top < furthest - 1;
                if (progressed) furthest = view.Top;
                stalled = progressed ? 0 : stalled + 1;
                if (down && stalled == 0) pages?.Add(view.Frame);
                if (view.Banner is null && stalled >= 2 && (down ? view.End < 884 : view.Top > 266))
                    throw new InvalidOperationException(L.Text("作品列表滚动后未观察到位移，未能核对剩余作品。"));
            }
        }
        if (view.Banner is not { } work)
        {
            if (pages is not null)
                for (var i = 0; i < pages.Count; i++) recordMissing!(i + 1, pages[i]);
            log.Info(L.Format($"开发列表没有找到作品 {series}。"));
            return false;
        }
        if (view.FromUnitCatalog) log.Info(L.Text("已确认单位图鉴，打开右侧的初代高达作品卡。"));
        await automation.TapAsync(serial, work.CenterX, work.CenterY, ct);
        return true;
    }

    internal async Task ConfirmListAsync(string serial, CancellationToken ct) =>
        _ = await ReadListAsync(serial, null, ct);

#if DEBUG
    // 同一帧内，主数据排序中分居目标两侧的作品占据连续卡位，才能证明普通列表没有为目标留出卡位。
    internal static bool EventCardAbsent(string series, ScreenImage frame, CancellationToken ct)
    {
        var target = DevelopmentMaps.Get(series);
        if (target.StoryEventId is null) return false;
        var regular = DevelopmentMaps.All.Where(w => w.Value.StoryEventId is null && w.Value.ListOrder > 0)
            .OrderBy(w => w.Value.ListOrder).ToArray();
        var before = regular.LastOrDefault(w => w.Value.ListOrder < target.ListOrder).Key;
        var after = regular.FirstOrDefault(w => w.Value.ListOrder > target.ListOrder).Key;
        if (before is null || after is null ||
            new DevelopmentSeriesLogo(before).Find(frame, ct) is not { } a ||
            new DevelopmentSeriesLogo(after).Find(frame, ct) is not { } b) return false;
        const int pitchX = DevelopmentSeriesLogo.ColumnSpacing;
        return Math.Abs(b.CenterX - a.CenterX - pitchX) <= 18 && Math.Abs(b.CenterY - a.CenterY) <= 16 ||
            Math.Abs(a.CenterX - b.CenterX - 4 * pitchX) <= 18 && b.CenterY - a.CenterY is >= 152 and <= 190;
    }
#endif

    internal bool ShowsList(ScreenImage frame, CancellationToken ct)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return false;
        // 两页都有大面积深蓝色。用标题栏特有的线路与方块确认列表，避免背景充当返回成功的证据。
        return _list.MatchesTitle(frame, new(647, 130, 389, 112), .80, ct);
    }

    private async Task<CatalogView> ReadListAsync(string serial, DevelopmentSeriesLogo? banner, CancellationToken ct,
        Func<CatalogView, bool>? accept = null) => await StableObservation.FirstAsync(async () =>
    {
        var png = await automation.ScreenshotAsync(serial, ct);
        var frame = ImageCodec.DecodePng(png);
        if (!ShowsList(frame, ct)) return null;
        int first = -1, last = -1;
        for (int y = 260; y < 895; y++)
        {
            int i = (y * frame.Width + 1821) * 4;
            if (Math.Min(frame.Bgra[i], Math.Min(frame.Bgra[i + 1], frame.Bgra[i + 2])) < 190) continue;
            if (first < 0) first = y;
            last = y;
        }
        var match = banner?.Find(frame, ct);
        var catalog = match is null && (last - first < 40 || banner?.FollowsUnitCatalog == true)
            ? _unitCatalog.Match(_matcher, frame, .90, new(120, 249, 335, 145), ct) : null;
        if (last - first < 40)
        {
            // 不足一屏时没有滚动滑块。只在首张单位图鉴或目标作品确实可见时确认这个短列表。
            if (first >= 0 || match is null && catalog is null)
                return null;
            first = 264;
            last = 885;
        }
        // 只在作品 10 的 Logo 未命中时使用图鉴锚点。根据当帧图鉴锚点定位相邻卡片。
        bool fromUnitCatalog = banner?.FollowsUnitCatalog == true && catalog is not null;
        if (fromUnitCatalog)
        {
            // 图鉴素材左上角到本列 Logo 中心的偏移为 (80,67)。折算至右邻 Logo 中心，
            // 使图鉴锚点与作品素材指向同一卡片。
            var anchor = catalog!.Region;
            match = new Roi(anchor.X + 80 + DevelopmentSeriesLogo.ColumnSpacing, anchor.Y + 67, 1, 1);
        }
        var v = new CatalogView(first, last, match, fromUnitCatalog, png);
        return accept is null || accept(v) ? v : null;
    }, GameTiming.RecognitionTimeoutMs, ct) ?? throw new InvalidOperationException(L.Text("无法核对补开发页面或结果，已停止本轮。"));

}
