using System.Globalization;
using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

internal enum UpgradeOutcome { Applied, NoMaterials, FirstUnitAtCap }

/// <summary>从挑战打开的已筛选强化列表进入首台低等级单位，结束后依原路径返回调用方。</summary>
internal sealed class UnitUpgradeService(AutomationService automation, OnnxTextRecognizer ocr, RecognitionEvidence? evidence = null)
{
    private readonly UpgradeListService _list = new(automation);
    private readonly UpgradeMaterialService _materials = new(automation, ocr, evidence);
    private readonly TemplateMatcher _matcher = new();
    private readonly TemplateImages _title = new(UpgradeListService.TitleTemplate);
    private readonly TemplateImages _lvButton = new("resources/templates/upgrade/button_lv_upgrade.png");
    private static readonly Roi LvButtonArea = new(1525, 292, 310, 115);
    private static readonly Roi FirstLevel = new(381, 417, 95, 34);
    private readonly TemplateImages _first = new("resources/templates/upgrade/first_card_lv.png", includeLowResolution: true);

    internal async Task<UpgradeOutcome> ApplyFromFilteredListAsync(string serial, int amount, CancellationToken ct,
        Func<bool>? isCurrent = null, Func<ScreenImage, bool>? reachedRequest = null)
    {
        await SelectFirstUnitAsync(serial, ct);
        var unit = await WaitForUnitAsync(serial, ct);
        UpgradeOutcome outcome;
        if (unit.Current == unit.Maximum)
        {
            await automation.TapAsync(serial, unit.Button.CenterX, unit.Button.CenterY, ct);
            await TapWhenAsync(serial, frame => OnList(frame, ct) ? _materials.MatchBack(frame, ct) : null, "未能确认强化列表的返回按钮。", ct);
            outcome = UpgradeOutcome.FirstUnitAtCap;
        }
        else
        {
            await automation.TapAsync(serial, unit.Button.CenterX, unit.Button.CenterY, ct);
            outcome = await _materials.ApplyAsync(serial, amount, ct, isCurrent) ? UpgradeOutcome.Applied : UpgradeOutcome.NoMaterials;
            await _materials.ReturnFromUnitAsync(serial, ct, reachedRequest);
        }
        return outcome;
    }

    internal async Task<UnitLevel> WaitForUnitAsync(string serial, CancellationToken ct)
    {
        ScreenImage? last = null;
        int frames = 0;
        int? titleFirstFrame = null, levelsFirstFrame = null;
        var started = Environment.TickCount64;
        UpgradeNumbers.LevelReading? current = null, maximum = null;
        var unit = await StableObservation.FirstAsync(async () =>
        {
            last = await automation.CaptureScreenAsync(serial, ct);
            frames++;
            if (titleFirstFrame is null && OnUnit(last, ct)) titleFirstFrame = frames;
            if (titleFirstFrame is null) return null;
            var level = ReadLevels(last, ct, out current, out maximum, out var valid);
            if (valid) levelsFirstFrame ??= frames;
            return level;
        }, GameTiming.RecognitionTimeoutMs, ct);
        if (unit is null)
        {
            // 保留首次业务失败的原帧。返回列表会继续截图，不能用恢复阶段的帧解释等级判定。
            var frame = last!;
            if (titleFirstFrame is null) ReadLevels(frame, ct, out current, out maximum, out _);
            await (evidence ?? automation.RecognitionEvidence).SaveContextAsync("character-request-unit-level", serial, frame,
                new { frames, elapsedMs = Environment.TickCount64 - started, titleFirstFrame, levelsFirstFrame, current, maximum, minimumCharacterConfidence = .80,
                    title = DiagnoseMatch(frame, _materials.UnitTitles, UnitInfoTitle.Area, UnitInfoTitle.Threshold, ct),
                    lvButton = DiagnoseMatch(frame, _lvButton, LvButtonArea, RecognitionRegions.MaximumButtonThreshold, ct),
                    backButton = _materials.MatchBack(frame, ct), matchThreshold = RecognitionRegions.MaximumButtonThreshold });
            throw new InvalidOperationException(L.Text("未能核对单位资料的当前等级、等级上限及按钮。"));
        }
        return unit;
    }

    internal sealed record UnitLevel(int Current, int Maximum, Roi Button);

    // 单位资料显示强化前的实际等级。两个数字分别右对齐，不读取材料预览中的预计等级。
    internal UnitLevel? ReadUnit(ScreenImage frame, CancellationToken ct)
        => OnUnit(frame, ct) ? ReadLevels(frame, ct, out _, out _, out _) : null;

