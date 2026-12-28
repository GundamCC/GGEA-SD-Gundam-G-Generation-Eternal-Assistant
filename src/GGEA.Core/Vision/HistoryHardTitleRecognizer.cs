namespace GGEA.App.Vision;

/// <summary>只读历史关卡右侧详情栏的 HARD-n 后缀，不依赖关名长度和左侧光圈。</summary>
internal static class HistoryHardTitleRecognizer
{
    private static readonly Roi Title = new(1170, 97, 560, 74);

    internal static int? Read(ScreenImage screen, OnnxTextRecognizer ocr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (screen.Width != GameResolution.BaseWidth || screen.Height != GameResolution.BaseHeight) return null;
        return OnnxStageTitleRecognizer.ReadTitle(screen, Title, ocr, ct, eventSuffix: true)?.HardIndex;
    }
}
