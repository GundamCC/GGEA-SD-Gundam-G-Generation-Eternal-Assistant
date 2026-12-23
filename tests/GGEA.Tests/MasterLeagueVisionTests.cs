using System.IO;
using GGEA.App.Tasks;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.Tests;

/// <summary>实机区域回放验证数值隔离和半透明 SKIP，复合图仅包含必要识别区域。</summary>
public sealed class MasterLeagueVisionTests
{
    // 在已有实机区域上模拟入场动画中的双线角标，避免把玩家卡片和昵称带入仓库。
    internal static void DrawSelection(ScreenImage screen, int slot, int inset = 0, int corners = 4, bool solid = false)
    {
        var left = 4 + slot * 286;
        foreach (var (x, dx) in new[] { (left, 1), (left + 272, -1) })
        foreach (var (y, dy) in new[] { (107, 1), (976, -1) })
        {
            if (corners-- <= 0) return;
            for (var row = 0; row < 35; row++)
            for (var col = 0; col < 35; col++)
            {
                if (!solid && Math.Min(row, col) is not (0 or 1 or 5 or 6)) continue;
                var index = ((y + (row + inset) * dy) * screen.Width + x + (col + inset) * dx) * 4;
                screen.Bgra[index] = 195;
                screen.Bgra[index + 1] = 183;
                screen.Bgra[index + 2] = dy > 0 ? (byte)110 : (byte)165;
            }
        }
    }

