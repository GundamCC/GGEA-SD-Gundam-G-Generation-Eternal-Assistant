using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class PlayerProfileRecognizerTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void ProfileRequiresBothCompleteLabelsOnAnUnobscuredBadge(int width, int height)
    {
        using var ocr = new OnnxTextRecognizer();
        var other = HomeRecoveryReplay.Frame("after-click.png", width, height) ??
            ResolutionReplay.Png(TestImageFactory.CreateStageMenuPng(219), width, height);
        Assert.False(PlayerProfileRecognizer.IsVisible(ImageCodec.DecodePng(other), ocr, default));

        var png = HomeRecoveryReplay.Frame("frame.png", width, height);
        if (png is null) return;
        var frame = ImageCodec.DecodePng(png);
        Assert.True(PlayerProfileRecognizer.IsVisible(frame, ocr, default));

        // RANK 仍在，仅资料说明行的结尾被遮住，不能凭前几个单词认定为资料页。
        for (int y = 205; y < 218; y++)
            Array.Clear(frame.Bgra, (y * frame.Width + 1300) * 4, 33 * 4);
        Assert.False(PlayerProfileRecognizer.IsVisible(frame, ocr, default));

        // 保留清晰的说明行，单独压暗 RANK 模拟遮罩，再完全遮住。
        frame = ImageCodec.DecodePng(png);
        for (int y = 114; y < 150; y++)
        for (int x = 1218; x < 1309; x++)
        for (int c = 0; c < 3; c++)
            frame.Bgra[(y * frame.Width + x) * 4 + c] = (byte)(frame.Bgra[(y * frame.Width + x) * 4 + c] * 4 / 5);
        Assert.False(PlayerProfileRecognizer.IsVisible(frame, ocr, default));
        for (int y = 114; y < 150; y++)
            Array.Clear(frame.Bgra, (y * frame.Width + 1218) * 4, 91 * 4);
        Assert.False(PlayerProfileRecognizer.IsVisible(frame, ocr, default));
    }
}
