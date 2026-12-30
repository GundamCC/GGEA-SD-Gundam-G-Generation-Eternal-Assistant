using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed partial class StageSkipBudgetTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task RequestSkipDialogStopsAtThreeWhenStageCounterIsHidden(int width, int height)
    {
        // 诊断从点加号前开始。用已有选关页补上单价和余额，隐去余次以强制走弹窗上限判断。
        var archived = RequestDiagnosticReplay.SkipFrame("before-click.png", width, height);
        var stage = Frame();
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption");
        Paste(stage, Path.Combine(fixture, "ld-zz-hard3-ready.png"), 0, 0);
        for (int y = 626; y < 675; y++) Array.Clear(stage.Bgra, (y * 1920 + 1660) * 4, 120 * 4);
        var returned = new ScreenImage { Width = 1920, Height = 1080, Bgra = stage.Bgra.ToArray() };
        ScreenImage dialog;
        if (archived is not null)
        {
            dialog = ImageCodec.DecodePng(archived);
            Draw(stage, new(1711, 31, 126, 32), "137/166", true);
            Draw(returned, new(1711, 31, 126, 32), "122/166", true);
            foreach (var frame in new[] { stage, returned }) Draw(frame, new(1380, 687, 84, 48), "5", true);
            var glow = ImageCodec.DecodePng(RequestDiagnosticReplay.SkipFrame("after-click.png", width, height)!);
            Assert.NotEqual(true, SkipExecutionDialogRecognizer.CanIncrease(glow));
        }
        else
        {
            var preview = Frame();
            Paste(preview, Path.Combine(fixture, "ld-zz-preview-3.png"), 560, 205);
            dialog = ResolutionReplay.Screen(ImageCodec.EncodePng(preview.Bgra, 1920, 1080), width, height);
        }
        var result = Frame();
        Paste(result, Resource("stage/skip/skip_result.png"), 820, 30);
        var adb = Replay(stage, dialog, result, returned);
        using var ocr = new OnnxTextRecognizer();
        var log = new TestLog();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var budget = new StageSkipBudget(ocr, auto.Resources);
        var before = Assert.IsType<StageSkipBudget.Stage>(budget.ReadStage(stage, false, default, checkNormalLimit: true));
        Assert.Equal(4, before.CountFor(4));
        Assert.False(SkipExecutionDialogRecognizer.CanIncrease(dialog));
        Assert.NotNull(new SkipExecutionDialogRecognizer().Recognize(dialog, default));
        Assert.Equal(3, budget.Selected(dialog, default));
        Assert.Equal(archived is null ? 60958 : 137, budget.OriginalAp(dialog, default));
        Assert.Equal(archived is null ? 60928 : 122, budget.ProjectedAp(dialog, default));
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var batch = await CreateSkip(auto, log).SkipWithinBudgetAsync("replay", layout, budget, 4, false, default);
        Assert.True(batch.Success, batch.Message);
        Assert.Equal(3, batch.ExecutedCount);
        if (archived is not null) Assert.Equal(122, batch.RemainingAp);
        Assert.Equal(3, adb.Taps.Count);
        Assert.Equal((1674, 710), adb.Taps[0]);
        Assert.InRange(adb.Taps[1].X, 1015, 1040);
        Assert.InRange(adb.Taps[1].Y, 840, 860);
        Assert.Equal((1676, 988), adb.Taps[2]);
    }

    [Fact]
    public async Task RequestSkipDialogRejectsWrongPreviewEvenAtLimit()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption");
        var stage = Frame();
        Paste(stage, Path.Combine(fixture, "ld-zz-hard3-ready.png"), 0, 0);
        var three = Frame();
        Paste(three, Path.Combine(fixture, "ld-zz-preview-3.png"), 560, 205);
        // 用一次的预览余额替换三次的余额，保留真实按钮、次数和 AP 下降箭头。
        var one = Frame();
        Paste(one, Path.Combine(fixture, "ld-zz-preview-1.png"), 560, 205);
        for (int y = 592; y < 636; y++)
        {
            int offset = (y * 1920 + 1250) * 4;
            Buffer.BlockCopy(one.Bgra, offset, three.Bgra, offset, 196 * 4);
        }
        var adb = Replay(stage, three);
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var batch = await CreateSkip(auto, log).SkipWithinBudgetAsync("replay", layout, new(ocr, auto.Resources), 4, false, default);
        Assert.False(batch.Success);
        Assert.Contains("AP 预览", batch.Message);
        Assert.Equal(0, batch.ExecutedCount);
        Assert.Equal((1674, 710), Assert.Single(adb.Taps));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("已达本关上限")); // 关卡页已读出 3/3。
    }

    [Fact]
    public async Task RequestSkipDialogUsesOneVisibleIncreaseAndWaitsForTwo()
    {
        var stage = Frame();
        Paste(stage, Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption/ld-nt-hard1-ready.png"), 0, 0);
        var one = Frame();
        Paste(one, Path.Combine(AppContext.BaseDirectory, "Fixtures/ApConsumption/ld-zz-preview-1.png"), 560, 205);
        Draw(one, new(911, 590, 133, 47), "248", false);
        var two = Frame();
        Paste(two, Fixture("two"), 561, 206);
        Draw(two, new(911, 590, 133, 47), "248", false);
        Draw(two, new(1370, 592, 76, 44), "228", false);
        Assert.True(SkipExecutionDialogRecognizer.CanIncrease(one));
        Assert.Null(SkipExecutionDialogRecognizer.CanIncrease(two)); // 历史夹具没有保留调数箭头。
        var log = new TestLog();
        using var ocr = new OnnxTextRecognizer();
        var adb = Replay(stage, one, two);
        var get = adb.ScreenshotProvider!;
        var delayed = ImageCodec.EncodePng(one.Bgra, 1920, 1080);
        int afterIncrease = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count == 2 && ++afterIncrease == 1 ? delayed : get();
        using var auto = new AutomationService(adb, new TemplateMatcher(), log, textOcr: ocr);
        var layout = new UiLayoutService(log).Load(ConfigService.ResolvePath("resources/ui_layout/stage.json"));
        var batch = await CreateSkip(auto, log).SkipWithinBudgetAsync("replay", layout,
            new StageSkipBudget(ocr, auto.Resources), 2, false, default, isRequestCurrent: () => adb.Taps.Count < 2);
        Assert.False(batch.Success);
        Assert.True(batch.IsUnavailable);
        Assert.Equal(3, adb.Taps.Count);
        Assert.Equal((1157, 477), adb.Taps[1]);
        Assert.InRange(adb.Taps[2].X, 760, 780); // 委托刚刷新，核对后取消，不执行。
    }
}