    [Theory]
    [InlineData(0, -2)]
    [InlineData(1, 0)]
    [InlineData(2, 3)]
    [InlineData(3, -3)]
    [InlineData(4, 2)]
    public void SelectedOpponent_DimCornersIdentifyOnlyOneCard(int slot, int inset)
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var frame = Fixture("opponents-silver");
        DrawSelection(frame, slot, inset, corners: 3);
        Assert.Equal(slot, vision.ReadSelectedOpponent(frame));
        DrawSelection(frame, (slot + 1) % 5);
        Assert.Null(vision.ReadSelectedOpponent(frame));
    }

    [Fact]
    public void SelectedOpponent_RejectsPartialCornersSolidHighlightsAndConflictingStyles()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var frame = Fixture("opponents-silver");
        DrawSelection(frame, 2, corners: 2);
        DrawSelection(frame, 4, solid: true);
        Assert.Null(vision.ReadSelectedOpponent(frame));
        // 旧样式的两条连续亮边仍要生效，也不能覆盖另一列的完整选中框。
        for (var y = 260; y < 850; y++)
        foreach (var x in new[] { 290, 562 })
        {
            var p = (y * frame.Width + x) * 4;
            frame.Bgra[p] = 253;
            frame.Bgra[p + 1] = 254;
            frame.Bgra[p + 2] = 135;
        }
        Assert.Equal(1, vision.ReadSelectedOpponent(frame));
        DrawSelection(frame, 2);
        Assert.Null(vision.ReadSelectedOpponent(frame));
    }

    /// <summary>本地实机逐一选位的明暗帧。节日卡面变化不应影响五个积分位置、刷新次数及对战按钮。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void SelectedOpponent_RecordedSeasonCardsAndScores(int slot)
    {
        var dir = Environment.GetEnvironmentVariable("GGEA_TEST_LEAGUE_SELECTION_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        foreach (var phase in new[] { "a", "b" })
        {
            var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(dir, "slots", $"slot-{slot}-{phase}.png")));
            Assert.Equal(slot - 1, vision.ReadSelectedOpponent(frame));
            var page = vision.ReadAfterSelection(frame, slot - 1, default);
            Assert.NotNull(page);
            Assert.Equal(5, page.RefreshRemaining);
            Assert.Equal(5, page.Opponents.Count);
            Assert.All(page.Opponents, opponent => Assert.True(opponent.Unchallenged));
            Assert.NotNull(vision.FindBattleButton(frame, default));
        }
    }

    /// <summary>实机零分列表上只替换标记，检验计分开始前的 WIN、缺字和错误底色。</summary>
    [Fact]
    public void Opponents_SeasonVictoryRequiresCompleteWinOnRedBanner()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var frame = Fixture("opponents-silver");
        using var mat = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        var red = new Scalar(32, 30, 130, 255);
        void Draw(int x, string word, Scalar color)
        {
            using var banner = mat[new Rect(x, 574, 70, 60)];
            banner.SetTo(color);
            Cv2.PutText(banner, word, new Point(9, 35), HersheyFonts.HersheySimplex, .9, Scalar.White, 2);
        }

        Draw(4, "WIN", new Scalar(130, 30, 32, 255));
        Draw(284, "WI", red);
        Draw(570, "WIN", red);
        Draw(856, "WIN", red);
        Draw(1142, "WIN", red);
        var mixed = vision.ReadOpponents(frame, default);
        Assert.NotNull(mixed);
        Assert.Equal(new[] { false, false, true, true, true }, mixed.Opponents.Select(o => o.Victory));
        Assert.Equal(0, mixed.Opponents[2].Points);
        Assert.Equal(1, MasterLeagueProgress.Choose(mixed, false).Index);

        Draw(4, "WIN", red);
        Draw(284, "WIN", red);
        var complete = vision.ReadOpponents(frame, default);
        Assert.NotNull(complete);
        Assert.All(complete.Opponents, o => { Assert.True(o.Victory); Assert.False(o.Defeat); });
    }

    /// <summary>全胜不依赖无关按钮与数字；缺少任何一列胜利或页面标题时仍不能直接确认完成。</summary>
    [Fact]
    public void Opponents_AllVictory_IsIndependentOfActionControls()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var pixels = Fixture("all-victory").Bgra.ToArray();
        void Clear(int x, int y, int width, int height)
        {
            for (var row = y; row < y + height; row++) Array.Clear(pixels, (row * 1920 + x) * 4, width * 4);
        }
        ScreenImage Screen() => ImageCodec.DecodePng(ImageCodec.EncodePng(pixels, 1920, 1080));
        Clear(1445, 810, 400, 160);
        Clear(1100, 28, 30, 46);
        Clear(0, 716, 1445, 66);
        var page = vision.ReadOpponents(Screen(), default);
        Assert.NotNull(page);
        Assert.All(page.Opponents, opponent => { Assert.True(opponent.Victory); Assert.Null(opponent.Points); });
        Assert.Null(page.RefreshRemaining);
        // 四胜不能利用该快捷路径；原有选敌门禁也不能被缺失按钮绕过。
        var complete = pixels.ToArray();
        Clear(1138, 570, 106, 70);
        Assert.Null(vision.ReadOpponents(Screen(), default));
        pixels = complete;
        Clear(200, 0, 440, 100);
        Assert.Null(vision.ReadOpponents(Screen(), default));
    }

    /// <summary>青铜已有积分及银级全零都必须完整读取，不能把 O、Pt 或评级当作数字。</summary>
    [Theory]
    [InlineData("bronze")]
    [InlineData("silver")]
    [InlineData("gold")]
    [InlineData("master")]
    public void Opponents_RealRegions_ReadCompletePage(string name)
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var page = vision.ReadOpponents(Fixture($"opponents-{name}"), default);
        Assert.NotNull(page);
        Assert.Equal(5, page.RefreshRemaining);
        Assert.Equal(name == "bronze" ? new[] { 3664, 0, 0, 0, 117 }
            : name == "gold" ? new[] { 15522, 19702, 22041, 0, 0 } : new[] { 0, 0, 0, 0, 0 },
            page.Opponents.Select(o => o.Points!.Value));
        if (name == "bronze") Assert.True(page.Opponents[4].Defeat);
        else if (name is "silver" or "master") Assert.All(page.Opponents, o => Assert.True(o.Unchallenged));
    }

    /// <summary>白金列表的五位数左沿曾被截断。完整时读全分数，遮挡分数时仍能根据胜利标记选敌。</summary>
    [Fact]
    public void Opponents_CompletedScoreUnknown_DoesNotBlockNextOpponent()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var frame = Fixture("opponents-platinum");
        var known = vision.ReadOpponents(frame, default);
        Assert.NotNull(known);
        Assert.Equal(22988, known.Opponents[0].Points);
        // 保留真实胜利标记，仅遮住该列积分。
        for (var y = 716; y < 782; y++) Array.Clear(frame.Bgra, (1920 * y + 56) * 4, 226 * 4);
        var page = vision.ReadOpponents(frame, default);
        Assert.NotNull(page);
        Assert.True(page.Opponents[0].Victory);
        Assert.Null(page.Opponents[0].Points);
        Assert.Equal(2, MasterLeagueProgress.Choose(page, false).Index);
        Assert.True(page.SameAs(known));
        var unknown = page with { Opponents = new[] { new MasterLeagueOpponent(null, false, false) }.Concat(page.Opponents.Skip(1)).ToArray() };
        Assert.True(MasterLeagueProgress.IsConsistent(unknown));
        Assert.Equal(2, MasterLeagueProgress.Choose(unknown, false).Index);
    }

    /// <summary>整个右侧积分区缺失也不影响选敌；大师最高纪录和其他段位门槛都不再读取。</summary>
    [Theory]
    [InlineData("master")]
    [InlineData("bronze")]
    public void OpponentReading_IgnoresAllRightPanelScores(string league)
    {
        using var ocr = new OnnxTextRecognizer();
        var original = Fixture($"opponents-{league}");
        var pixels = original.Bgra.ToArray();
        for (var y = 100; y < 800; y++) Array.Clear(pixels, (y * 1920 + 1445) * 4, 410 * 4);
        var screen = ImageCodec.DecodePng(ImageCodec.EncodePng(pixels, 1920, 1080));
        var page = new MasterLeagueVision(ocr).ReadOpponents(screen, default);
        Assert.NotNull(page);
        Assert.Equal(2, MasterLeagueProgress.Choose(page, false).Index);
    }

    /// <summary>两种动态背景使用同一用户 SKIP 素材与遮罩，结算页不得出现假 SKIP。</summary>
    [Theory]
    [InlineData("skip-a", true)]
    [InlineData("skip-b", true)]
    [InlineData("preparation", false)]
    [InlineData("opponents-silver", false)]
    public void Skip_UsesTextContourMask(string fixture, bool expected)
    {
        using var ocr = new OnnxTextRecognizer();
        var result = new MasterLeagueVision(ocr).ReadBattle(Fixture(fixture), default);
        Assert.Equal(expected, result.Skip is not null);
        Assert.False(result.ResultVisible);
        if (result.Skip is not null) Assert.Equal((1510, 53), (result.Skip.CenterX, result.Skip.CenterY));
    }

    // 在实机帧上模拟按钮变暗，覆盖旧门槛会漏掉的匹配区间。
    [Fact]
    public void Skip_DimmedBattleFrameStillMatchesAtButtonCenter()
    {
        using var ocr = new OnnxTextRecognizer();
        var screen = Fixture("skip-a");
        for (var y = 5; y < 105; y++)
            for (var x = 1405; x < 1615; x++)
                for (var channel = 0; channel < 3; channel++)
                {
                    var index = (y * screen.Width + x) * 4 + channel;
                    screen.Bgra[index] = (byte)Math.Max(0, screen.Bgra[index] - 16);
                }

        var skip = new MasterLeagueVision(ocr).ReadBattle(screen, default).Skip;
        Assert.NotNull(skip);
        Assert.InRange(skip.Confidence, .90, .949999);
        Assert.Equal((1510, 53), (skip.CenterX, skip.CenterY));
    }

    /// <summary>挑战次数来自准备页，变更次数来自确认弹窗，不共用同一个计数器。</summary>
    [Fact]
    public void Counts_UseTheirOwnPages()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        Assert.Equal(5, vision.ReadChallengeRemaining(Fixture("preparation"), default));
        var dialog = vision.ReadRefreshDialog(Fixture("change"), default);
        Assert.NotNull(dialog);
        Assert.Equal(0, dialog.CurrentPoints);
        Assert.Equal(5, dialog.Remaining);
        Assert.Equal((1148, 995), (dialog.ConfirmButton.CenterX, dialog.ConfirmButton.CenterY));
    }

    /// <summary>信息弹层必须同时具备选敌页和自身标题；普通列表不能触发关闭，弹层也不能当作可用列表。</summary>
    [Fact]
    public void StageBoostInfo_RequiresBothTitles_AndBlocksOpponentReading()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var screen = Fixture("stage-boost-info");
        var info = vision.FindStageBoostInfo(screen, default);
        Assert.NotNull(info);
        Assert.Equal((960, 441), (info.CenterX, info.CenterY));
        Assert.Null(vision.ReadOpponents(screen, default));
        Assert.Null(vision.FindStageBoostInfo(Fixture("opponents-bronze"), default));
        var pixels = screen.Bgra.ToArray();
        Array.Clear(pixels, 0, 1920 * 100 * 4);
        Assert.Null(vision.FindStageBoostInfo(ImageCodec.DecodePng(ImageCodec.EncodePng(pixels, 1920, 1080)), default));
    }

    /// <summary>五种角色背景、末列选中光效与列间像素偏移不能遮蔽全胜标记；没有标记的普通列表不能误判胜利。</summary>
    [Fact]
    public void Opponents_AllVictory_RecognizesEveryColumnWithoutScoreDependency()
    {
        using var ocr = new OnnxTextRecognizer();
        var vision = new MasterLeagueVision(ocr);
        var page = vision.ReadOpponents(Fixture("all-victory"), default);
        Assert.NotNull(page);
        Assert.All(page.Opponents, o => { Assert.True(o.Victory); Assert.False(o.Defeat); });
        foreach (var fixture in new[] { "opponents-silver", "opponents-master" })
        {
            var unplayed = vision.ReadOpponents(Fixture(fixture), default);
            Assert.NotNull(unplayed);
            Assert.All(unplayed.Opponents, o => Assert.False(o.Victory));
        }
        var mixed = vision.ReadOpponents(Fixture("opponents-bronze"), default);
        Assert.NotNull(mixed);
        Assert.True(mixed.Opponents[4].Defeat);
        Assert.False(mixed.Opponents[4].Victory);
    }

    /// <summary>从测试输出读取原像素区域复合图，不依赖本机 ADB、日志或原始截图路径。</summary>
    internal static ScreenImage Fixture(string name) => ImageCodec.DecodePng(File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, $"Fixtures/Navigation/master-league-{name}.png")));
}
