using System.Globalization;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>用当前关卡的 AP、单价和剩余次数计算本批预算。体力可以超过自然恢复上限。</summary>
internal sealed class StageSkipBudget(OnnxTextRecognizer ocr, ResourceResolver resources,
    Func<ScreenImage, CancellationToken, bool>? isExpectedHistoryHard = null)
{
    internal sealed record Stage(int Ap, int Cost, int Remaining, bool ApCapped = false)
    {
        // 999+ 只提供足够安排本批的下限，实际扣款必须由略过弹窗的两个精确余额相互验证。
        internal bool MatchesPreviewBalance(int balance) => ApCapped ? balance > Ap : balance >= Ap && balance - Ap <= 1;
        internal int CountFor(int needed) => Math.Min(needed, Math.Min(Remaining, Ap / Cost));
    }

    // 历史轨道已在导航入口确认标题。普通关也有每日余次，后续以同帧作品和已通过的目标 HARD 为准。
    private readonly SelectStageTitleRecognizer? _title = isExpectedHistoryHard is null
        ? new(resources.TemplateCandidates("resources/templates/stage/sortie/title_select_stage.png").ToArray()) : null;
    internal bool OnStage(ScreenImage f, CancellationToken ct, bool forReturn = false)
    {
        if (f.Width != 1920 || f.Height != 1080) return false;
        if (isExpectedHistoryHard is not null) return isExpectedHistoryHard(f, ct);
        // 仅同帧有返回箭头时补查平滑后的完整字形。略过预算与执行校验仍只走原识别路径。
        return forReturn ? _title!.Find(f, new(0, 0, 1000, 120), ct, smoothGlyphBrightness: 180) is not null
                         : _title!.Recognize(f, ct);
    }

    private static readonly Roi BalanceArea = new(1711, 31, 126, 32), CostArea = new(1380, 687, 84, 48),
        RemainingArea = new(1674, 631, 76, 42), RemainingRightArea = new(1683, 632, 83, 39),
        RemainingFarRightArea = new(1686, 632, 84, 39);

    internal Stage? ReadStage(ScreenImage f, bool hard, CancellationToken ct, bool checkNormalLimit = false, Action<string>? trace = null)
    {
        if (OnStage(f, ct)) return ReadConfirmedStage(f, hard, ct, checkNormalLimit, trace);
        trace?.Invoke("未确认选关页标题，未读取 AP 数字。");
        return null;
    }

    /// <summary>只用于已通过 OnStage 的同一帧，允许在读数前单独处理次数上限暗态。</summary>
    internal Stage? ReadConfirmedStage(ScreenImage f, bool hard, CancellationToken ct, bool checkNormalLimit = false, Action<string>? trace = null)
    {
        void Explain(string field, Roi area, NumericFormat format)
        {
            if (trace is not null)
                NumericOcr.Read(ocr, f, area, false, format, ct, detail => trace($"关卡{field}：{detail}"));
        }
        var balance = ReadBalance(f, ct);
        var cost = Cost(f, ct);
        if (balance is null || cost is not > 0)
        {
            if (balance is null) Explain("体力", BalanceArea, NumericFormat.ApBalance);
            if (cost is not > 0) Explain("单次消耗", CostArea, NumericFormat.Integer);
            return null;
        }
        int remaining = int.MaxValue;
        if (hard || checkNormalLimit)
        {
            // NT HARD 2 的 1/4 比 HARD 1 更靠右。每个候选都独立读取完整分数，禁止拼接残缺字形。
            var counter = ReadRemaining(f, RemainingArea, ct) ??
                ReadRemaining(f, RemainingRightArea, ct) ?? ReadRemaining(f, RemainingFarRightArea, ct);
            if (counter.HasValue) remaining = counter.Value;
            else if (hard)
            {
                Explain("剩余次数", RemainingArea, NumericFormat.Pair);
                Explain("剩余次数（右侧）", RemainingRightArea, NumericFormat.Pair);
                Explain("剩余次数（最右侧）", RemainingFarRightArea, NumericFormat.Pair);
                return null;
            }
        }
        return new(balance.Value.Ap, cost.Value, remaining, balance.Value.Capped);
    }

    internal (int Ap, bool Capped)? ReadBalance(ScreenImage f, CancellationToken ct)
        => ParseBalance(NumericOcr.Read(ocr, f, BalanceArea, false, NumericFormat.ApBalance, ct));

    internal static (int Ap, bool Capped)? ParseBalance(string? text)
    {
        var capacity = text?.Split('/', StringSplitOptions.TrimEntries);
        if (capacity is not { Length: 2 }) return null;
        var capped = capacity[0] == "999+";
        if (!Parse(capped ? "999" : capacity[0], out var ap) ||
            !Parse(capacity[1], out var max) || max <= 0) return null;
        return (ap, capped);
    }

    private int? ReadRemaining(ScreenImage frame, Roi roi, CancellationToken ct) =>
        UpgradeNumbers.TryReadPair(NumericOcr.Read(ocr, frame, roi, false, NumericFormat.Pair, ct),
            out int available, out int limit) && limit > 0
            ? available : null;

    internal int? Cost(ScreenImage f, CancellationToken ct) => Number(f, CostArea, false, ct);
    internal int? Selected(ScreenImage f, CancellationToken ct) => Number(f, new(918, 437, 110, 75), true, ct);
    internal int? ProjectedAp(ScreenImage f, CancellationToken ct)
    {
        // 红色下降箭头随数值位数一起右对齐，尤其剩 0 时会移入旧的三位数区域。
        // 箭头顶部的三行高于所有数码；定位完整的连续色带后只把右边的数值交给 OCR。
        int left = -1, right = -1;
        for (int x = 1250; x < 1436; x++)
        {
            bool red = true;
            for (int y = 601; y <= 603; y++)
            {
                int i = (y * f.Width + x) * 4;
                if (f.Bgra[i + 2] - f.Bgra[i] <= 26) red = false;
            }
            if (!red) continue;
            if (left < 0) left = x;
            else if (x != right + 1) return null;
            right = x;
        }
        if (right - left is < 11 or > 19) return null;
        var start = right + 4;
        return Number(f, new(start, 592, 1446 - start, 44), true, ct);
    }
    internal int? OriginalAp(ScreenImage f, CancellationToken ct) => Number(f, new(911, 590, 133, 47), true, ct);
    private int? Number(ScreenImage f, Roi area, bool dark, CancellationToken ct) =>
        Parse(NumericOcr.Read(ocr, f, area, dark, NumericFormat.Integer, ct), out var n) ? n : null;
    private static bool Parse(string? s, out int n) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
}