    private UnitLevel? ReadLevels(ScreenImage frame, CancellationToken ct,
        out UpgradeNumbers.LevelReading currentOcr, out UpgradeNumbers.LevelReading maximumOcr, out bool valid)
    {
        currentOcr = UpgradeNumbers.ReadLevel(ocr, frame, new(1330, 309, 100, 59), ct);
        maximumOcr = UpgradeNumbers.ReadLevel(ocr, frame, new(1448, 320, 60, 50), ct);
        valid = false;
        if (currentOcr.Value is not int level || maximumOcr.Value is not int cap || level > cap) return null;
        valid = true;
        var button = level == cap ? _materials.MatchBack(frame, ct) : MatchLvButton(frame, ct);
        return button is null ? null : new(level, cap, button.Region);
    }

    // 新版挑战只列出未满级机体。首卡未加载与无匹配项都不能作为补开发的依据。
    internal async Task SelectFirstUnitAsync(string serial, CancellationToken ct)
    {
        if (!await _list.EnsureDirectionAsync(serial, UpgradeSortDirection.Ascending, ct))
            throw new InvalidOperationException(L.Text("未能在强化列表确认升序按钮状态。"));
        await TapWhenAsync(serial, frame => FindFirstUnit(frame, ct), "未确认可强化的首台机体，请检查该系列是否还有未满级机体。", ct);
    }

    internal TemplateMatchResult? FindFirstUnit(ScreenImage frame, CancellationToken ct)
    {
        if (!OnList(frame, ct)) return null;
        var label = _first.Match(_matcher, frame, .90, FirstLevel, ct);
        if (label is not null) return label with { Region = FirstLevel };

        // 720p 的窄笔画缩放后可能无法匹配 LV 素材，此时用完整英文等级行确认首卡。
        var mask = OnnxTextRecognizer.CreateWhiteMask(frame, FirstLevel, ct);
        var text = ocr.RecognizeField(mask, FirstLevel.Width, new Roi(0, 0, FirstLevel.Width, FirstLevel.Height),
            NumericFormat.Level, ct, minimum: .85);
        var level = text.Text.AsSpan().Trim();
        if (text.MinimumConfidence < .85 || !level.StartsWith("LV", StringComparison.Ordinal) ||
            !int.TryParse(level[2..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var value) || value <= 0) return null;
        return new(FirstLevel, text.Confidence);
    }

    // 仅诊断时保留低于业务门槛的候选，便于区分模板缺失和接近门槛的画面。
    private object DiagnoseMatch(ScreenImage frame, TemplateImages templates, Roi area, double threshold, CancellationToken ct)
    {
        var best = templates.Candidates.Select(t => _matcher.MatchCandidate(frame.Bgra, frame.Width, frame.Height,
            t.Bgra, t.Width, t.Height, threshold, area, ct)).Where(hit => hit is not null)
            .MaxBy(hit => hit!.Confidence);
        if (templates == _materials.UnitTitles)
        {
            // 保留原始分数，分别记录整图未达标时字形复核是否实际确认了页面。
            var review = best?.Confidence >= threshold ? null : UnitInfoTitle.Review(templates, frame, threshold, ct);
            return new { area, threshold, accepted = best?.Confidence >= threshold || review is not null, best, review };
        }
        return new { area, threshold, accepted = best?.Confidence >= threshold, best };
    }

    internal TemplateMatchResult? MatchBack(ScreenImage frame, CancellationToken ct) => _materials.MatchBack(frame, ct);
    internal bool TryReadPreview(ScreenImage frame, CancellationToken ct, out Roi? cancel) =>
        _materials.TryReadPreview(frame, ct, out cancel);
    private TemplateMatchResult? MatchLvButton(ScreenImage frame, CancellationToken ct) =>
        _lvButton.Match(_matcher, frame, RecognitionRegions.MaximumButtonThreshold, LvButtonArea, ct);
    internal bool OnUnit(ScreenImage frame, CancellationToken ct) => _materials.MatchUnitTitle(frame, ct) is not null;
    internal bool OnList(ScreenImage f, CancellationToken ct) =>
        _title.Match(_matcher, f, .85, RecognitionRegions.Resolve(RecognitionRegion.PageTitle, f.Width, f.Height), ct) is not null;
    private async Task TapWhenAsync(string serial, Func<ScreenImage, TemplateMatchResult?> observe, string failure, CancellationToken ct)
    {
        ScreenImage? last = null;
        var match = await StableObservation.FirstAsync(async () =>
            observe(last = await automation.CaptureScreenAsync(serial, ct)), GameTiming.RecognitionTimeoutMs, ct);
        if (match is null)
        {
            if (last is not null)
                await (evidence ?? automation.RecognitionEvidence).SaveContextAsync("character-request-upgrade-list", serial, last,
                    new { step = failure, onList = OnList(last, ct) });
            throw new InvalidOperationException(L.Text(failure));
        }
        await automation.TapAsync(serial, match.CenterX, match.CenterY, ct);
    }
}
