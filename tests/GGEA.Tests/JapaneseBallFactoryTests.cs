using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Tasks;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>用日服原图和筛选区域的组合帧回放铁球工厂，不修改全局语言。</summary>
public sealed class JapaneseBallFactoryTests
{
    /// <summary>强化页入口必须通过日文标题及按钮识别，不能仅凭导航点击就判定进入解体。</summary>
    [Fact]
    public async Task Entry_RecognizesJapaneseUpgradeAndDismantle()
    {
        var adb = new FakeAdbService(Frame("upgrade"));
        adb.ScreenshotProvider = () => Frame(adb.Taps.Count < 2 ? "upgrade" : "dismantle");
        using var automation = CreateAutomation(adb);

        Assert.True(await new DismantleEntryService(automation).OpenFromHomeAsync("replay", timeoutMs: 2000));
        Assert.Equal(new[] { (415, 1034), (938, 899) }, adb.Taps);
    }

    /// <summary>每轮重置都会重新勾选 SR 和 R，确认筛选后必须看到空提示才结束。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilteredLoop_StopsAtJapaneseEmptyPrompt(bool oneRound)
    {
        var frames = new[] { "dismantle", "auto", "selected", "confirm", "result", "empty", "dev-on" }
            .ToDictionary(name => name, Frame);
        var reset = Options(true, true, false, top: true);
        var middle = Options(true, true, false);
        var srOff = Options(false, true, false);
        var rOff = Options(false, false, false);
        var ready = Options(false, false, true);
        var staleResetShown = new HashSet<int>();
        var resetShown = new HashSet<int>();
        var readyShown = new HashSet<int>();
        var adb = new FakeAdbService(frames["dismantle"]);
        adb.ScreenshotProvider = () =>
        {
            var round = adb.Taps.Count / 9;
            var selected = oneRound && round == 0;
            var step = adb.Taps.Count % 9;
            if (step == 2)
            {
                // 重置前的旧图也只勾了 N。滑动后仍可能看到顶部，不能当作筛选完成或反复滑动。
                if (staleResetShown.Add(round)) return frames["auto"];
                if (resetShown.Add(round) || adb.Swipes.Count == round) return reset;
            }
            return step switch
            {
                1 => frames["auto"],
                2 => middle,
                3 => srOff,
                4 => rOff,
                // 只有一次能同时看到完整稀有度、来源与确定按钮。
                5 => readyShown.Add(round) ? ready : frames["dev-on"],
                6 => frames[selected ? "selected" : "empty"],
                7 when selected => frames["confirm"],
                8 when selected => frames["result"],
                _ => frames["dismantle"],
            };
        };
        using var automation = CreateAutomation(adb);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var rounds = await new DismantleService(automation, timeoutMs: 2000, settleMs: 1)
            .RunUntilEmptyAsync("replay", _ => { }, timeout.Token);

        Assert.Equal(oneRound ? 1 : 0, rounds);
        Assert.Equal(oneRound ? 16 : 7, adb.Taps.Count);
        Assert.Equal(rounds + 1, adb.Swipes.Count);
        Assert.Equal(rounds + 1, resetShown.Count);
        for (var i = 0; i <= rounds * 9; i += 9)
        {
            AssertTap(i, 208, 883); // 自动解体
            Assert.Equal((1681, 857), adb.Taps[i + 1]);
            AssertTap(i + 2, 1014, 254); // SR
            AssertTap(i + 3, 1446, 254); // R
            AssertTap(i + 4, 150, 721);  // 开发单位
            AssertTap(i + 5, 1148, 994); // 确定
        }
        AssertTap(adb.Taps.Count - 1, 959, 849); // 无推荐单位提示的 OK
        if (oneRound)
        {
            AssertTap(6, 1676, 875); // 解体
            AssertTap(7, 1148, 994); // 执行解体
            AssertTap(8, 959, 994);  // 结果 OK 居中，不能重复点击右侧执行。
        }

        void AssertTap(int index, int x, int y)
        {
            Assert.InRange(adb.Taps[index].X, x - 3, x + 3);
            Assert.InRange(adb.Taps[index].Y, y - 3, y + 3);
        }
    }

    /// <summary>原有底部画面能看到开发单位和确定按钮，但第一行稀有度已被裁掉。</summary>
    [Theory]
    [InlineData("dev-off")]
    [InlineData("dev-on")]
    public async Task BottomOnly_NeverAuthorizesFilter(string option)
    {
        var home = Frame("dismantle");
        var auto = Frame("auto");
        var reset = Options(true, true, false, top: true);
        var bottom = Frame(option);
        var adb = new FakeAdbService(home);
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            0 => home,
            1 => auto,
            _ => adb.Swipes.Count == 0 ? reset : bottom,
        };
        using var automation = CreateAutomation(adb);
        var service = new DismantleService(automation, timeoutMs: 300, settleMs: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunUntilEmptyAsync("replay", _ => { }));
        Assert.NotEmpty(adb.Swipes);
        Assert.Equal(2, adb.Taps.Count);
        Assert.Equal((1681, 857), adb.Taps[1]);
    }

    /// <summary>日服旧样本未包含中段，按滚动距离拼接上下两张原图。仅供筛选回放，原图不变。</summary>
    internal static byte[] Options(bool sr, bool r, bool development, bool top = false)
    {
        var panel = ImageCodec.DecodePng(Frame("auto"));
        // 从同一张图复制已选 N 的方框，保留 SR、R 各自的徽章和文字。
        if (sr) Copy(panel, new Roi(105, 742, 90, 84), 969, 646);
        if (r) Copy(panel, new Roi(105, 742, 90, 84), 1401, 646);
        if (!top)
        {
            var bottom = ImageCodec.DecodePng(Frame(development ? "dev-on" : "dev-off"));
            Copy(panel, new Roi(95, 574, 1716, 266), 95, 140);
            Copy(bottom, new Roi(95, 270, 1716, 410), 95, 406);
            // 滚动内容停在「其他」选项的上缘，右侧固定的重置按钮不随之移动。
            Copy(bottom, new Roi(95, 680, 1440, 94), 95, 816);
        }
        return ImageCodec.EncodePng(panel.Bgra, panel.Width, panel.Height);

        void Copy(ScreenImage source, Roi area, int x, int y)
        {
            for (var row = 0; row < area.Height; row++)
                Buffer.BlockCopy(source.Bgra, ((area.Y + row) * source.Width + area.X) * 4,
                    panel.Bgra, ((y + row) * panel.Width + x) * 4, area.Width * 4);
        }
    }

    /// <summary>没有推荐单位必须有明确日文提示，未选中任何单位的普通页面不等于清理完成。</summary>
    [Fact]
    public async Task UnselectedPage_DoesNotPretendToBeEmpty()
    {
        var adb = new FakeAdbService(Frame("dismantle"));
        using var automation = CreateAutomation(adb);
        var service = new DismantleService(automation, timeoutMs: 200, settleMs: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.WaitSelectionAsync("replay"));
        Assert.Empty(adb.Taps);
    }

    /// <summary>实例独占日语解析视图；共用的 OK、确定和筛选图标保持生产回退机制。</summary>
    private static AutomationService CreateAutomation(FakeAdbService adb) =>
        new(adb, new TemplateMatcher(), new TestLog(), tapToNextCheckDelayMs: 0,
            resources: new ResourceResolver(AppContext.BaseDirectory, "ja"));

    /// <summary>仅加载真实实机原帧，不把合成截图当作日服验证证据。</summary>
    private static byte[] Frame(string name) => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Develop", "ja-" + name + ".png"));
}
