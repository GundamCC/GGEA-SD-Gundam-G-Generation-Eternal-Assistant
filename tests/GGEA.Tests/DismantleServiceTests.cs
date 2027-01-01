using GGEA.App.Automation;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using System.IO;

namespace GGEA.Tests;

/// <summary>使用真实模板合成页面，验证解体循环只在明确空提示时结束且区域和点击顺序正确。</summary>
public sealed class DismantleServiceTests
{
    /// <summary>按页面内容创建截图，截图切换由输入触发，避免依赖截图调用次数。</summary>
    private static byte[] Frame(params (string Path, int X, int Y)[] items)
    {
        var pixels = TestImageFactory.CreateBgra(1920, 1080, 20);
        foreach (var (path, x, y) in items) DismantleEntryTests.Paste(pixels,
            path == "result-title" ? Path.Combine(AppContext.BaseDirectory, "Fixtures", "Develop", "dismantle_result_title.png")
                : "resources/templates/" + path + ".png", x, y);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    /// <summary>零轮空结果和解体一轮再空结果均使用中间弹窗 OK，普通结果则使用底部 OK。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Loop_StopsOnlyAtExplicitEmpty(bool oneRound, bool emptyOk)
    {
        var home = Frame(("upgrade/title_dismantle", 220, 19), ("upgrade/filter_off", 1650, 712), ("upgrade/button_auto_dismantle", 79, 848));
        var reset = Frame(("upgrade/auto_dismantle", 851, 3), ("upgrade/button_reset", 1552, 821));
        var top = JapaneseBallFactoryTests.Options(false, false, false, top: true);
        // 若 SR、R 已关闭，应直接勾选开发单位，不做反向切换。
        var off = FilterFrame(development: false);
        var on = FilterFrame(development: true);
        var selected = Frame(("upgrade/title_dismantle", 220, 19), ("upgrade/button_dismantle", 1491, 814));
        var confirmation = Frame(("upgrade/dismantle_confirm", 851, 2), ("upgrade/button_execute_dismantle", 962, 934));
        var result = Frame(("result-title", 851, 2), ("dialog/button_ok", 777, 931));
        var transition = Frame(("upgrade/button_execute_dismantle", 962, 934));
        var empty = emptyOk ? Frame(("dialog/no_recommended_units", 438, 470), ("dialog/button_ok", 777, 790))
            : Frame(("dialog/no_recommended_units", 438, 470));
        var adb = new FakeAdbService(home);
        var resultFrames = 0;
        var pendingCheck = oneRound ? 2 : 0;
        adb.ScreenshotProvider = () =>
        {
            var count = adb.Taps.Count;
            if (oneRound && count is >= 4 and <= 6) return count == 4 ? selected : count == 5 ? confirmation
                : resultFrames++ == 0 ? transition : result;
            if (oneRound && count >= 7) count -= 7;
            return count switch
            {
                0 => home, 1 => reset, 2 => adb.Swipes.Count == adb.Taps.Count / 7 ? top : off,
                3 => pendingCheck-- > 0 ? off : on, 4 => empty, _ => home
            };
        };
        var service = new DismantleService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), oneRound ? 3000 : 150, 1);
        if (!emptyOk)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunUntilEmptyAsync("device", _ => { }));
            Assert.Equal(4, adb.Taps.Count);
            return;
        }
        Assert.Equal(oneRound ? 1 : 0, await service.RunUntilEmptyAsync("device", _ => { }));
        Assert.Equal(oneRound ? 12 : 5, adb.Taps.Count);
        Assert.Equal(oneRound ? 2 : 1, adb.Swipes.Count);
        Assert.InRange(adb.Taps[^1].Y, 780, 920);
        if (oneRound) Assert.InRange(adb.Taps[6].Y, 931, 1060);
    }

    // 共用同一套控件布局，只换用简中开发单位和确定。进入筛选后标题暂时消失不影响选择。
    private static byte[] FilterFrame(bool development, Action<byte[]>? change = null, bool sr = false, bool r = false)
    {
        var pixels = ImageCodec.DecodePng(JapaneseBallFactoryTests.Options(sr, r, development)).Bgra;
        Array.Clear(pixels, 0, 1920 * 140 * 4);
        DismantleEntryTests.Paste(pixels, "resources/templates/upgrade/option/option_dev_unit_" +
            (development ? "on" : "off") + ".png", 110, 684);
        DismantleEntryTests.Paste(pixels, "resources/templates/common/button_confirm.png", 962, 934);
        change?.Invoke(pixels);
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    /// <summary>两组必须完整读出。混入任一其他来源、额外高稀有度或 N 取消时都不能确定。</summary>
    [Theory]
    [InlineData(150, 254, true)]   // UR
    [InlineData(582, 254, true)]   // SSR
    [InlineData(150, 350, false)]  // N
    [InlineData(582, 721, true)]   // 机体补给
    [InlineData(1446, 721, true)]  // 其他
    [InlineData(1014, 254, null)]  // SR 被遮挡
    [InlineData(1446, 721, null)]  // 来源不完整
    public void Filter_RejectsUnsafeOrMissingBox(int x, int y, bool? selected)
    {
        var png = FilterFrame(true, pixels =>
        {
            if (selected.HasValue)
                DismantleEntryTests.Paste(pixels, selected.Value ? DismantleFilterRecognizer.Checked :
                    DismantleFilterRecognizer.Unchecked, x - 38, y - 35);
            else
                for (var row = y - 45; row < y + 45; row++) Array.Clear(pixels, (row * 1920 + x - 48) * 4, 96 * 4);
        });
        using var automation = new AutomationService(new FakeAdbService(png), new TemplateMatcher(), new TestLog());
        var filters = new DismantleFilterRecognizer(automation);
        var frame = ImageCodec.DecodePng(png);
        var normal = filters.NormalRow(frame, default);
        Assert.NotNull(normal);
        Assert.Null(filters.Read(frame, normal.Value, default));
    }

    /// <summary>切换回执迟到时不能补点。条件满足但按钮还没出现，下一帧也必须重新检查。</summary>
    [Theory]
    [InlineData("sr", 3)]
    [InlineData("r", 4)]
    [InlineData("development", 5)]
    [InlineData("changed", 5)]
    public async Task Filter_StaleOrChangedFrameNeverConfirms(string stuck, int expectedTaps)
    {
        var home = Frame(("upgrade/title_dismantle", 220, 19), ("upgrade/filter_off", 1650, 712), ("upgrade/button_auto_dismantle", 79, 848));
        var reset = Frame(("upgrade/auto_dismantle", 851, 3), ("upgrade/button_reset", 1552, 821));
        var initial = FilterFrame(false, sr: true, r: true);
        var srOff = FilterFrame(false, r: true);
        var rOff = FilterFrame(false);
        var noButton = FilterFrame(true, pixels => Array.Clear(pixels, 920 * 1920 * 4, 160 * 1920 * 4));
        var changed = FilterFrame(true, sr: true);
        var adb = new FakeAdbService(home);
        var observed = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => home, 1 => reset, 2 => initial,
            3 => stuck == "sr" ? initial : srOff,
            4 => stuck == "r" ? srOff : rOff,
            _ => stuck == "development" ? rOff : observed++ == 0 ? noButton : changed
        };
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var service = new DismantleService(automation, 400, 1);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunUntilEmptyAsync("device", _ => { }));
        Assert.Contains("N", error.Message);
        Assert.Equal(expectedTaps, adb.Taps.Count);
        if (stuck == "changed") Assert.True(observed >= 2);
    }

    /// <summary>用本地雷电原帧回放至解体预览，所有输入只记录在假设备上，原图不随仓库分发。</summary>
    [Theory]
    [InlineData(1280)]
    [InlineData(1600)]
    [InlineData(1920)]
    [InlineData(2560)]
    public async Task Filter_LocalReplayOnlyNAndDevelopment(int width)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_DISMANTLE_DIR");
        if (string.IsNullOrEmpty(path)) return;
        byte[] Load(string name) => TestImageFactory.ThroughResolution(File.ReadAllBytes(Path.Combine(path, name + ".png")), width);
        var frames = new[] { "home", "auto", "reset", "mid", "sr-off", "r-off", "dev-on", "selected", "confirm" }
            .ToDictionary(name => name, Load);
        var adb = new FakeAdbService(frames["home"]);
        var stale = new HashSet<int>();
        adb.ScreenshotProvider = () => frames[adb.Taps.Count switch
        {
            0 => "home", 1 => "auto", 2 => adb.Swipes.Count == 0 ? "reset" : "mid",
            3 => stale.Add(3) ? "mid" : "sr-off",
            4 => stale.Add(4) ? "sr-off" : "r-off",
            5 => stale.Add(5) ? "r-off" : "dev-on",
            6 => "selected", _ => "confirm"
        }];
        using var automation = new AutomationService(adb, new TemplateMatcher(), new TestLog());
        var filters = new DismantleFilterRecognizer(automation);
        var extra = ImageCodec.DecodePng(Load("supply-on"));
        Assert.Null(filters.Read(extra, filters.NormalRow(extra, default)!.Value, default));
        var service = new DismantleService(automation, 2000, 1);
        // 没有真实解体结果，截断在假设备记录最终按钮的时刻。
        adb.TapFailure = (_, _) => adb.Taps.Count == 8 ? new OperationCanceledException() : null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunUntilEmptyAsync("device", _ => { }));
        Assert.Single(adb.Swipes);
        Assert.Equal(8, adb.Taps.Count);
        Assert.InRange(adb.Taps[2].X, 1010, 1018);
        Assert.InRange(adb.Taps[3].X, 1442, 1450);
        Assert.InRange(adb.Taps[4].X, 146, 154);
        Assert.InRange(adb.Taps[4].Y, 715, 725);
        Assert.InRange(adb.Taps[5].Y, 980, 1010);
        Assert.InRange(adb.Taps[6].X, 1650, 1700);
        Assert.InRange(adb.Taps[7].X, 1110, 1180);
    }

    /// <summary>空提示必须在中央区域，不能用按钮缺失或标题外的空提示推断已经清理完。</summary>
    [Theory]
    [InlineData(470, true)]
    [InlineData(50, false)]
    public async Task EmptyPrompt_RespectsRegion(int y, bool expected)
    {
        var adb = new FakeAdbService(Frame(("dialog/no_recommended_units", 438, y)));
        var service = new DismantleService(new AutomationService(adb, new TemplateMatcher(), new TestLog()), 100, 1);
        if (expected) Assert.Null(await service.WaitSelectionAsync("device"));
        else await Assert.ThrowsAsync<InvalidOperationException>(() => service.WaitSelectionAsync("device"));
        Assert.Empty(adb.Taps);
    }

    /// <summary>共享区域按用户给定边距计算，不能把无推荐单位 OK 放到普通底部区域。</summary>
    [Fact]
    public void DialogRegions_HaveSpecifiedBounds()
    {
        Assert.Equal(new Roi(0, 290, 1920, 500), RecognitionRegions.Resolve(RecognitionRegion.DialogPrompt, 1920, 1080));
        Assert.Equal(new Roi(0, 780, 1920, 140), RecognitionRegions.Resolve(RecognitionRegion.DialogButtons, 1920, 1080));
        Assert.Equal(new Roi(1490, 795, 430, 165), RecognitionRegions.Resolve(RecognitionRegion.DismantleButton, 1920, 1080));
    }
}
