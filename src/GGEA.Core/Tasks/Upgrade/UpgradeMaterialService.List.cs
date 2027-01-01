using GGEA.App.Vision;

namespace GGEA.App.Tasks;

internal sealed partial class UpgradeMaterialService
{
    private const int Columns = 5;
    private static int ColumnX(int column) => 580 + column * 190;

    // Gold 是从首行开始的全局格号。通用材料始终按金、银、铜连续排列，可以跨过行尾。
    private sealed record MaterialRow(int Index, int Count, int DeltaY, int? Gold, MaterialStack[] Cards);

    // 固定视窗只有一行。滑块在顶部和底部时卡片都回到同一基准位置，中间行需要修正拖动余量。
    private sealed record ScrollPosition(int Rows, int Top, int Travel)
    {
        internal int DistanceTo(int row) => Rows == 1 ? 0 :
            (int)Math.Round((row / (Rows - 1d) - Top / (double)Travel) * (Rows * 250 - 238));

        internal bool At(int row) => row == 0 ? Top <= 1 :
            row == Rows - 1 ? Top >= Travel - 1 : Math.Abs(DistanceTo(row)) <= 18;
    }

    private static ScrollPosition? ReadScroll(ScreenImage frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080) return null;
        int first = -1, last = -1;
        for (var y = 258; y < 496; y++)
        {
            var i = (y * frame.Width + 1440) * 4;
            if (frame.Bgra[i] < 226 || frame.Bgra[i + 1] < 223 || frame.Bgra[i + 2] < 199) continue;
            if (first < 0) first = y;
            if (last >= 0 && y != last + 1) return null;
            last = y;
        }
        if (first < 0) return new(1, 0, 0);
        int length = last - first + 1;
        // 238 像素轨道和视窗，行距约 250。两行的滑块实测为 113 像素。
        int rows = (int)Math.Round(238d * 238 / (length * 250));
        if (rows == 1 && length >= 224) return new(1, 0, 0);
        if (rows is < 2 or > 12 || Math.Abs(238d * 238 / (rows * 250) - length) > 3) return null;
        return new(rows, first - 258, 238 - length);
    }

    // 拖动后只接受目标行的滑块位置。旧帧、弹性回滚和半张卡片不能授权下一次点选。
    private async Task MoveRowAsync(Observation observed, string serial, int target, ScrollPosition position, CancellationToken ct)
    {
        for (var attempt = 0; !position.At(target); attempt++)
        {
            if (attempt >= 4) throw await observed.FailureAsync("定位强化材料行");
            int distance = position.DistanceTo(target);
            int start = distance > 0 ? 475 : 275;
            // 从第二、三格之间的空隙起手，不碰素材、减号或下方勾选开关。
            if (position.Rows == 2)
                await automation.SwipeAsync(serial, 865, start, 865, distance > 0 ? 275 : 475, 280, ct);
            else
                await automation.DragAsync(serial, 865, start, 865, start - Math.Clamp(distance, -200, 200), 360, ct);

            var previous = position;
            position = await observed.WaitAsync<ScrollPosition>("定位强化材料行", frame =>
            {
                observed.Page("等待强化材料列表移动");
                if (ReadScroll(frame) is not { } next || next.Rows != previous.Rows ||
                    (next.Top - previous.Top) * Math.Sign(distance) <= 0) return null;
                if (next.Rows == 2 && !next.At(target)) return null;
                return next;
            });
        }
    }

    // 中间行由滑块估算高度，再从未置灰的数字笔画确定纵向偏移。首尾行仍按原固定纹理校验。
    private static int? MiddleRowOffset(ScreenImage frame, int estimate)
    {
        bool HasDigits(int center, int y)
        {
            int bright = 0;
            for (var x = center - 65; x < center + 65; x++)
            {
                int p = (y * frame.Width + x) * 4;
                if (frame.Bgra[p] > 205 && frame.Bgra[p + 1] > 205 && frame.Bgra[p + 2] > 205 && ++bright >= 6)
                    return true;
            }
            return false;
        }

        for (int column = 0; column < Columns; column++)
        {
            int x = ColumnX(column);
            for (int y = 387 + estimate - 12; y <= 387 + estimate + 12; y++)
                if (!HasDigits(x, y - 1) && HasDigits(x, y) && HasDigits(x, y + 23) && !HasDigits(x, y + 24))
                    return y - 387;
        }
        return null;
    }

    private MaterialRow? ReadRow(ScreenImage frame, int index, int? knownGold, CancellationToken ct, Action<string>? trace)
    {
        if (ReadScroll(frame) is not { } scroll || index >= scroll.Rows || !scroll.At(index)) return null;
        var last = index == scroll.Rows - 1;
        var offset = index == 0 || last ? 0 : MiddleRowOffset(frame, scroll.DistanceTo(index));
        if (offset is not int dy) return null;

        int? gold = knownGold;
        int start = index * Columns;
        int hits = 0;
        for (int column = 0; column < Columns; column++)
        {
            for (int tier = 0; tier < 3; tier++)
            {
                var area = IconAreas[tier];
                var patch = area with { X = area.X + ColumnX(column) - Center(tier), Y = area.Y + dy };
                if (!TemplateMatcher.MatchesFixedTexture(frame, _icons[tier], patch, .92)) continue;
                int candidate = start + column - (2 - tier);
                // 不能把缺图标的格子猜成通用材料，也不能从孤立的银/铜反推前一页看不到的金。
                if ((gold is null && tier != 2) || (gold is not null && candidate != gold)) return null;
                gold = candidate;
                hits++;
            }
        }

        if (last && (gold is null || gold + 2 < start || gold + 2 >= start + Columns)) return null;
        if (!last && gold is not null && gold + 2 < start + Columns) return null;
        int size = last ? gold!.Value + 3 - start : Columns;
        int common = gold is int first ? Math.Max(0, start + size - Math.Max(start, first)) : 0;
        if (hits != common) return null;

        var cards = new MaterialStack[size];
        for (var i = 0; i < size; i++)
        {
            var line = new Roi(ColumnX(i) - 70, 384 + dy, 140, 29);
            if (!UpgradeNumbers.TryReadMaterialPair(ocr, frame, line, ct,
                out var selected, out var stock, out var contrast, trace)) return null;
            bool active = contrast >= 105;
            if (contrast is > 60 and < 105)
            {
                if (stock is < 100000 or > 9999999 || !HasBrightMaterialDigits(frame, line)) return null;
                active = true;
            }
            cards[i] = new(selected, stock, active && stock > 0);
        }
        return new(index, scroll.Rows, dy, gold, cards);
    }

    // 六、七位库存占满字行后，中位亮度会落在笔画上。只对可用性存疑的长库存复核原图，
    // 避开卡片两端的斜边，要求同时存在成片的白色笔画和相差至少 105 级的暗底。
    internal static bool HasBrightMaterialDigits(ScreenImage frame, Roi line)
    {
        const int margin = 6;
        int bright = 0, dark = 0;
        for (int y = line.Y; y < line.Y + line.Height; y++)
        for (int x = line.X + margin; x < line.X + line.Width - margin; x++)
        {
            int p = (y * frame.Width + x) * 4;
            var b = frame.Bgra[p];
            var g = frame.Bgra[p + 1];
            var r = frame.Bgra[p + 2];
            if (b >= 205 && g >= 205 && r >= 205) bright++;
            if (b <= 100 && g <= 100 && r <= 100) dark++;
        }
        int area = (line.Width - 2 * margin) * line.Height;
        return bright * 20 >= area && dark * 10 >= area;
    }

    internal MaterialStack[]? ReadStacks(ScreenImage frame, CancellationToken ct)
    {
        if (_title.Match(_matcher, frame, .90, PreviewTitleArea, ct) is null ||
            ReadRow(frame, 0, null, ct, null) is not { Count: 1 } row) return null;
        return row.Cards.TakeLast(3).Reverse().ToArray();
    }
}
