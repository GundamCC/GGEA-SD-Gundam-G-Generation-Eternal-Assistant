using GGEA.App.Automation;
using GGEA.App.IO;
using GGEA.App.Localization;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class DevelopService
{
    private sealed class RoadmapPositionLostException(bool atEdge, int dx, int dy) : Exception
    {
        internal bool AtEdge => atEdge;
        internal bool Horizontal => dx != 0;
        internal bool SameDirection(int x, int y) => Math.Sign(dx) == Math.Sign(x) && Math.Sign(dy) == Math.Sign(y);
    }

    /// <summary>
    /// 在已打开的路线图上搜索，返回连续两帧稳定目标但不点击，供实际画面验证复用。
    /// 官方单位先同帧检查两张放大立绘，另一单位命中时最多定向拖动两次，每次识别；未命中时对齐一侧边缘，逐行或逐列反向扫描。
    /// 固定工具栏不参与识别或边界比较。步长保留重叠，避免大比例机体跨屏漏检。
    /// </summary>
    public async Task<TemplateMatchResult?> FindOnRoadmapAsync(string serial,
        string msTemplatePath, string msLargeTemplatePath, int maxDragsPerDirection = 0,
        int dragDurationMs = 700, double threshold = 0.86, string titleTemplatePath = "",
        double titleThreshold = 0.85, CancellationToken ct = default, bool preferLeftEdge = false)
    {
        if (maxDragsPerDirection is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(maxDragsPerDirection));
        if (!double.IsFinite(threshold) || threshold is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(threshold));
        if (dragDurationMs is < 100 or > 5000) dragDurationMs = Math.Clamp(dragDurationMs, 100, 5000);
        // 透明立绘使用 RGB 相关性，恢复原有 0.86 下限；同时拒绝分数接近的其它位置。
        var searchArea = new Roi(360, 240, 1520, 700);
        var wait = new WaitOptions { Threshold = Math.Max(0.86, threshold), Roi = searchArea, RoadmapFixedScales = _fixedUnitScales, RoadmapAdaptiveSmall = preferLeftEdge };
        // 五分钟看门狗限制无进展的等待；有效位移会续期，宽图或高图不因正常扫描耗时被截断。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        byte[]? previous = null;
        byte[]? inspectedFrame = null;
        TemplateMatchResult? result = null;

        TemplateMatchResult? lastTitle = null;
        SelectStageTitleRecognizer? titleGlyphs = null;

        async Task CaptureAsync()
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
            previous = await Capture();
            if (string.IsNullOrEmpty(titleTemplatePath)) return;
            var options = new WaitOptions { Threshold = titleThreshold, Roi = new Roi(200, 0, 650, 150) };
            var check = await PageObservation.ConfirmAsync(previous, Capture,
                async (frame, _) =>
                {
                    var screen = ImageCodec.DecodePng(frame);
                    var match = await _automation.MatchImageAsync(screen, titleTemplatePath, options, token);
                    if (match is not null)
                    {
                        lastTitle = match;
                        return true;
                    }
                    // 首次匹配确定标题位置。随后搜索和拖图均在新帧核对该处字形，适配变化的画布背景。
                    if (lastTitle is null || titleThreshold > .90 ||
                        !Path.GetFileName(titleTemplatePath).Equals("title_develop.png", StringComparison.OrdinalIgnoreCase))
                        return false;
                    titleGlyphs ??= new SelectStageTitleRecognizer(titleTemplatePath);
                    var title = lastTitle.Region;
                    var pixels = new byte[title.Width * title.Height * 4];
                    for (var y = 0; y < title.Height; y++)
                        Buffer.BlockCopy(screen.Bgra, ((title.Y + y) * screen.Width + title.X) * 4,
                            pixels, y * title.Width * 4, title.Width * 4);
                    // 使用同一帧完整白字与字间空隙，忽略画布底色；机体仍须在此帧通过位置和尺寸复核。
                    return titleGlyphs.Recognize(new ScreenImage { Width = title.Width, Height = title.Height, Bgra = pixels }, token);
                },
                GameTiming.ConfirmationIntervalMs, token);
            previous = check.Frame;
            if (!check.Confirmed)
            {
                await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-title", serial,
                    ImageCodec.DecodePng(previous), new { title = Path.GetFileName(titleTemplatePath), titleThreshold,
                        previousTitleRegion = lastTitle?.Region });
                throw new InvalidOperationException("路线图标题已消失，停止拖动与点击");
            }
        }

        async Task<bool> InspectAsync()
        {
            // 确认帧若发生比例切换，复用新帧再搜索一次，不能把尚未检索的新比例拖出视野。
            // 正常未命中立即返回；仅不稳定候选触发这一次有限重试。
            for (var attempt = 0; attempt < 2; attempt++)
            {
                // 只复用字节完全一致且未确认目标的已检索帧，不用宽松的位移容差跳过新节点。
                if (inspectedFrame is not null && previous!.AsSpan().SequenceEqual(inspectedFrame)) return false;
                inspectedFrame = previous;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var found = await FindMsMatchAsync(previous!, msLargeTemplatePath, msTemplatePath, wait, token);
                _log.Info($"路线图单帧检索耗时 {elapsed.Elapsed.TotalMilliseconds:F0}ms，{(found is null ? "未命中" : "发现候选")}");
                if (found is null) return false;
                if (!await IsMatchStableAsync(async () => { await CaptureAsync(); return previous!; },
                        found.Value.TemplatePath, found.Value.Match, wait, token)) continue;
                result = found.Value.Match;
                _log.Info($"目标机体已稳定匹配: {result}");
                return true;
            }
            return false;
        }

        // 截图相似只说明未观察到位移，不能用一次未生效的手势直接授权换行或结束扫描。
        long positionX = 0, positionY = 0, startX = 0, startY = 0;
        async Task<(bool Moved, bool Found)> DragAndMeasureAsync(int dx, int dy)
        {
            var before = previous!;
            var staticGestures = 0;
            var direction = dx > 0 ? "左" : dx < 0 ? "右" : dy > 0 ? "上" : "下";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                // 两次仍缺少对应点时改用短步，让稀疏节点在前后帧中保留更多重叠。
                var stepX = attempt == 2 ? dx / 2 : dx;
                var stepY = attempt == 2 ? dy / 2 : dy;
                // 换一个画布内的起点复核同一方向，避开原起点可能覆盖的节点/控件；不改变游戏缩放。
                var sx = dx == 0 ? 1550 - attempt * 80 : 1140 - stepX / 2;
                var sy = dy == 0 ? 840 - attempt * 50 : 590 - stepY / 2;
                var lastBefore = previous!;
                _log.Info($"路线图精确拖动: ({sx},{sy}) → ({sx + stepX},{sy + stepY})，查看地图{direction}侧");
                await _automation.DragAsync(serial, sx, sy, sx + stepX, sy + stepY, dragDurationMs, token);
                // DragAsync 已等待抬手。短暂等待后按新帧确认页面和移动，不在每个网格额外等五秒。
                await Task.Delay(GameTiming.ConfirmationIntervalMs, token);
                await CaptureAsync();
                var displacement = RoadmapMotion.Measure(before, previous!, stepX, stepY, out var stationary);
                if (displacement != 0)
                {
                    if (dx != 0) positionX += displacement;
                    else positionY += displacement;
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    _log.Info($"路线图拖动后已观察到画布位移 {displacement}px（第 {attempt + 1} 次手势）");
                    return (true, false);
                }
                // 稀疏节点、加载或粒子容差可能掩盖真实变化；本帧必须识别后才能继续拖动。
                if (await InspectAsync()) return (false, true);
                // 首帧可能完全空白。相邻帧重新出现可追踪节点时，旧坐标仍未知，须从新视口重新覆盖。
                var gestureStationary = stationary;
                if (attempt > 0)
                {
                    var localShift = RoadmapMotion.Measure(lastBefore, previous!, stepX, stepY, out gestureStationary);
                    if (localShift != 0) throw new RoadmapPositionLostException(false, dx, dy);
                }
                staticGestures = gestureStationary ? staticGestures + 1 : 0;
                if (staticGestures >= 2)
                {
                    // 当前边界可信，但从旧视口到边界的距离未知时不能沿用旧列的覆盖记录。
                    if (!stationary) throw new RoadmapPositionLostException(true, dx, dy);
                    _log.Info("路线图已在两个手势起点复核画布静止，按当前边界换向或结束搜索");
                    return (false, false);
                }
                if (attempt == 2)
                {
                    token.ThrowIfCancellationRequested();
                    await _automation.RecognitionEvidence.SaveContextAsync("development-roadmap-motion", serial,
                        ImageCodec.DecodePng(previous!), new { step = "确认画布位移或边界", direction,
                            target = Path.GetFileName(msTemplatePath), sx, sy, dx = stepX, dy = stepY, stationary, gestureStationary },
                        new RecognitionAttachment("before.png", lastBefore), new RecognitionAttachment("origin.png", before));
                }
                if (attempt < 2) _log.Info(gestureStationary ? "路线图静止，换起点复核当前边界" : "路线图位移证据不足，复核同一方向");
            }
            throw new InvalidOperationException("路线图无法确认位移或边界，停止输入；本次未完成画布遍历");
        }

        await CaptureAsync();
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
            var otherStable = await IsMatchStableAsync(async () => { await CaptureAsync(); return previous!; },
                direction.OtherTemplate, initialOther, largeWait, token);
            // 确认帧可能已出现目标；辅助单位不稳定时也检查最新帧，再回退归位。
            if (await InspectAsync()) return result;
            if (otherStable)
            {
                // 快捷预算按实际手势计数，不复用带两次边界复核的 MoveAsync，避免扩成四次拖动。
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    var sx = 1140 - direction.Dx / 2;
                    var sy = 840 - attempt * 50;
                    _log.Info($"放大辅助单位已确认，向{(direction.Dx > 0 ? "右" : "左")}快捷拖动（{attempt + 1}/2）并识别目标");
                    await _automation.DragAsync(serial, sx, sy, sx + direction.Dx, sy, dragDurationMs, token);
                    await Task.Delay(GameTiming.RecognitionIntervalMs, token);
                    await CaptureAsync();
                    // 每次手势后都识别，即使像素未变也不沿用上一轮未命中结论。
                    inspectedFrame = null;
                    if (await InspectAsync()) return result;
                }
                _log.Info("两次快捷拖动后均未确认目标，从当前视口按实际边界扫描");
            }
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

        async Task<(bool Moved, bool Found)> MoveAsync(int dx, int dy)
        {
            bool horizontal = dx != 0;
            int limit = horizontal ? maxShiftX : maxShiftY;
            long origin = horizontal ? positionX : positionY;
            int step = horizontal ? stepX : stepY;
            int command = Math.Clamp(horizontal ? dx : dy, -step, step);
            var moved = await DragAndMeasureAsync(horizontal ? command : 0, horizontal ? 0 : command);
            if (!moved.Moved) return moved;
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
                if (await InspectAsync()) return (true, true);
                // 以刚测得的增益估算修正量，而不是再次沿原方向拖动。
                int correction = (int)Math.Round((Math.Sign(command) * limit * .5 - offset) / gain);
                correction = Math.Clamp(correction, -Math.Abs(command), Math.Abs(command));
                if (correction == 0) break;
                var back = await DragAndMeasureAsync(horizontal ? correction : 0, horizontal ? 0 : correction);
                if (back.Found) return back;
                if (!back.Moved) break;
                offset = (horizontal ? positionX : positionY) - origin;
                if (Math.Sign(command) * offset > 0 && Math.Abs(offset) <= limit) return (true, false);
            }
            throw new InvalidOperationException(L.Text("路线图位移超过可覆盖范围，未能补查中间视口。"));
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
                _log.Warn($"路线图搜索结束，未稳定识别目标机体 {Path.GetFileName(msTemplatePath)}");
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
                (bool Moved, bool Found) move;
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
                if (move.Found || !move.Moved || await InspectAsync()) return true;
                if (rejoin is not null && Math.Abs(positionX-startX) < 310 && Math.Abs(positionY-startY) < 160 &&
                    RoadmapMotion.OverlapsScannedView(rejoin, previous!, dx, dy)) return true;
            }
            _log.Warn("路线图扫描达到指定步数上限，未确认边界");
            return false;
        }
        async Task<TemplateMatchResult?> ScanAsync()
        {
            if (!await ReachEdgeAsync(-advance.X, -advance.Y, aligning: true) || result is not null) return await FinishSearchAsync();

            byte[]? start = null;
            if (preferLeftEdge)
            {
                // 角色委托先沿当前行找向左边界，再从左列开始覆盖其余画布。先往上看，再从顶端向下扫完这一列，避免横穿整图后才回到起点上方。
                if (!await ReachEdgeAsync(0, -firstSweep.Y, aligning: true) || result is not null) return await FinishSearchAsync();
            }
            else
            {
                var probe = await MoveAsync(Math.Max(1, -firstSweep.X / 3), 0);
                if (probe.Found || (probe.Moved && await InspectAsync())) return result;
                start = probe.Moved ? previous : null;
                (startX, startY) = (positionX, positionY);
            }
            var sweep = firstSweep;
            for (var strip = 0; maxDragsPerDirection == 0 || strip < maxDragsPerDirection; strip++)
            {
                if (!await ReachEdgeAsync(sweep.X, sweep.Y) || result is not null) return await FinishSearchAsync();
                var advanced = await MoveAsync(advance.X, advance.Y);
                if (advanced.Found) return result;
                if (!advanced.Moved)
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
