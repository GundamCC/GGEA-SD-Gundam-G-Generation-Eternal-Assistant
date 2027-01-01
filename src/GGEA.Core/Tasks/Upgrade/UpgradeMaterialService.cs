using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>库存、已选数量和可用状态只在当前单位的材料预览中有效。</summary>
internal readonly record struct MaterialStack(int Selected, int Stock, bool Available);

/// <summary>按铜、银、金分配实际要消耗的材料份数，核实数量之后只提交一次。</summary>
internal sealed partial class UpgradeMaterialService(AutomationService automation, OnnxTextRecognizer ocr, RecognitionEvidence? evidence = null)
{
    private const string Root = "resources/templates/upgrade/";
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _title = new(Root + "title_lv_materials.png");
    private readonly TemplateImages _confirm = new(Root + "button_apply_lv.png");
    private readonly TemplateImages _minus = new(Root + "material_minus.png");
    private readonly TemplateImages _cancel = new("resources/templates/dialog/cancel.png");
    private static readonly Roi PreviewTitleArea = new(850, 30, 220, 113);
    private static readonly Roi SubmitArea = new(1030, 930, 240, 120);
    private static readonly Roi CancelArea = new(560, 920, 400, 150);
    internal sealed class PreviewFailure(string message) : InvalidOperationException(message);

