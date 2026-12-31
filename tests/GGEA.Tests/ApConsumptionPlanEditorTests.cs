using System.Collections.ObjectModel;
using System.Text.Json;
using GGEA.App.Config;
using GGEA.App.Tasks;

namespace GGEA.Tests;

public sealed class ApConsumptionPlanEditorTests
{
    [Fact]
    public void ExpertSelection_SavesSeparatelyAndFreezesForExecution()
    {
        var g = new ApConsumptionWorkItem { WorkId = 21, HardCount = 4, HasExpert = true };
        var history = Work(21, "history", 4, history: true);
        var ordinary = Work(20, "Victory", 3);
        ObservableCollection<ApConsumptionWorkItem> items = [ordinary, g, history];
        var editor = new ApConsumptionPlanEditor(items);
        Assert.True(editor.SetStages(items, HardStageEntry.ExpertIndex, true));
        Assert.Same(g, Assert.Single(editor.Selected));
        var profile = ApConsumptionPlanner.CreateProfile("EX", items);
        var saved = Assert.Single(profile.Works, item => item.Expert);
        Assert.Empty(saved.HardStages);
        var chain = new ApConsumptionTaskChain("test", editor.Selected);
        Assert.True(editor.SetStages(items, null, false));
        Assert.Empty(editor.Selected);
        Assert.True(chain.CurrentItem!.Expert);
        Assert.True(editor.Undo());
        Assert.True(g.Expert);
        Assert.True(editor.SetStages([g], null, true));
        Assert.True(editor.SetStages([g], null, false, hardOnly: true));
        Assert.True(g.Expert);
        var roundTrip = JsonSerializer.Deserialize<ApConsumptionProfile>(JsonSerializer.Serialize(profile))!;
        g.Expert = false;
        ApConsumptionPlanner.ApplyProfile(roundTrip, items);
        Assert.Equal([HardStageEntry.ExpertIndex], g.SelectedStages);
        saved.Expert = false;
        saved.HardStages = [6];
        ApConsumptionPlanner.ApplyProfile(profile, items);
        Assert.Empty(editor.Selected);
    }

    private static ApConsumptionWorkItem Work(int id, string name, int stages, bool history = false) =>
        new() { WorkId = id, Work = name, HardCount = stages, IsHistory = history };

    [Fact]
    public void FilterAndBatch_OnlyTouchVisibleAndAvailableHardStages()
    {
        var main = Work(1, "SEED", 1);
        var other = Work(2, "Gundam 00", 5);
        var astray = Work(1, "SEED Astray", 3, history: true);
        var x = Work(7, "SEED X Astray", 3, history: true);
        var editor = new ApConsumptionPlanEditor([main, other, astray, x]);

        Assert.Same(x, Assert.Single(editor.Filter(ApWorkScope.History, "  astrAY  x  seed ")));
        Assert.Empty(editor.Filter(ApWorkScope.Main, "astray"));
        Assert.True(editor.SetStages(editor.Catalog, 5, true));
        Assert.Same(other, Assert.Single(editor.Selected));
        Assert.False(main.Hard5 || astray.Hard5 || x.Hard5);
        var matching = editor.Filter(ApWorkScope.All, "Seed");
        Assert.True(editor.SetStages(matching, null, true));
        Assert.Equal(new[] { 1 }, main.SelectedHardStages);
        Assert.Equal(new[] { 1, 2, 3 }, astray.SelectedHardStages);
        Assert.Equal(new[] { other, main, astray, x }, editor.Selected);
        Assert.True(editor.SetStages(editor.Filter(ApWorkScope.History, "  "), null, false));
        Assert.Equal(new[] { other, main }, editor.Selected);
        Assert.Equal(new[] { 5 }, other.SelectedHardStages);
        Assert.False(editor.SetStages(matching, 4, true));
        Assert.False(editor.SetStages(editor.Filter(ApWorkScope.All, "missing"), null, false));
        Assert.True(editor.Undo());
        Assert.Equal(new[] { other, main, astray, x }, editor.Selected);
    }

