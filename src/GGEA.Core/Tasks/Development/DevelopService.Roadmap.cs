using GGEA.App.Automation;
using GGEA.App.IO;
using GGEA.App.Localization;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class DevelopService
{
    private sealed class RoadmapDirectionLimitException(string message) : InvalidOperationException(message);
    private sealed class RoadmapAnchorLocated : Exception;
    private sealed class LandingChanged : Exception;
    private sealed class ClippedRoadmapView(int dx, int dy) : Exception
    {
        internal (int X, int Y) Drag => (dx, dy);
    }

    private sealed class RoadmapPositionLostException(bool atEdge, int dx, int dy) : Exception
    {
        internal bool AtEdge => atEdge;
        internal bool Horizontal => dx != 0;
        internal bool SameDirection(int x, int y) => Math.Sign(dx) == Math.Sign(x) && Math.Sign(dy) == Math.Sign(y);
    }

    /// <summary>
    /// 在已打开的路线图上搜索，返回当帧命中的目标但不点击，供实际画面验证复用。
    /// 官方单位先同帧检查两张放大立绘，另一单位命中时最多定向拖动两次，每次识别；未命中时对齐一侧边缘，逐行或逐列反向扫描。
    /// 固定工具栏不参与识别或边界比较。步长保留重叠，避免大比例机体跨屏漏检。
    /// </summary>
    public Task<TemplateMatchResult?> FindOnRoadmapAsync(string serial,
        string msTemplatePath, string msLargeTemplatePath, int maxDragsPerDirection = 0,
        int dragDurationMs = 700, double threshold = 0.86, string titleTemplatePath = "",
        double titleThreshold = 0.84, CancellationToken ct = default, bool preferLeftEdge = false) =>
        FindOnRoadmapCoreAsync(serial, msTemplatePath, msLargeTemplatePath, maxDragsPerDirection, dragDurationMs,
            threshold, titleTemplatePath, titleThreshold, ct, preferLeftEdge, requestMap: null);

    internal Task<TemplateMatchResult?> FindOnRoadmapCoreAsync(string serial, string msTemplatePath,
        string msLargeTemplatePath, int maxDragsPerDirection, int dragDurationMs, double threshold,
        string titleTemplatePath, double titleThreshold, CancellationToken ct, bool preferLeftEdge, DevelopmentMap? requestMap,
        DevelopmentDiagram? selectedDiagram = null, string? targetUnitId = null, bool checkVisibleTab = false,
        Action<byte[]>? onMatchedFrame = null, bool settleDraggedSelection = false, byte[]? initialFrame = null,
        DevelopmentLandmarks.DetailInspection? detailInspection = null, Func<byte[], ScreenImage, bool>? landingGuard = null) =>
        DevelopmentSearchBudget.RunAsync(token => FindFromEntryAsync(serial, msTemplatePath, msLargeTemplatePath,
            maxDragsPerDirection, dragDurationMs, threshold, titleTemplatePath, titleThreshold, token, preferLeftEdge,
            requestMap, selectedDiagram, targetUnitId, checkVisibleTab, onMatchedFrame, settleDraggedSelection, initialFrame,
            detailInspection, landingGuard), ct);

    private async Task<TemplateMatchResult?> FindFromEntryAsync(string serial, string msTemplatePath,
        string msLargeTemplatePath, int maxDragsPerDirection, int dragDurationMs, double threshold,
        string titleTemplatePath, double titleThreshold, CancellationToken ct, bool preferLeftEdge, DevelopmentMap? requestMap,
        DevelopmentDiagram? selectedDiagram, string? targetUnitId, bool checkVisibleTab, Action<byte[]>? onMatchedFrame,
        bool settleDraggedSelection, byte[]? initialFrame, DevelopmentLandmarks.DetailInspection? detailInspection,
        Func<byte[], ScreenImage, bool>? landingGuard)
    {
        // 露出部分轮廓的视野只能用于一次导航。额外手势使原扫描坐标失效，须从实际新画面重新定位。
        (int X, int Y)? reframeDrag = null;
        for (int pass = 0; ; pass++)
        {
            try
            {
                return await SearchRoadmapAsync(serial, msTemplatePath, msLargeTemplatePath, maxDragsPerDirection,
                    dragDurationMs, threshold, titleTemplatePath, titleThreshold, ct, preferLeftEdge, requestMap,
                    selectedDiagram, targetUnitId, checkVisibleTab && pass == 0, onMatchedFrame, settleDraggedSelection, reframeDrag,
                    pass == 0 ? initialFrame : null, detailInspection, landingGuard);
            }
            catch (LandingChanged) { return null; }
            catch (ClippedRoadmapView clipped) when (pass == 0)
            {
                reframeDrag = clipped.Drag;
                var (dx, dy) = clipped.Drag;
                _log.Info(L.Text("路线图只在边缘露出机体轮廓，从画布中央短拖后重新识别。"));
                await _automation.DragAsync(serial, 1120, 585, 1120 + dx, 585 + dy, Math.Clamp(dragDurationMs, 100, 5000), ct);
                await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
            }
        }
    }

    // 远景里相似的派生机可能干扰整屏分差，近景机体又会超过大图尺寸。只在已确认的目标格内重查同一帧，
    // 要求完整立绘达到常规阈值，中心偏差不超过半格。投影本身永远不能成为点击坐标。
    private async Task<TemplateMatchResult?> MatchRequestCellAsync(byte[] frame, string path, WaitOptions wait,
        DevelopmentNode target, DevelopmentLandmarks.Hit neighbor, CancellationToken ct)
    {
        var center = neighbor.Project(target);
        if (!RoadmapViewport.CanSelect((int)Math.Round(center.X), (int)Math.Round(center.Y))) return null;
        var bounds = RoadmapViewport.ArtworkBounds;
        int radius = (int)Math.Ceiling(neighbor.Pitch);
        int left = Math.Max(bounds.X, ((int)center.X - radius) & ~1);
        int top = Math.Max(bounds.Y, ((int)center.Y - radius) & ~1);
        int right = Math.Min(bounds.X + bounds.Width, (int)center.X + radius);
        int bottom = Math.Min(bounds.Y + bounds.Height, (int)center.Y + radius);
        var hit = await _automation.MatchRoadmapImageAsync(frame, path, wait with
        {
            Roi = new(left, top, right - left, bottom - top),
            RoadmapReferenceScale = neighbor.Scale > RoadmapUnitTemplate.LargeScale ? neighbor.Scale : null
        }, ct);
        if (hit is null || hit.Confidence < wait.Threshold ||
            Math.Abs(hit.CenterX - center.X) >= neighbor.Pitch / 2 ||
            Math.Abs(hit.CenterY - center.Y) >= neighbor.Pitch / 2) return null;
        _log.Info(L.Format($"已按同排机体 {neighbor.Node.UnitId} 定位并核对目标机体立绘，匹配 {hit.Confidence:P1}。"));
        return hit;
    }

    private async Task<TemplateMatchResult?> SearchRoadmapAsync(string serial, string msTemplatePath,
        string msLargeTemplatePath, int maxDragsPerDirection, int dragDurationMs, double threshold,
        string titleTemplatePath, double titleThreshold, CancellationToken token, bool preferLeftEdge, DevelopmentMap? requestMap,
        DevelopmentDiagram? selectedDiagram, string? targetUnitId, bool checkVisibleTab,
        Action<byte[]>? onMatchedFrame, bool settleDraggedSelection, (int X, int Y)? reframeDrag, byte[]? initialFrame,
        DevelopmentLandmarks.DetailInspection? detailInspection, Func<byte[], ScreenImage, bool>? landingGuard)
    {
        if (maxDragsPerDirection is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(maxDragsPerDirection));
        if (!double.IsFinite(threshold) || threshold is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(threshold));
        if (dragDurationMs is < 100 or > 5000) dragDurationMs = Math.Clamp(dragDurationMs, 100, 5000);
        var diagram = selectedDiagram ?? requestMap?.Diagrams.First(d => d.Tab == 1);
        // 透明立绘使用 RGB 相关性，恢复原有 0.86 下限；同时拒绝分数接近的其它位置。
        var searchArea = diagram is not null ? RoadmapViewport.Bounds : new Roi(360, 240, 1520, 700);
        // 委托的首列机体可能部分伸入半透明侧栏，匹配允许包含边缘像素；点击中心仍须落在原画布。
        var matchArea = preferLeftEdge && _fixedUnitScales
            ? (diagram is null ? new Roi(150, 104, 1730, 836) : RoadmapViewport.ArtworkBounds) : searchArea;
        var wait = new WaitOptions
        {
            Threshold = Math.Max(0.86, threshold), Roi = matchArea, RoadmapFixedScales = _fixedUnitScales,
            RoadmapAdaptiveSmall = preferLeftEdge, RoadmapControls = diagram is not null,
            RoadmapDeliveryLanding = landingGuard is not null
        };
        var targetNode = diagram?.FindNode(DevelopmentMaps.NativeSprite(msTemplatePath), targetUnitId);
        using var locator = targetNode is null ? null : new DevelopmentLandmarks(diagram!);
        DevelopmentLandmarks.View? view = null;
        (int X, int Y)? coveredArtDrag = null;
        bool diagramConfirmed = false, acquiringAnchor = false, followingPlan = false, reacquired = false;
        byte[]? previous = null;
        byte[]? inspectedFrame = null;
        TemplateMatchResult? result = null;

        bool titleConfirmed = false;
        bool coverageUncertain = false;
        bool reframed = reframeDrag.HasValue;
        bool verifyLanding = reframed && settleDraggedSelection;
        var landingDrag = reframeDrag.GetValueOrDefault();
        byte[]? missedAfterDrag = null;

        async Task DragCanvasAsync(int x, int y, int endX, int endY)
        {
            await _automation.DragAsync(serial, x, y, endX, endY, dragDurationMs, token);
            verifyLanding = settleDraggedSelection;
            landingDrag = (endX - x, endY - y);
            missedAfterDrag = null;
        }

        async Task CaptureAsync(byte[]? supplied = null)
        {
            token.ThrowIfCancellationRequested();
            async Task<byte[]> Capture()
            {
                var png = await _automation.ScreenshotAsync(serial, token);
                var image = GameResolution.ReadPng(png);
                if (image.Width != GameResolution.BaseWidth || image.Height != GameResolution.BaseHeight)
                    throw new InvalidOperationException("开发路线图需要 1920×1080 游戏画面，请先调整模拟器分辨率");
                return png;
            }
            previous = supplied ?? await Capture();
            if (titleConfirmed || string.IsNullOrEmpty(titleTemplatePath)) return;
            var options = new WaitOptions { Threshold = titleThreshold, Roi = new Roi(200, 0, 650, 150) };
            var deadline = Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
            while (await _automation.MatchImageAsync(ImageCodec.DecodePng(previous), titleTemplatePath, options, token) is null &&
                !await MatchesRoadmapUnitAsync(previous, msTemplatePath, msLargeTemplatePath, threshold, token))
            {
                if (Environment.TickCount64 >= deadline)
                {
                    await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-title", serial,
                        ImageCodec.DecodePng(previous), new { step = "进入路线图", title = Path.GetFileName(titleTemplatePath), titleThreshold });
                    throw new InvalidOperationException($"进入路线图超时：未命中 {Path.GetFileName(titleTemplatePath)}（阈值 {titleThreshold:F2}），也未识别到目标机体。");
                }
                await Task.Delay(GameTiming.ConfirmationIntervalMs, token);
                previous = await Capture();
            }
            titleConfirmed = true;
        }

        async Task<bool> InspectFrameAsync()
        {
            if (ReferenceEquals(inspectedFrame, previous) || (inspectedFrame is not null && previous!.AsSpan().SequenceEqual(inspectedFrame))) return result is not null;
            inspectedFrame = previous;
            coveredArtDrag = null;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var image = ImageCodec.DecodePng(previous!);
            // 获得方法的落点只在原分图有效。每次新截图均须排除弹层并核对缩略图，失去依据即交还入口处理。
            if (landingGuard is not null)
            {
                if (locator is null || !landingGuard(previous!, image)) throw new LandingChanged();
                diagramConfirmed = true;
            }
            if (locator is not null && !diagramConfirmed)
            {
                var seen = DevelopmentMinimap.Identify(image, token);
                diagramConfirmed = seen?.Diagram == diagram!.Id;
                if (seen is not null && !diagramConfirmed)
                {
                    var series = DevelopmentMaps.All.First(e => e.Value.Diagrams.Contains(diagram)).Key;
                    previous = await DevelopmentMinimap.ConfirmAsync(_automation, serial, series, diagram.Id,
                        GameTiming.ShortRecognitionTimeoutMs, token);
                    return await InspectFrameAsync();
                }
            }
            view = diagramConfirmed ? locator!.Observe(image, targetNode!, token) : null;
            if (detailInspection is not null && view is not null) view = detailInspection.OnReturn(view, targetNode!, previous!);
            result = view?.Target?.Art;
            var candidate = detailInspection is not null && view is not null
                ? DevelopmentLandmarks.DetailInspection.Candidate(view, targetNode!) : null;
            result ??= candidate?.Art;
            // 已定位的远处节点不在本屏。省去整帧多尺度匹配，防止把同款派生机当目标。
            var expected = view?.Anchor?.Project(targetNode!);
            double margin = view?.Anchor?.Pitch ?? 0;
            if (view?.Target is { Art: var direct })
            {
                // 在已确认的节点附近复用像素匹配的落点，保留小机体原有的点击精度。
                int x = Math.Max(matchArea.X, (direct.X - 32) & ~1), y = Math.Max(matchArea.Y, (direct.Y - 32) & ~1);
                int right = Math.Min(matchArea.X + matchArea.Width, direct.X + direct.Width + 32);
                int bottom = Math.Min(matchArea.Y + matchArea.Height, direct.Y + direct.Height + 32);
                var exact = (await FindMsMatchAsync(previous!, msLargeTemplatePath, msTemplatePath,
                    wait with { Roi = new(x, y, right - x, bottom - y) }, token))?.Match;
                if (exact is not null && RoadmapViewport.CanSelect(exact.CenterX, exact.CenterY) &&
                    Math.Abs(exact.CenterX - direct.CenterX) <= Math.Max(12, direct.Width / 5) &&
                    Math.Abs(exact.CenterY - direct.CenterY) <= Math.Max(12, direct.Height / 5)) result = exact;
            }
            else if (result is null && (expected is null || expected.Value.X >= -margin && expected.Value.X <= 1920 + margin &&
                expected.Value.Y >= -margin && expected.Value.Y <= 1080 + margin))
            {
                var neighbor = requestMap is not null && targetUnitId is not null && preferLeftEdge && _fixedUnitScales &&
                    targetNode is not null ? view?.SameRowReference(targetNode) : null;
                if (neighbor is { Scale: > RoadmapUnitTemplate.LargeScale })
                    result = await MatchRequestCellAsync(previous!, msTemplatePath, wait, targetNode!, neighbor, token);
                result ??= (await FindMsMatchAsync(previous!, msLargeTemplatePath, msTemplatePath, wait, token))?.Match;
                if (neighbor is { Scale: <= RoadmapUnitTemplate.SmallScale } && (result is null || !view!.Allows(targetNode!, result)))
                    result = await MatchRequestCellAsync(previous!, msTemplatePath, wait, targetNode!, neighbor, token);
            }
            if (result is not null && (!searchArea.Contains(result.CenterX, result.CenterY) ||
                (diagram is not null && !RoadmapViewport.CanSelect(result.CenterX, result.CenterY)) ||
                (view?.Target is null && (result.X < searchArea.X || result.Y < searchArea.Y) && result.Confidence < .90))) result = null;
            if (result is null && requestMap is not null && diagram is not null && targetUnitId is not null && view?.Anchor is null)
            {
                result = DevelopmentNodeLayout.Match(image, diagram, targetUnitId, msTemplatePath, token, out coveredArtDrag);
                if (result is not null) _log.Info(L.Text("已按分图节点布局和目标机体立绘共同定位。"));
            }
            if (result is not null && result != candidate?.Art && view is not null && !view.Allows(targetNode!, result)) result = null;
            if (landingGuard is not null && result is not null && result.Confidence < wait.Threshold) result = null;
            if (result is not null && detailInspection?.Excludes(result) == true) result = null;
            if (result is not null && landingGuard is null && (diagramConfirmed || requestMap is not null && targetUnitId is not null) &&
                DevelopmentMinimap.Identify(image, token)?.Diagram != diagram!.Id)
            {
                // 转场中的残影不能授权选点。等目标分图就绪后重新定位机体，不复用旧坐标。
                string series = DevelopmentMaps.All.First(m => m.Value.Diagrams.Contains(diagram)).Key;
                result = null;
                diagramConfirmed = false;
                previous = await DevelopmentMinimap.ConfirmAsync(_automation, serial, series, diagram.Id,
                    GameTiming.ShortRecognitionTimeoutMs, token);
                return await InspectFrameAsync();
            }
            var status = result is null ? "未命中" : candidate is null ? "命中目标" : "找到待核对立绘的相似机体";
            _log.Info(L.Format($"路线图单帧检索耗时 {elapsed.Elapsed.TotalMilliseconds:F0}ms，{L.Text(status)}"));
            if (result is null && acquiringAnchor && view?.Anchor is not null) throw new RoadmapAnchorLocated();
            if (result is null && landingGuard is null && diagram is not null && !reframed && view?.Anchor is null && !followingPlan &&
                ((view?.Candidates.Length == 0 ? coveredArtDrag : null) ?? RoadmapViewport.InwardDrag(image)) is { } inward)
                throw new ClippedRoadmapView(inward.X, inward.Y);
            return result is not null;
        }

        // 雷电曾在抬手后识别到战车，但点下时该处已移入相邻的核心战机。所有搜索出口共用这次手势的落点复核。
        // 间歇漏识时，上一张抬手后的画面只能证明画布静止。身份和坐标始终取自最新命中，不使用拖前帧。
        bool LandingConfirmed(TemplateMatchResult? lastHit, TemplateMatchResult hit)
        {
            int tolerance = Math.Clamp(Math.Min(hit.Width, hit.Height) / 16, 2, 8);
            if (lastHit is not null && (Math.Abs(hit.CenterX - lastHit.CenterX) > tolerance ||
                Math.Abs(hit.CenterY - lastHit.CenterY) > tolerance)) return false;
            if (missedAfterDrag is null) return lastHit is not null;
            RoadmapMotion.Measure(missedAfterDrag, previous!, landingDrag.X, landingDrag.Y, out bool stationary);
            return stationary;
        }

        async Task<bool> InspectAsync()
        {
            TemplateMatchResult? lastHit = null;
            long deadline = 0;
            while (true)
            {
                if (await InspectFrameAsync())
                {
                    if (!verifyLanding || LandingConfirmed(lastHit, result!))
                    {
                        verifyLanding = false;
                        onMatchedFrame?.Invoke(previous!);
                        return true;
                    }
                    if (lastHit is null) deadline = Environment.TickCount64 + GameTiming.MinimumRecognitionWindowMs;
                    lastHit = result;
                    missedAfterDrag = null;
                }
                else
                {
                    if (!verifyLanding) return false;
                    var expected = view?.Anchor?.Project(targetNode!);
                    bool stop = lastHit is null || missedAfterDrag is not null ||
                        expected is { } p && !RoadmapViewport.CanSelect((int)p.X, (int)p.Y);
                    missedAfterDrag = previous;
                    if (stop) return false;
                }
                if (!await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, token)) break;
                await CaptureAsync();
            }
            result = null;
            return false;
        }

        async Task<TemplateMatchResult?> AcquirePlanAsync()
        {
            // 首帧可能全是背景，拿不到源节点时不虚构格距。有限画布中先向目标所在侧接近，见到真实机体即交给测距。
            followingPlan = true;
            bool left = targetNode!.Column * 2 < diagram!.Columns, up = targetNode.Row * 2 < diagram.Rows;
            var axes = new[] { new DevelopmentRoutePlan.Drag(left ? 990 : -990, 0), new(0, up ? 680 : -680) };
            if (targetNode.Row == 0) Array.Reverse(axes);
            var bounds = axes.Select(d => (int)Math.Ceiling((d.Horizontal ? diagram.Columns : diagram.Rows) *
                440d / Math.Abs(d.Distance)) + 1).ToArray();
            bool[] edge = [false, false], tryReverse = [false, false], triedReverse = [false, false];
            var reveal = detailInspection?.Correction ?? (view is null ? null : DevelopmentRoutePlan.RevealNeighbor(view, diagram));
            _log.Info(L.Text("入图时还不能唯一确定参照机体，移动到相邻节点重新定位。"));
            int attempts = 0;
            for (int pass = 0; pass < bounds.Max() && !edge.All(e => e); pass++)
            for (int axis = 0; axis < 2; axis++)
            {
                if (edge[axis] || pass >= bounds[axis]) continue;
                var probe = reveal;
                reveal = null;
                var drag = probe ?? axes[axis];
                bool reverse = probe is null && tryReverse[axis];
                if (reverse)
                {
                    drag = new(-drag.X, -drag.Y);
                    tryReverse[axis] = false;
                    triedReverse[axis] = true;
                }
                if (maxDragsPerDirection > 0 && pass >= maxDragsPerDirection) continue;
                var (x, y) = drag.Start;
                var before = previous!;
                await DragCanvasAsync(x, y, x + drag.X, y + drag.Y);
                attempts++;
                var until = Environment.TickCount64 + 950;
                bool stationary;
                do
                {
                    await CaptureAsync();
                    if (await InspectAsync()) return result;
                    if (view?.Anchor is not null) return await FollowPlanAsync();
                    RoadmapMotion.Measure(before, previous!, drag.X, drag.Y, out stationary);
                    if (!stationary) break;
                } while (await GameTiming.WaitForNextObservationAsync(until, 160, token));
                if (probe is null && stationary)
                {
                    bool blank = RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(previous!));
                    // 视口可能已经越过最外一排节点。无参照的静止帧先向反面探一次，不能据此封死整条轴。
                    if (blank && !triedReverse[axis]) tryReverse[axis] = true;
                    if (!blank && !reverse) edge[axis] = true;
                }
            }
            await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-unit", serial, ImageCodec.DecodePng(previous!),
                new { diagram.Id, targetNode.UnitId, attempts, step = "未找到可校准坐标的参照机体" });
            return null;
        }

        async Task<TemplateMatchResult?> FollowPlanAsync()
        {
            followingPlan = true;
            acquiringAnchor = false;
            var plan = new DevelopmentRoutePlan(targetNode!);
            var anchor = view!.Anchor!;
            plan.Locate(anchor);
            _log.Info(L.Format($"开发分图 {diagram!.Id}：参照 {anchor.Node.UnitId} ({anchor.Node.Column},{anchor.Node.Row})，目标 {targetNode!.UnitId} ({targetNode.Column},{targetNode.Row})，相差 {plan.ColumnDelta} 列、{plan.RowDelta} 行，预计拖动 {plan.EstimatedDrags} 次。"));
            int count = 0, consecutive = 0;
            bool revealed = false;
            (int, int) last = default;
            TemplateMatchResult? Found()
            {
                _log.Info(L.Format($"分图 {diagram.Id} 已定位到目标 {targetNode.UnitId} 的选点，本次定向拖动 {count} 次。"));
                return result;
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var next = plan.Next();
                // 从获得方法进入时仅校正有实测参照的偏移，不探查相邻分图或按空白画布推算位置。
                if (landingGuard is not null && (next is null || view?.Anchor is null || count >= 2)) break;
                bool neighborProbe = false;
                if (next is null)
                {
                    if (!reframed && view is { Candidates.Length: 0 } && coveredArtDrag is { } covered)
                        throw new ClippedRoadmapView(covered.X, covered.Y);
                    // 已到预计位置仍缺少身份证据时，向最近的邻居取一次共同视野。重复回到相同位置没有新证据。
                    if (!reframed && DevelopmentNodeLayout.RevealTopRow(ImageCodec.DecodePng(previous!), token) is { } top)
                        throw new ClippedRoadmapView(top.X, top.Y);
                    if (revealed || plan.EstimatedDrags > 0) break;
                    var neighbor = diagram.Nodes!.Where(n => n != targetNode).MinBy(n =>
                        Math.Abs(n.Row - targetNode.Row) + Math.Abs(n.Column - targetNode.Column));
                    if (neighbor is null) break;
                    next = neighbor.Column != targetNode.Column
                        ? new(-Math.Sign(neighbor.Column - targetNode.Column) * 340, 0)
                        : new(0, -Math.Sign(neighbor.Row - targetNode.Row) * 220);
                    revealed = true;
                    neighborProbe = true;
                }
                var drag = next.Value;
                var heading = (Math.Sign(drag.X), Math.Sign(drag.Y));
                consecutive = last == heading ? consecutive + 1 : 1;
                if (maxDragsPerDirection > 0 && consecutive > maxDragsPerDirection) break;
                last = heading;
                var before = previous!;
                var oldAnchor = view?.Anchor;
                var (x, y) = drag.Start;
                await DragCanvasAsync(x, y, x + drag.X, y + drag.Y);
                count++;
                // 雷电低帧率可能先返回手势前的画面。按目标落点和实际位移分别判断是否能选点或继续测距。
                var until = Environment.TickCount64 + 1250;
                int shift;
                bool stationary;
                do
                {
                    await CaptureAsync();
                    if (await InspectAsync()) return Found();
                    if (oldAnchor is { } a && view?.Anchor is { } b)
                    {
                        double delta = drag.Horizontal ? a.Camera.X - b.Camera.X : a.Camera.Y - b.Camera.Y;
                        shift = (int)Math.Round(delta * (a.Pitch + b.Pitch) / 2);
                        stationary = Math.Abs(shift) < 18;
                        if (stationary) shift = 0;
                    }
                    else shift = RoadmapMotion.Measure(before, previous!, drag.X, drag.Y, out stationary);
                    if (!stationary || shift != 0) break;
                } while (await GameTiming.WaitForNextObservationAsync(until, 160, token));
                // 空网格没有能证明到边的标记。继续消耗已算出的格距，新机体一出现就重新绝对定位。
                if (stationary && view?.Anchor is null && RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(previous!)))
                    stationary = false;
                plan.Advance(drag, shift, stationary, view?.Anchor);
                var displacement = shift != 0 || stationary ? $"{shift}px" : L.Text("无可追踪参照");
                _log.Info(L.Format($"路线图第 {count} 次定向拖动 ({drag.X},{drag.Y})，观测位移 {displacement}，预计剩余 {plan.EstimatedDrags} 次。"));
                if (neighborProbe && view?.Anchor is null) break;
            }
            var deadline = Environment.TickCount64 + 1500;
            do
            {
                await CaptureAsync();
                if (await InspectAsync()) return Found();
            } while (await GameTiming.WaitForNextObservationAsync(deadline, 200, token));
            if (landingGuard is not null) return null;
            if (!reacquired)
            {
                reacquired = true;
                if (!reframed && (coveredArtDrag ?? DevelopmentNodeLayout.RevealTopRow(ImageCodec.DecodePng(previous!), token) ?? RoadmapViewport.InwardDrag(ImageCodec.DecodePng(previous!))) is { } inward)
                    throw new ClippedRoadmapView(inward.X, inward.Y);
                return await AcquirePlanAsync();
            }
            await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-unit", serial,
                ImageCodec.DecodePng(previous!), new { diagram.Id, targetNode.UnitId, count, step = "按节点格距移动后未确认机体" });
            return null;
        }

        // 截图相似只说明未观察到位移，不能用一次未生效的手势直接授权换行或结束扫描。
        long positionX = 0, positionY = 0, startX = 0, startY = 0;
        // 自定义上限按实际手势计数，换起点或缩短步长仍属于同一方向。
        (int X, int Y) lastDirection = default;
        int sameDirectionGestures = 0;
        long directionStarted = 0;
        var landmarks = diagram is null ? null : new RoadmapMotion.RequestCoverage();
        async Task<bool> StillEmptyAsync()
        {
            if (diagram is null || !RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(previous!))) return false;
            await Task.Delay(GameTiming.ConfirmationIntervalMs, token);
            await CaptureAsync();
            if (await InspectAsync()) return false;
            return RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(previous!));
        }

        async Task TryRecenterAtEntryAsync()
        {
            // 只在已确认的首张委托分图入场时尝试一次。单分图和重置后仍空白的画布照常探查。
            var alternate = requestMap?.Diagrams.FirstOrDefault(d => d.Id != diagram!.Id && !d.Ultimate);
            if (alternate is null || DevelopmentTabNavigator.Read(ImageCodec.DecodePng(previous!), alternate, token) is null) return;
            var navigator = new DevelopmentTabNavigator(_automation);
            _log.Info(L.Text("委托路线图只剩背景，切换分图后返回目标路线图重新定位。"));
            await navigator.SelectAsync(serial, alternate, titleTemplatePath, titleThreshold, token);
            if (!await navigator.SelectAsync(serial, diagram!, titleTemplatePath, titleThreshold, token))
                throw new InvalidOperationException(L.Text("未确认返回目标开发分图。"));
            if (diagramConfirmed && requestMap is not null)
            {
                var series = DevelopmentMaps.All.First(e => e.Value == requestMap).Key;
                await CaptureAsync(await DevelopmentMinimap.ConfirmAsync(_automation, serial, series, diagram!.Id,
                    GameTiming.ShortRecognitionTimeoutMs, token));
            }
            else await CaptureAsync();
        }

        async Task<RoadmapPan> DragAndMeasureAsync(int dx, int dy)
        {
            var before = previous!;
            var boundaryGestures = 0;
            var direction = dx > 0 ? "左" : dx < 0 ? "右" : dy > 0 ? "上" : "下";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                // 两次仍缺少对应点时改用短步，让稀疏节点在前后帧中保留更多重叠。
                var stepX = attempt == 2 && Math.Abs(dx) > 1 ? dx / 2 : dx;
                var stepY = attempt == 2 && Math.Abs(dy) > 1 ? dy / 2 : dy;
                // 换一个画布内的起点复核同一方向，避开原起点可能覆盖的节点/控件；不改变游戏缩放。
                var sx = dx == 0 ? 1550 - attempt * 80 : 1140 - stepX / 2;
                var sy = dy == 0 ? 840 - attempt * 50 : 590 - stepY / 2;
                if (diagram is null ? preferLeftEdge : maxDragsPerDirection > 0)
                {
                    var heading = (Math.Sign(dx), Math.Sign(dy));
                    if (heading != lastDirection)
                    {
                        lastDirection = heading;
                        sameDirectionGestures = 0;
                        directionStarted = Environment.TickCount64;
                    }
                    if (diagram is not null && sameDirectionGestures >= maxDragsPerDirection)
                        return RoadmapPan.DirectionLimit;
                    if (diagram is null && (sameDirectionGestures >= 12 || Environment.TickCount64 - directionStarted >= 60_000))
                    {
                        if (await InspectAsync()) return RoadmapPan.Found;
                        await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-motion", serial,
                            ImageCodec.DecodePng(previous!), new { direction, sameDirectionGestures, step = "同向搜索未确认边界" });
                        throw new RoadmapDirectionLimitException(L.Format($"委托路线图连续向{L.Text(direction)}搜索仍未确认边界，已停止拖动。"));
                    }
                    sameDirectionGestures++;
                }
                var lastBefore = previous!;
                _log.Info($"路线图精确拖动: ({sx},{sy}) → ({sx + stepX},{sy + stepY})，查看地图{direction}侧");
                await DragCanvasAsync(sx, sy, sx + stepX, sy + stepY);
                // DragAsync 已等待抬手。短暂等待后按新帧确认页面和移动，不在每个网格额外等五秒。
                await CaptureAsync();
                // 松手后的第一帧可能短暂显示机体大图；等待画布停稳前先核对目标。
                if (await InspectAsync()) return RoadmapPan.Found;
                if (await StillEmptyAsync())
                {
                    // 没有机体的画布里也可能有可追踪的网格或连线。可信的平移仍可用于测距。
                    var emptyShift = RoadmapMotion.Measure(lastBefore, previous!, stepX, stepY);
                    if (dx != 0) positionX += emptyShift;
                    else positionY += emptyShift;
                    return RoadmapPan.Blank;
                }
                if (result is not null) return RoadmapPan.Found;
                var released = previous!;
                // 松手后边界可能回弹。先等相邻画布的节点停稳，再用手势前后的净位移记账。
                var settleStarted = Environment.TickCount64;
                while (true)
                {
                    var movingFrame = previous!;
                    await Task.Delay(GameTiming.ConfirmationIntervalMs, token);
                    await CaptureAsync();
                    if (await InspectAsync()) return RoadmapPan.Found;
                    RoadmapMotion.Measure(movingFrame, previous!, stepX, stepY, out var settled);
                    if (settled) break;
                    if (Environment.TickCount64 - settleStarted >= GameTiming.MinimumRecognitionWindowMs)
                    {
                        if (diagram is not null) return RoadmapPan.Unlocated;
                        throw new InvalidOperationException("路线图拖动后未确认画布停稳，已停止扫描。");
                    }
                }
                // 重试时先判断本次手势。首帧到当前帧的累计变化不能证明最后一次仍有进展。
                var local = RoadmapMotion.Measure(lastBefore, previous!, stepX, stepY, out var localStationary);
                bool stationary = localStationary;
                var displacement = attempt == 0 ? local : RoadmapMotion.Measure(before, previous!, stepX, stepY, out stationary);
                // 回弹时落点可在同一边缘附近摆动数十至数百像素；不能把这段摆动累计成新列。
                var recoil = RoadmapMotion.Measure(released, previous!, -stepX, -stepY);
                var rebounded = Math.Abs(recoil) >= Math.Max(16, Math.Abs(stepX + stepY) / 5)
                    && Math.Abs(displacement) < Math.Abs(recoil);
                if (!rebounded && displacement != 0 && local != 0)
                {
                    if (dx != 0) positionX += displacement;
                    else positionY += displacement;
                    _log.Info($"路线图拖动后已观察到画布位移 {displacement}px（第 {attempt + 1} 次手势）");
                    return landmarks is null || landmarks.EnteredNewView(previous!, dx != 0, displacement)
                        ? RoadmapPan.Advanced : RoadmapPan.Sparse;
                }
                // 稀疏节点、加载或粒子容差可能掩盖真实变化；本帧必须识别后才能继续拖动。
                if (await InspectAsync()) return RoadmapPan.Found;
                // 首帧可能完全空白。相邻帧重新出现可追踪节点时，旧坐标仍未知，须从新视口重新覆盖。
                var edgeEvidence = stationary || rebounded;
                if (attempt > 0 && !rebounded)
                {
                    edgeEvidence = localStationary;
                    if (local != 0) throw new RoadmapPositionLostException(false, dx, dy);
                }
                boundaryGestures = edgeEvidence ? boundaryGestures + 1 : 0;
                if (boundaryGestures >= 2)
                {
                    // 当前边界可信，但从旧视口到边界的距离未知时不能沿用旧列的覆盖记录。
                    if (!stationary && !rebounded) throw new RoadmapPositionLostException(true, dx, dy);
                    _log.Info("路线图已在两个手势起点复核边界，按当前边界换向或结束搜索");
                    return RoadmapPan.Edge;
                }
                if (attempt == 2)
                {
                    token.ThrowIfCancellationRequested();
                    await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-motion", serial,
                        ImageCodec.DecodePng(previous!), new { step = "确认画布位移或边界", direction,
                            target = Path.GetFileName(msTemplatePath), sx, sy, dx = stepX, dy = stepY, stationary, edgeEvidence, recoil },
                        new RecognitionAttachment("before.png", lastBefore), new RecognitionAttachment("origin.png", before));
                }
                if (attempt < 2) _log.Info(edgeEvidence ? "路线图静止或回弹，换起点复核当前边界" : "路线图位移证据不足，复核同一方向");
            }
            coverageUncertain = true;
            _log.Warn("当前方向缺少位移参照，改查其他方向");
            return RoadmapPan.Unlocated;
        }

        await CaptureAsync(initialFrame);
        // 打开《机动战士高达》后，游戏若保留了另一个已选页签，在查找铁球前切回目标分图。
        // 已在该分图或页签暂不可读时，继续使用这张截图，保留只出现一帧的机体命中。
        if (landingGuard is null && checkVisibleTab && diagram is not null &&
            DevelopmentTabNavigator.Read(ImageCodec.DecodePng(previous!), diagram, token) is { Selected: false })
        {
            if (!await new DevelopmentTabNavigator(_automation).SelectAsync(serial, diagram, titleTemplatePath,
                titleThreshold, token, png => MatchesRoadmapUnitAsync(png, msTemplatePath, msLargeTemplatePath, threshold, token)))
                return null;
            await CaptureAsync();
        }
        if (diagram is not null && await InspectAsync()) return result;
        if (view?.Anchor is not null) return await FollowPlanAsync();
        if (landingGuard is not null) return null;
        // 标题可先于机体出现。手势会丢失游戏刚定位的视野，因此先从新帧复查入场位置。
        if (diagram is not null && targetUnitId is not null && !reframed)
        {
            var deadline = Environment.TickCount64 + GameTiming.MinimumRecognitionWindowMs;
            do
            {
                await Task.Delay(GameTiming.ConfirmationIntervalMs, token);
                await CaptureAsync();
                if (await InspectAsync()) return result;
                if (view?.Anchor is not null) return await FollowPlanAsync();
                if (!RoadmapMotion.IsEmptyGrid(ImageCodec.DecodePng(previous!))) break;
            } while (Environment.TickCount64 < deadline);
        }
        if (await StillEmptyAsync()) await TryRecenterAtEntryAsync();
        if (diagramConfirmed && targetNode is not null)
        {
            // 切换分图可能已得到全新的入场帧。
            if (await InspectAsync()) return result;
            return view?.Anchor is null ? await AcquirePlanAsync() : await FollowPlanAsync();
        }
        if (result is not null) return result;
        if (view?.Anchor is not null) return await FollowPlanAsync();
        landmarks?.RememberStart(previous!);
        // 两张大图共用首次画面，不增加截图或改变游戏缩放；自定义目标不推断相邻关系。
        var shortcut = GetRoadmapShortcut(msTemplatePath, msLargeTemplatePath);
        var largeWait = wait with { RoadmapFixedScales = true, RoadmapLargeOnly = true };
        TemplateMatchResult? initialTarget = null;
        TemplateMatchResult? initialOther = null;
        if (shortcut is { } hint)
        {
            initialTarget = await _automation.MatchRoadmapImageAsync(previous!, msTemplatePath, largeWait, token);
            if (File.Exists(hint.OtherTemplate))
                initialOther = await _automation.MatchRoadmapImageAsync(previous!, hint.OtherTemplate, largeWait, token);
            else
                _log.Warn("路线图快捷方向素材缺失，保留原目标搜索流程");
        }
        // 保留首次大小两档目标识别：小图命中也直接确认，不能因辅助大图存在而拖走目标。
        if (await InspectAsync()) return result;
        if (shortcut is { } direction && initialTarget is null && initialOther is not null)
        {
            // 快捷预算按实际手势计数，不复用带两次边界复核的 MoveAsync，避免扩成四次拖动。
            for (var attempt = 0; attempt < 2; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var sx = 1140 - direction.Dx / 2;
                var sy = 840 - attempt * 50;
                _log.Info($"放大辅助单位已确认，向{(direction.Dx > 0 ? "右" : "左")}快捷拖动（{attempt + 1}/2）并识别目标");
                await DragCanvasAsync(sx, sy, sx + direction.Dx, sy);
                await Task.Delay(GameTiming.RecognitionIntervalMs, token);
                await CaptureAsync();
                // 每次手势后都识别，即使像素未变也不沿用上一轮未命中结论。
                inspectedFrame = null;
                if (await InspectAsync()) return result;
                if (await StillEmptyAsync()) break;
                if (result is not null) return result;
            }
            _log.Info("两次快捷拖动后均未确认目标，从当前视口按实际边界扫描");
        }
        var stepX = 490;
        var stepY = 250;
        int maxShiftX = int.MaxValue, maxShiftY = int.MaxValue;
        if (_fixedUnitScales && string.IsNullOrEmpty(msLargeTemplatePath))
        {
            var size = _automation.GetRoadmapScanFootprint(msTemplatePath);
            // 识别区减去最大显示档位的整图，再留位置误差。手势长度和实测画布位移分别限幅。
            maxShiftX = Math.Max(1, searchArea.Width - size.Width - 8);
            maxShiftY = Math.Max(1, searchArea.Height - size.Height - 8);
            stepX = Math.Clamp((int)(maxShiftX / 1.6), 1, 720);
            stepY = Math.Clamp((int)(maxShiftY / 1.25), 1, 350);
        }

        async Task<RoadmapPan> MoveAsync(int dx, int dy)
        {
            bool horizontal = dx != 0;
            int limit = horizontal ? maxShiftX : maxShiftY;
            long origin = horizontal ? positionX : positionY;
            int step = horizontal ? stepX : stepY;
            int command = Math.Clamp(horizontal ? dx : dy, -step, step);
            var moved = await DragAndMeasureAsync(horizontal ? command : 0, horizontal ? 0 : command);
            if (moved is not (RoadmapPan.Advanced or RoadmapPan.Sparse or RoadmapPan.Blank)) return moved;
            long offset = (horizontal ? positionX : positionY) - origin;
            if (Math.Abs(offset) <= limit) return moved;
            // 快速手势可能产生惯性。先检查落点，再回到与旧视口重叠的中间位置，从那里继续短步扫描。
            double gain = Math.Abs((double)offset / command);
            int shortStep = Math.Max(1, (int)(limit / gain / 2));
            _log.Info($"路线图实际位移 {offset}px 超出可覆盖步长 {limit}px，回查中间区域，后续手势缩至 {shortStep}px");
            if (horizontal) stepX = Math.Min(stepX, shortStep);
            else stepY = Math.Min(stepY, shortStep);
            for (var retry = 0; retry < 4; retry++)
            {
                if (await InspectAsync()) return RoadmapPan.Found;
                // 以刚测得的增益估算修正量，而不是再次沿原方向拖动。
                int correction = (int)Math.Round((Math.Sign(command) * limit * .5 - offset) / gain);
                correction = Math.Clamp(correction, -Math.Abs(command), Math.Abs(command));
                if (correction == 0) break;
                var back = await DragAndMeasureAsync(horizontal ? correction : 0, horizontal ? 0 : correction);
                if (back is RoadmapPan.Found or RoadmapPan.DirectionLimit) return back;
                if (back is not (RoadmapPan.Advanced or RoadmapPan.Sparse or RoadmapPan.Blank)) break;
                offset = (horizontal ? positionX : positionY) - origin;
                if (Math.Sign(command) * offset > 0 && Math.Abs(offset) <= limit) return moved;
            }
            if (diagram is not null) return RoadmapPan.Unlocated;
            throw new InvalidOperationException(L.Text("路线图位移超过可覆盖范围，未能补查中间视口。"));
        }

        if (diagram is not null)
        {
            // 节点跨度给无法绝对定位时的探查设上界；按视野与手势的比例留重叠和边缘余量。
            // 旧资源没有跨度时使用同版主数据中最大的分图范围；不把节点行列当成相机像素。
            int Reach(int cells, int viewport, int step) => maxDragsPerDirection > 0 ? maxDragsPerDirection :
                (int)Math.Ceiling((cells + 1) * (double)viewport / step);
            // 每个探查格不超过有效识别窗口的一半。即使机体落在格缝或惯性落点偏移，
            // 相邻格仍有重叠；网格尺寸固定，惯性校正只会改变设备手势长度。
            int pitchX = Math.Min(stepX, Math.Max(1, Math.Min(searchArea.Width, maxShiftX) / 2));
            int pitchY = Math.Min(stepY, Math.Max(1, Math.Min(searchArea.Height, maxShiftY) / 2));
            // 采样间距小于相邻视野仍能完整覆盖机体的最大位移。小幅惯性越过采样点仍有重叠，
            // 按实测距离记账；仅在超过实际可覆盖范围时回查，避免将正常拖动不断修短。
            var search = new RequestCanvasSearch(
                Reach(diagram.Columns > 0 ? diagram.Columns : 23, searchArea.Width, pitchX),
                Reach(diagram.Rows > 0 ? diagram.Rows : 28, searchArea.Height, pitchY), pitchX, pitchY);
            var node = diagram.FindNode(DevelopmentMaps.NativeSprite(msTemplatePath), targetUnitId);
            var directions = diagram.SearchDirections(node?.Column ?? requestMap?.Column, node?.Row ?? requestMap?.Row,
                baseline: requestMap is not null && targetUnitId is not null);
            _log.Info(L.Format($"开发分图 {diagram.Id}：从当前视野开始查找，遇到空白转向相邻视野。"));
            async Task<RequestCanvasSearch.Reading> PanAsync(RequestCanvasSearch.Step direction, int distance)
            {
                var before = direction.X != 0 ? positionX : positionY;
                int command = Math.Min(distance, direction.X != 0 ? stepX : stepY);
                RoadmapPan pan;
                try
                {
                    pan = await MoveAsync(-direction.X * command, -direction.Y * command);
                }
                catch (RoadmapPositionLostException)
                {
                    // 到了边缘但此前的位移未知，也不能把出发格标成边缘。
                    pan = RoadmapPan.Unlocated;
                }
                if (pan != RoadmapPan.Found && await InspectAsync()) pan = RoadmapPan.Found;
                if (pan == RoadmapPan.DirectionLimit) return new(pan, null, 0);
                var net = ((direction.X != 0 ? positionX : positionY) - before) * -(direction.X + direction.Y);
                var coverage = direction.X != 0 ? maxShiftX : maxShiftY;
                return new(pan, pan != RoadmapPan.Unlocated && net > 0 && net <= coverage ? (int)net : null, command);
            }
            RequestCanvasSearch.Outcome outcome;
            try
            {
                if (view?.Anchor is not null) return await FollowPlanAsync();
                acquiringAnchor = true;
                outcome = await search.RunAsync(directions.First, directions.Second, PanAsync, token);
            }
            catch (RoadmapAnchorLocated)
            {
                acquiringAnchor = false;
                return await FollowPlanAsync();
            }
            if (outcome.Found) return result;
            await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-unit", serial,
                ImageCodec.DecodePng(previous!), new { target = Path.GetFileName(msTemplatePath), diagram.Id,
                    diagram.Columns, diagram.Rows, outcome.Samples, outcome.Uncertain, step = "分图查找结束" });
            _log.Warn(outcome.Uncertain
                ? L.Format($"开发分图 {diagram.Id} 共探查 {outcome.Samples} 次，部分位移未能核实，未确认目标机体。")
                : L.Format($"开发分图 {diagram.Id} 共探查 {outcome.Samples} 次，已到达画布边界，未确认目标机体。"));
            return null;
        }

        if (preferLeftEdge) _log.Info("角色委托：从当前行向地图左侧搜索，到左边界后再纵向扫描");
        var advance = preferLeftEdge ? (X: -stepX, Y: 0) : (X: 0, Y: -stepY);
        var firstSweep = preferLeftEdge ? (X: 0, Y: -stepY) : (X: -stepX, Y: 0);
        var stripName = preferLeftEdge ? "列" : "行";

        async Task<TemplateMatchResult?> FinishSearchAsync()
        {
            if (result is null && previous is not null)
            {
                token.ThrowIfCancellationRequested();
                if (coverageUncertain) _log.Warn("部分方向位移未知，本次仅报告未找到目标");
                _log.Warn($"路线图搜索结束，未识别目标机体 {Path.GetFileName(msTemplatePath)}");
                await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-unit", serial,
                    ImageCodec.DecodePng(previous), new { step = "在路线图确认目标机体", target = Path.GetFileName(msTemplatePath),
                        threshold = wait.Threshold, preferLeftEdge });
            }
            return result;
        }

        // 只向顶边（角色委托向左边）对齐。在当前横坐标开始首行，不再为了找角落先横穿整排。
        async Task<bool> ReachEdgeAsync(int dx, int dy, byte[]? rejoin = null, bool aligning = false)
        {
            for (var step = 0; maxDragsPerDirection == 0 || step < maxDragsPerDirection; step++)
            {
                RoadmapPan move;
                try { move = await MoveAsync(dx, dy); }
                catch (RoadmapPositionLostException lost) when (aligning && lost.SameDirection(dx, dy))
                {
                    // 起始边界之外尚无覆盖记录。单向归位只需要端点，沿该轴的旧坐标可直接舍弃。
                    if (lost.Horizontal) positionX = 0;
                    else positionY = 0;
                    _log.Info(lost.AtEdge ? "初始定位已连续两次确认静止，从当前边界开始扫描" :
                        "初始定位已确认同向移动，继续寻找该侧边界");
                    if (lost.AtEdge) return true;
                    continue;
                }
                if (move != RoadmapPan.Advanced || await InspectAsync()) return true;
                if (rejoin is not null && Math.Abs(positionX-startX) < 310 && Math.Abs(positionY-startY) < 160 &&
                    RoadmapMotion.OverlapsScannedView(rejoin, previous!, dx, dy)) return true;
            }
            _log.Warn("路线图扫描达到指定步数上限，未确认边界");
            return false;
        }
        async Task<TemplateMatchResult?> ScanAsync()
        {
            byte[]? start = null;
            try
            {
                if (!await ReachEdgeAsync(-advance.X, -advance.Y, aligning: true) || result is not null) return await FinishSearchAsync();
            }
            catch (RoadmapDirectionLimitException ex) when (preferLeftEdge)
            {
                coverageUncertain = true;
                _log.Warn(ex.Message);
                _log.Info(L.Text("委托路线图未确认左边界，改从当前列纵向查找目标。"));
            }
            if (preferLeftEdge && (!await ReachEdgeAsync(0, -firstSweep.Y, aligning: true) || result is not null))
                return await FinishSearchAsync();
            if (!preferLeftEdge)
            {
                var probe = await MoveAsync(Math.Max(1, -firstSweep.X / 3), 0);
                if (probe == RoadmapPan.Found || (probe == RoadmapPan.Advanced && await InspectAsync())) return result;
                start = probe == RoadmapPan.Advanced ? previous : null;
                (startX, startY) = (positionX, positionY);
            }
            var sweep = firstSweep;
            for (var strip = 0; maxDragsPerDirection == 0 || strip < maxDragsPerDirection; strip++)
            {
                if (!await ReachEdgeAsync(sweep.X, sweep.Y) || result is not null) return await FinishSearchAsync();
                var advanced = await MoveAsync(advance.X, advance.Y);
                if (advanced == RoadmapPan.Found) return result;
                if (advanced != RoadmapPan.Advanced)
                {
                    if (start is not null)
                    {
                        // 唯一可能遗漏的是首排起点后方。其他排全部扫完才补这一段。
                        // 沿当前所在侧直接回首排，避免为补查而横穿已经扫完的末排。
                        if (strip > 0 && (!await ReachEdgeAsync(-advance.X, -advance.Y) || result is not null)) return await FinishSearchAsync();
                        if (sweep == firstSweep)
                            await ReachEdgeAsync(-firstSweep.X, -firstSweep.Y);
                        else if (!previous!.AsSpan().SequenceEqual(start))
                            await ReachEdgeAsync(firstSweep.X, firstSweep.Y, start);
                    }
                    return await FinishSearchAsync();
                }
                if (await InspectAsync()) return result;
                sweep = (-sweep.X, -sweep.Y);
                _log.Info($"路线图换至第 {strip + 2} {stripName}后反向扫描");
            }
            _log.Warn("路线图搜索达到指定范围上限，未找到目标机体");
            return await FinishSearchAsync();
        }

        for (var restart = 0; ; restart++)
        {
            try { return await ScanAsync(); }
            catch (RoadmapPositionLostException lost)
            {
                if (restart >= 2)
                    throw new InvalidOperationException("路线图反复失去位移参照，本次未完成画布遍历");
                if (lost.Horizontal) stepX = Math.Max(1, stepX / 2);
                else stepY = Math.Max(1, stepY / 2);
                positionX = positionY = startX = startY = 0;
                _log.Info("已确认相邻画面状态，但累计位移未知，从当前视口重新对齐边界并扫描");
            }
        }
    }

    /// <summary>右/左指 ADB 手势方向：找原型高达向左，找铁球向右；仅官方路径使用该相邻关系。</summary>
    private static (string OtherTemplate, int Dx)? GetRoadmapShortcut(string target, string customLarge)
    {
        if (!string.IsNullOrEmpty(customLarge)) return null;
        var prototype = ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g0070u00100.png");
        var ball = ConfigService.ResolvePath("resources/templates/develop/dev_unit/ogk_g0010u00700.png");
        var resolved = Path.GetFullPath(ConfigService.ResolvePath(target));
        if (string.Equals(resolved, Path.GetFullPath(prototype), FileSystemPaths.Comparison)) return (ball, -850);
        if (string.Equals(resolved, Path.GetFullPath(ball), FileSystemPaths.Comparison)) return (prototype, 850);
        return null;
    }
}
