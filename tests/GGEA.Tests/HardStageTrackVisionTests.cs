using System.IO;
using GGEA.App.Config;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class HardStageTrackVisionTests
{
    [Theory]
    [InlineData("ApConsumption/ld-zz-hard3-ready", 18, 3, 1, 409, 728)]
    [InlineData("ApConsumption/ja-zeta-hard2-ready", 15, 2, 3, 790, 668)]
    [InlineData("ApConsumption/ja-zeta-hard2-done", 15, 2, 1, 409, 668)]
    [InlineData("StageNodes/hard2-complete-2-mumu16416", 20, 2, 2, 600, 668)]
    public void PassedTarget_UsesActualNumberAndBadgeRegardlessOfSelection(
        string fixture, int normalCount, int selected, int target, int x, int y)
    {
        var track = Read(fixture, normalCount, target);

        Assert.Equal(selected, track.Selected);
        Assert.Equal(1, track.First);
        Assert.Equal(3, track.Last);
        Assert.False(track.Locked);
        AssertPassedAt(track, x, y);
    }

    [Fact]
    public void CompletedHardTwo_DoesNotAuthorizeAdjacentNextHardThree()
    {
        var track = Read("StageNodes/hard2-complete-2-mumu16416", 20, 3);

        Assert.Equal(2, track.Selected);
        Assert.Equal(3, track.Last);
        Assert.Null(track.PassedTarget);
        Assert.True(track.Locked);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SelectedNextHardTwo_OnlyEarlierClearIsSkippable(int target)
    {
        // HARD 1 只有 CLEAR，HARD 2 带选中光圈和 NEXT，HARD 3 的编号已变暗且台座上锁。
        var track = Read("StageNodes/hard2-z-mumu5558", 15, target);

        Assert.Equal(2, track.Selected);
        Assert.Equal(1, track.First);
        Assert.Equal(target >= 2, track.Locked);
        if (target == 1) AssertPassedAt(track, 409, 668);
        else Assert.Null(track.PassedTarget);
    }

    private static void AssertPassedAt(HardTrackObservation track, int x, int y)
    {
        var point = Assert.IsType<Roi>(track.PassedTarget);
        Assert.InRange(point.CenterX, x - 10, x + 10);
        Assert.InRange(point.CenterY, y - 12, y + 12);
    }

    private static HardTrackObservation Read(string fixture, int normalCount, int target)
    {
        var frame = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture + ".png")));
        if (frame.Height == 580)
        {
            // MuMu 素材只保留了从 y=400 起的轨道，按原坐标还原，不缩放。
            var pixels = TestImageFactory.CreateBgra(1920, 1080, 0);
            for (int row = 0; row < frame.Height; row++)
                Buffer.BlockCopy(frame.Bgra, row * frame.Width * 4, pixels, (row + 400) * 1920 * 4, frame.Width * 4);
            frame = new ScreenImage { Width = 1920, Height = 1080, Bgra = pixels };
        }

        using var numbers = new OnnxStageNumberRecognizer(TapToNextOcrSamples.SharedOcr);
        using var recognizer = new StageNodeRecognizer(new FakeAdbService([]), new TemplateMatcher(), new TestLog(),
            Path.Combine(AppContext.BaseDirectory, "resources/common/templates/stage/node_states"), numberRecognizer: numbers);
        var work = new HardStageEntry { NormalCount = normalCount, HardCount = 3 };
        return ((IHardStageTrackReader)recognizer).ReadHardTrack(frame, work, target, default);
    }
}