    // 转场时标题可能先消失。残留的「提升LV」只能阻止点透窗口，不能授权提交或取消。
    private bool PreviewVisible(ScreenImage frame, CancellationToken ct, out bool titleVisible)
    {
        titleVisible = _title.Match(_matcher, frame, .90, PreviewTitleArea, ct) is not null;
        return titleVisible || _confirm.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, SubmitArea, ct) is not null;
    }

    internal bool TryReadPreview(ScreenImage frame, CancellationToken ct, out Roi? cancel)
    {
        cancel = null;
        if (!PreviewVisible(frame, ct, out var titleVisible)) return false;
        if (titleVisible)
            cancel = _cancel.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, CancelArea, ct)?.Region;
        return true;
    }
    // 委托入口、材料结算及返回共享同一份语言素材与页面判定。
    internal TemplateImages UnitTitles { get; } = new($"resources/templates/{UnitInfoTitle.Key}.png");
    internal TemplateMatchResult? MatchUnitTitle(ScreenImage frame, CancellationToken ct) =>
        UnitInfoTitle.Match(UnitTitles, _matcher, frame, UnitInfoTitle.Area, UnitInfoTitle.Threshold, ct);

    private readonly TemplateImages _back = new("resources/templates/common/back.png");
    private readonly TemplateImages _backArrow = new("resources/templates/stage/history_back.png");
    internal TemplateMatchResult? MatchBack(ScreenImage frame, CancellationToken ct)
    {
        var area = new Roi(0, 0, 220, 130);
        // 机体立绘透过返回按钮时，整块背景会变化，箭头本身仍可定位。
        return _back.Match(_matcher, frame, .90, area, ct) ?? _backArrow.Match(_matcher, frame, .90, area, ct);
    }
    private readonly TemplateImages _result = new(Root + "title_lv_up_complete.png");
    private readonly ScreenImage[] _icons = Enumerable.Range(1, 3)
        .Select(i => MaterialPatch(new TemplateImages(Root + $"uexp_000{i}.png").Primary)).ToArray();
    private static readonly Roi[] IconAreas = [new(932, 324, 49, 42), new(737, 323, 49, 42), new(532, 319, 49, 42)];
    private static int Center(int tier) => 960 - tier * 190;

    // 只比较原图中不透明的内部纹理，置灰的铜材料也保留同样的轮廓。
    private static ScreenImage MaterialPatch(ScreenImage sprite)
    {
        const int w = 49, h = 42;
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            Buffer.BlockCopy(sprite.Bgra, ((sprite.Height / 3 + y) * sprite.Width + sprite.Width / 5) * 4,
                pixels, y * w * 4, w * 4);
        return new() { Bgra = pixels, Width = w, Height = h };
    }

    internal static int[]? Allocate(IReadOnlyList<MaterialStack> stacks, int count)
    {
        if (count is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(count));
        var plan = new int[3];
        for (var i = 0; i < plan.Length; i++)
        {
            plan[i] = stacks[i].Available ? Math.Min(stacks[i].Stock, count) : 0;
            count -= plan[i];
        }
        return count == 0 ? plan : null;
    }

    /// <summary>完成或缺料都返回单位资料页；未知画面和未确认的提交结果中止，不重发。</summary>
    internal async Task<bool> ApplyAsync(string serial, int required, CancellationToken ct, Func<bool>? isCurrent = null)
    {
        var observed = new Observation(automation, serial, evidence, ct) { CanCancelPreview = true };
        // 标题只确认这一次预览的入口。后续按滑块、同一组图标和库存判断，避免标题淡出打断选材。
        bool entered = false;
        var entry = await observed.WaitAsync<ScrollPosition>("读取材料库存和预选份数", frame =>
        {
            if (!entered && _title.Match(_matcher, frame, .90, PreviewTitleArea, ct) is null)
            {
                observed.Page("未识别强化材料窗口");
                return null;
            }
            entered = true;
            observed.Page("强化材料窗口");
            var scroll = ReadScroll(frame);
            // 标题可能先于卡片、滑块出现。无滑块时，三档必须已经同屏，才按单行预览处理。
            return scroll is { Rows: 1 } && ReadRow(frame, 0, null, ct, observed.Trace) is null ? null : scroll;
        });
        await MoveRowAsync(observed, serial, 0, entry, ct);

        var rows = new List<MaterialRow>();
        int? gold = null;
        int current = 0;
        for (var index = 0; index < entry.Rows; index++)
        {
            if (index > 0) await ScrollAsync(index);
            var row = await WaitRowAsync(index, "读取材料库存和预选份数", useCurrent: true);
            rows.Add(row);
            gold = row.Gold;
        }

        // 只有三种通用材料都核实后才改预选。前面的 TAG 等特殊卡一律规划为零份，保留勾选开关。
        var cards = rows.SelectMany(row => row.Cards).ToArray();
        int bronze = cards.Length - 1;
        var plan = Allocate(cards.TakeLast(3).Reverse().ToArray(), required);
        if (plan is null) return await CancelAsync();
        bool adjusted = false;
        for (int i = bronze; i >= 0; i--)
        {
            int amount = bronze - i < 3 ? plan[bronze - i] : 0;
            while (cards[i].Selected > amount) await AdjustAsync(i, decrease: true);
        }
        for (int tier = 0; tier < plan.Length; tier++)
            while (cards[bronze - tier].Selected < plan[tier]) await AdjustAsync(bronze - tier, decrease: false);

        // 跨行时回看被遮住的材料。发生过调整时，从首行起核对，防止游戏同时改动其他预选。
        for (int i = adjusted ? 0 : (bronze - 2) / Columns; i < rows.Count; i++) await VisitAsync(i);
        var submit = await FindControlAsync("提交前核对材料份数和强化按钮", _confirm, SubmitArea);
        if (isCurrent?.Invoke() == false) return await CancelAsync();
        observed.CanCancelPreview = false;
        await automation.TapAsync(serial, submit.CenterX, submit.CenterY, ct);
        await WaitAfterSubmitAsync(observed, serial, ct);
        return true;

        MaterialRow? ReadChecked(ScreenImage frame, int index)
        {
            observed.Page("强化材料窗口");
            observed.Expected = index < rows.Count ? rows[index].Cards.Reverse().ToArray() : null;
            observed.Seen = null;
            var seen = ReadRow(frame, index, gold, ct, observed.Trace);
            if (seen?.Count != entry.Rows) return null;
            if (index >= rows.Count) return seen;
            var expected = rows[index].Cards;
            observed.Seen = seen.Cards.Reverse().ToArray();
            return seen.Cards.SequenceEqual(expected) ? seen : null;
        }

        Task<MaterialRow> WaitRowAsync(int index, string step, bool useCurrent) =>
            observed.WaitAsync(step, frame => ReadChecked(frame, index), useCurrent);

        async Task ScrollAsync(int index)
        {
            var position = ReadScroll(observed.Frame) ?? throw await observed.FailureAsync("定位强化材料行");
            await MoveRowAsync(observed, serial, index, position, ct);
            current = index;
        }

        async Task VisitAsync(int index)
        {
            while (current != index)
            {
                await ScrollAsync(current + Math.Sign(index - current));
                rows[current] = await WaitRowAsync(current, "复核强化材料行", useCurrent: true);
            }
        }

        async Task AdjustAsync(int index, bool decrease)
        {
            await VisitAsync(index / Columns);
            int column = index % Columns, x = ColumnX(column);
            var card = cards[index];
            if (decrease)
            {
                var minus = await FindControlAsync("核对减少材料按钮", _minus, new(x + 20, 260, 74, 60));
                await automation.TapAsync(serial, minus.CenterX, minus.CenterY, ct);
            }
            else
            {
                if (!card.Available) throw await observed.FailureAsync("核对待选材料是否可用");
                await automation.TapAsync(serial, x, 345 + rows[current].DeltaY, ct);
            }
            adjusted = true;
            cards[index] = rows[current].Cards[column] = card with { Selected = card.Selected + (decrease ? -1 : 1) };
            rows[current] = await WaitRowAsync(current, "核对调整后的材料份数", useCurrent: false);
        }

        Task<TemplateMatchResult> FindControlAsync(string step, TemplateImages template, Roi area) =>
            observed.WaitAsync(step, frame =>
            {
                if (ReadChecked(frame, current) is not { } seen) return null;
                var roi = template == _minus ? area with { Y = area.Y + seen.DeltaY } : area;
                return template.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, roi, ct);
            }, useCurrent: true);

        async Task<bool> CancelAsync()
        {
            var cancel = await FindControlAsync("取消强化材料选择", _cancel, CancelArea);
            observed.CanCancelPreview = false;
            await automation.TapAsync(serial, cancel.CenterX, cancel.CenterY, ct);
            await RequireUnitAsync(observed, "取消后返回单位资料页", ct);
            return false;
        }
    }

    private sealed record SubmissionPage(bool LevelUp, Roi Control);

    // 材料可能只增加经验。单位资料页允许按原路返回，委托是否完成仍由原角色的进度和报告按钮确认。
    private async Task WaitAfterSubmitAsync(Observation observed, string serial, CancellationToken ct)
    {
        var page = await observed.WaitAsync("确认提交强化后的页面", frame => ReadSubmissionPage(frame, observed, ct, out _));
        if (!page.LevelUp) return;

        var x = page.Control.CenterX;
        var y = page.Control.CenterY;
        automation.Log.Info(L.Format($"强化结算：准备点击 TAP TO NEXT ({x},{y})"));
        await automation.TapAsync(serial, x, y, ct);
        automation.Log.Info(L.Format($"强化结算：已发送 TAP TO NEXT 点击 ({x},{y})，等待单位资料页"));
        await RequireUnitAsync(observed, "点击 TAP TO NEXT 后确认单位资料页", ct);
    }

    private enum ReturnPage { Unit, LevelUp, List, Request }
    private sealed record ReturnAction(ReturnPage Page, Roi Control = default);

    // 提交后可能先露出资料页，随后才弹出升级结算。直到看到列表都允许处理这次迟到的结算。
    internal async Task ReturnFromUnitAsync(string serial, CancellationToken ct, Func<ScreenImage, bool>? reachedRequest = null)
    {
        var observed = new Observation(automation, serial, evidence, ct);
        var list = new TemplateImages(UpgradeListService.TitleTemplate);
        int backAttempts = 0;
        long retryBackAfter = 0;
        bool advancedResult = false;
        bool unitSeen = false, listSeen = false;
        while (true)
        {
            var action = await observed.WaitAsync<ReturnAction>("强化后返回列表", frame =>
            {
                var page = ReadSubmissionPage(frame, observed, ct, out var overlay);
                if (overlay)
                {
                    unitSeen = listSeen = false;
                    return page is { LevelUp: true } && !advancedResult ? new(ReturnPage.LevelUp, page.Control) : null;
                }
                // 新版从单位资料可直接回到委托。先停止旧页面的返回操作，报告资格交给委托流程核对。
                if (page is null && reachedRequest?.Invoke(frame) == true)
                    return new(ReturnPage.Request);
                if (page is not null) (unitSeen, listSeen) = (true, false);
                else if (list.Match(_matcher, frame, .85, RecognitionRegions.Resolve(RecognitionRegion.PageTitle,
                    frame.Width, frame.Height), ct) is not null) (unitSeen, listSeen) = (false, true);
                if (!listSeen && (!unitSeen || backAttempts >= 2 || Environment.TickCount64 < retryBackAfter)) return null;
                // 补点只能由当前帧的单位资料页授权，不能复用早先缓存的页面身份。
                if (!listSeen && backAttempts > 0 && page is null) return null;
                var back = MatchBack(frame, ct);
                if (back is not null) return new(listSeen ? ReturnPage.List : ReturnPage.Unit, back.Region);
                observed.Page(listSeen ? "强化列表，未识别返回按钮" : "单位资料页，未识别返回按钮");
                return null;
            });
            if (action.Page == ReturnPage.Request)
            {
                automation.Log.Info(L.Text("强化后已直接返回角色要求，继续核对原委托。"));
                return;
            }
            unitSeen = listSeen = false;
            ct.ThrowIfCancellationRequested();
            await automation.TapAsync(serial, action.Control.CenterX, action.Control.CenterY, ct);
            if (action.Page == ReturnPage.List)
            {
                automation.Log.Info(L.Text("已确认强化列表并点击返回，继续核对委托。"));
                return;
            }
            if (action.Page == ReturnPage.LevelUp)
            {
                advancedResult = true;
                backAttempts = 0;
                retryBackAfter = 0;
                automation.Log.Info(L.Format($"强化结算：已发送 TAP TO NEXT 点击 ({action.Control.CenterX},{action.Control.CenterY})，等待单位资料页"));
            }
            else
            {
                backAttempts++;
                retryBackAfter = Environment.TickCount64 + GameTiming.ShortRecognitionTimeoutMs;
            }
        }
    }

    private SubmissionPage? ReadSubmissionPage(ScreenImage frame, Observation observed, CancellationToken ct, out bool overlay)
    {
        overlay = true;
        if (PreviewVisible(frame, ct, out _))
        {
            observed.Page("强化材料窗口");
            return null;
        }
        if (_result.Match(_matcher, frame, .90, new Roi(720, 215, 475, 158), ct) is not null)
        {
            var next = automation.TapToNext.Recognize(frame, ct);
            observed.Page(next is null ? "LV UP 完成页，未识别继续提示" : "LV UP 完成页，已识别继续提示");
            return next is null ? null : new(true, next.Region);
        }
        overlay = false;
        if (MatchUnitTitle(frame, ct) is not { } unit)
        {
            observed.Page("未识别页面");
            return null;
        }
        observed.Page("已确认单位资料页");
        return new(false, unit.Region);
    }

    private async Task RequireUnitAsync(Observation observed, string step, CancellationToken ct)
    {
        await observed.WaitAsync(step, frame => ReadSubmissionPage(frame, observed, ct, out _) is { LevelUp: false } unit ? unit : null);
        automation.Log.Info(L.Format($"强化：{L.Text(step)}，已确认"));
    }

    // 每次强化单独保留本阶段的最后一帧；成功、取消和并发设备不会复用失败截图。
    private sealed class Observation(AutomationService automation, string serial, RecognitionEvidence? evidence, CancellationToken ct)
    {
        private ScreenImage? _frame;
        internal ScreenImage Frame => _frame ?? throw new InvalidOperationException();
        private string? _page;
        private string _step = "";
        internal bool CanCancelPreview { get; set; }
        internal MaterialStack[]? Expected { get; set; }
        internal MaterialStack[]? Seen { get; set; }
        // 仅随原来的失败诊断包保存最后一帧的读数，避免成功轮询产生磁盘写入或串入上一步的库存。
        private readonly List<string> _readings = [];
        internal void Trace(string reading) => _readings.Add(reading);

        internal void Page(string page)
        {
            if (page == _page) return;
            _page = page;
            automation.Log.Info(L.Format($"强化：{L.Text(_step)}；当前画面：{L.Text(page)}"));
        }

        internal async Task<T> WaitAsync<T>(string step, Func<ScreenImage, T?> read, bool useCurrent = false) where T : class
        {
            _step = step;
            Expected = Seen = null;
            if (!useCurrent) _frame = null;
            _page = null;
            async Task<T?> Read()
            {
                if (!useCurrent) _frame = await automation.CaptureScreenAsync(serial, ct);
                useCurrent = false;
                _readings.Clear();
                return read(Frame);
            }
            var value = await StableObservation.FirstAsync(Read, GameTiming.RecognitionTimeoutMs, ct);
            return value ?? throw await FailureAsync(step);
        }

        internal async Task<InvalidOperationException> FailureAsync(string step)
        {
            ct.ThrowIfCancellationRequested();
            var page = _page ?? "未识别页面";
            if (_frame is not null)
            {
                var store = evidence ?? automation.RecognitionEvidence;
                await store.SaveContextAsync("upgrade-material", serial, _frame,
                    new { step, page, canCancelPreview = CanCancelPreview, expected = Expected, seen = Seen, readings = _readings });
            }
            var message = L.Format($"强化未能确认步骤「{L.Text(step)}」，最后画面：{L.Text(page)}。");
            return CanCancelPreview ? new PreviewFailure(message) : new InvalidOperationException(message);
        }
    }
}
