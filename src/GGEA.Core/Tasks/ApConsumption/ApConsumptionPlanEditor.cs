using System.Collections.ObjectModel;
using GGEA.App.Config;

namespace GGEA.App.Tasks;

internal enum ApWorkScope { All, Main, History }

/// <summary>
/// 两个视图和每日任务共用一份作品对象。目录只保留初始排列，方案保存和执行始终读取 items。
/// 加载另一个方案时由调用方应用原有配置，再调用 AcceptChanges 建立新的编辑起点。
/// </summary>
internal sealed class ApConsumptionPlanEditor(ObservableCollection<ApConsumptionWorkItem> items)
{
    private const int UndoLimit = 20;
    private readonly List<SnapshotRow[]> _undo = [];
    private SnapshotRow[] _saved = Capture(items);

    public IReadOnlyList<ApConsumptionWorkItem> Catalog { get; } = items.ToArray();
    public IReadOnlyList<ApConsumptionWorkItem> Selected => ApConsumptionPlanner.BuildExecutionPlan(items);
    public bool CanUndo => _undo.Count != 0;
    public bool IsDirty => !_saved.SequenceEqual(Capture(items));

    /// <summary>在稳定的目录顺序内搜索，多个词须同时出现在作品名中，筛选不改执行计划。</summary>
    public IReadOnlyList<ApConsumptionWorkItem> Filter(ApWorkScope scope, string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var rows = scope switch
        {
            ApWorkScope.Main => Catalog.Where(row => !row.IsHistory),
            ApWorkScope.History => Catalog.Where(row => row.IsHistory),
            _ => Catalog,
        };
        return rows.Where(row => words.All(word =>
            row.Work.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    /// <summary>全选仍只选 HARD。EXPERT 必须单独勾选，清空方案时一起清除。</summary>
    public bool SetStages(IEnumerable<ApConsumptionWorkItem> rows, int? stage, bool selected, bool hardOnly = false)
    {
        var before = Capture(items);
        var tail = items.LastOrDefault(row => row.HasSelectedStage);
        // 调用方可能传入直接枚举 items 的筛选结果，移动作品前需要固定本次操作范围和次序。
        foreach (var row in rows.ToArray())
        {
            var index = items.IndexOf(row);
            if (index < 0) continue;
            var alreadySelected = row.HasSelectedStage;
            if ((stage is null or 1) && row.IsHard1Enabled) row.Hard1 = selected;
            if ((stage is null or 2) && row.IsHard2Enabled) row.Hard2 = selected;
            if ((stage is null or 3) && row.IsHard3Enabled) row.Hard3 = selected;
            if ((stage is null or 4) && row.IsHard4Enabled) row.Hard4 = selected;
            if ((stage is null or 5) && row.IsHard5Enabled) row.Hard5 = selected;
            if (!hardOnly && (stage == HardStageEntry.ExpertIndex || stage is null && !selected)) row.Expert = selected;

            // 只在首次勾选时追加，避免用户补选一关后丢失原来设置的优先级。
            if (alreadySelected || !row.HasSelectedStage) continue;
            var last = tail is null ? -1 : items.IndexOf(tail);
            if (last > index) items.Move(index, last);
            tail = row;
        }
        return Remember(before);
    }

    /// <summary>拖放和按钮均传入已选列表中的起止下标，映射到原集合后再移动。</summary>
    public bool Move(int from, int to)
    {
        var queue = Selected;
        if (from < 0 || from >= queue.Count || to < 0 || to >= queue.Count || from == to) return false;
        var before = Capture(items);
        items.Move(items.IndexOf(queue[from]), items.IndexOf(queue[to]));
        return Remember(before);
    }

    public bool RestoreOrder()
    {
        var before = Capture(items);
        ApplyOrder(Catalog);
        return Remember(before);
    }

    public void AcceptChanges()
    {
        _saved = Capture(items);
        _undo.Clear();
    }

    public bool Undo()
    {
        if (!CanUndo) return false;
        var previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        foreach (var state in previous)
        {
            state.Item.Hard1 = state.Hard1;
            state.Item.Hard2 = state.Hard2;
            state.Item.Hard3 = state.Hard3;
            state.Item.Hard4 = state.Hard4;
            state.Item.Hard5 = state.Hard5;
            state.Item.Expert = state.Expert;
        }
        ApplyOrder(previous.Select(state => state.Item));
        return true;
    }

    private void ApplyOrder(IEnumerable<ApConsumptionWorkItem> order)
    {
        var position = 0;
        foreach (var row in order)
        {
            var from = items.IndexOf(row);
            if (from != position) items.Move(from, position);
            position++;
        }
    }

    private bool Remember(SnapshotRow[] before)
    {
        if (before.SequenceEqual(Capture(items))) return false;
        if (_undo.Count == UndoLimit) _undo.RemoveAt(0);
        _undo.Add(before);
        return true;
    }

    // 保留对象引用以区分同编号的主线和历史作品，同时复制勾选值，避免后续编辑污染快照。
    private readonly record struct SnapshotRow(ApConsumptionWorkItem Item, bool Hard1, bool Hard2,
        bool Hard3, bool Hard4, bool Hard5, bool Expert);

    private static SnapshotRow[] Capture(IEnumerable<ApConsumptionWorkItem> rows) =>
        rows.Select(row => new SnapshotRow(row, row.Hard1, row.Hard2, row.Hard3, row.Hard4, row.Hard5, row.Expert)).ToArray();
}