    [Fact]
    public void Queue_MovesAcrossUncheckedRows_AppendsOnlyNewWorks_AndUndoesClear()
    {
        var a = Work(1, "A", 3);
        var hidden = Work(2, "B", 3);
        var c = Work(3, "C", 3);
        var d = Work(1, "D", 3, history: true);
        ObservableCollection<ApConsumptionWorkItem> items = [a, hidden, c, d];
        var editor = new ApConsumptionPlanEditor(items);
        Assert.True(editor.SetStages([a, c, d], 2, true));
        editor.AcceptChanges();
        Assert.False(editor.IsDirty);
        Assert.False(editor.Move(1, 1));
        Assert.False(editor.Move(-1, 0));
        Assert.False(editor.Move(0, 3));
        Assert.False(editor.CanUndo);
        Assert.True(editor.Move(2, 0));
        Assert.True(editor.IsDirty);
        Assert.Equal(new[] { d, a, c }, editor.Selected);
        Assert.Equal(new[] { a, hidden, c, d }, editor.Catalog);
        Assert.True(editor.SetStages([d], 1, true));
        Assert.Equal(new[] { d, a, c }, editor.Selected);
        Assert.True(editor.SetStages([a], 2, false));
        Assert.True(editor.SetStages([a, hidden], 3, true));
        Assert.Equal(new[] { d, c, a, hidden }, editor.Selected);
        var order = items.ToArray();
        Assert.True(editor.SetStages(items, null, false));
        Assert.Empty(editor.Selected);
        Assert.Equal(order, items);
        Assert.True(editor.Undo());
        Assert.Equal(order, editor.Selected);
        Assert.Equal(new[] { 1, 2 }, d.SelectedHardStages);
        Assert.True(editor.RestoreOrder());
        Assert.Equal(new[] { a, hidden, c, d }, editor.Selected);
        Assert.True(editor.Undo());
        Assert.Equal(order, editor.Selected);
        for (var i = 0; i < 4; i++) Assert.True(editor.Undo());
        Assert.False(editor.CanUndo);
        Assert.False(editor.IsDirty);
        Assert.Equal(new[] { a, c, d }, editor.Selected);
    }

    [Fact]
    public void Undo_KeepsLastTwentyEdits_WithoutCountingSearchOrNoOps()
    {
        var work = Work(1, "SEED", 3);
        var editor = new ApConsumptionPlanEditor([work]);
        for (var i = 0; i < 21; i++)
        {
            var rows = editor.Filter(ApWorkScope.Main, "seed");
            Assert.True(editor.SetStages(rows, null, i % 2 == 0));
            Assert.False(editor.SetStages(rows, null, i % 2 == 0));
        }
        for (var i = 0; i < 20; i++) Assert.True(editor.Undo());
        Assert.False(editor.Undo());
        Assert.Equal(3, work.SelectedHardStages.Count);
    }

    [Fact]
    public void LegacyProfile_AndMixedProfileRoundTrip_UseActualQueueAndResetUndo()
    {
        var main = Work(7, "F91", 3);
        var other = Work(2, "Zeta", 3);
        var history = Work(7, "SEED X Astray", 3, history: true);
        ObservableCollection<ApConsumptionWorkItem> items = [main, other, history];
        var editor = new ApConsumptionPlanEditor(items);
        var legacy = JsonSerializer.Deserialize<ApConsumptionProfile>("""
            {"name":"旧方案","works":[{"workId":2,"hardStages":[1]},{"workId":7,"hardStages":[2]}]}
            """)!;
        ApConsumptionPlanner.ApplyProfile(legacy, items);
        editor.AcceptChanges();
        Assert.Equal(new[] { other, main }, editor.Selected);
        Assert.Equal(new[] { main, other, history }, editor.Catalog);
        Assert.False(history.HasSelectedStage);
        Assert.True(editor.SetStages([history], 3, true));
        Assert.True(editor.Move(0, 2));
        var mixed = ApConsumptionPlanner.CreateProfile("混排", items);
        var saved = JsonSerializer.Serialize(mixed);
        Assert.True(editor.SetStages(editor.Catalog, null, false));
        ApConsumptionPlanner.ApplyProfile(JsonSerializer.Deserialize<ApConsumptionProfile>(saved)!, items);
        editor.AcceptChanges();
        Assert.False(editor.Undo());
        Assert.False(editor.IsDirty);
        Assert.Equal(new[] { main, history, other }, editor.Selected);
        var chain = new ApConsumptionTaskChain("device", ApConsumptionPlanner.BuildExecutionPlan(items));
        foreach (var row in editor.Selected)
        {
            var current = Assert.IsType<ApConsumptionWorkItem>(chain.CurrentItem);
            Assert.Equal((row.IsHistory, row.WorkId), (current.IsHistory, current.WorkId));
            Assert.Equal(row.SelectedHardStages, current.SelectedHardStages);
            chain.MarkCurrentCompleted();
        }
        Assert.True(chain.IsCompleted);
    }
}
