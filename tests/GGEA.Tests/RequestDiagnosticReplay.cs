using System.IO;
using System.IO.Compression;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>从本地委托诊断包读取标准空间原帧，其余尺寸经生产归一化入口回放。</summary>
internal static class RequestDiagnosticReplay
{
    internal static byte[]? Frame(string entry, int width, int height)
        => Read("GGEA_TEST_REQUEST_MATERIAL_SORTIE_ZIP", entry, width, height);

    internal static byte[]? SkipFrame(string entry, int width, int height)
        => Read("GGEA_TEST_REQUEST_SKIP_ZIP", entry, width, height);

    internal static byte[]? DialogueFrame(string entry, int width)
        => Read("GGEA_TEST_REQUEST_DIALOGUE_ZIP", entry, width, width * 9 / 16);

    internal static byte[]? MultiPrototypeFrame(string entry, int width, int height)
        => Read("GGEA_TEST_MULTI_PROTOTYPE_ZIP", entry, width, height);

    // 脱敏的已勾选单机警告中复制首卡，验证锁标不能盖过第二张卡片。此对照无需外部诊断包。
    internal static byte[] CheckedMultiPrototype(int width, int height)
    {
        var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Develop/locked_on.png"));
        var mixed = ImageCodec.DecodePng(png);
        for (int y = 215; y < 375; y++)
            Array.Copy(mixed.Bgra, (1920 * y + 52) * 4, mixed.Bgra, (1920 * y + 232) * 4, 160 * 4);
        return ResolutionReplay.Png(ImageCodec.EncodePng(mixed.Bgra, 1920, 1080), width, height);
    }

    private static byte[]? Read(string variable, string entry, int width, int height)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path)) return null;
        using var zip = ZipFile.OpenRead(path);
        using var stream = (zip.GetEntry(entry) ?? throw new InvalidDataException(entry)).Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var png = bytes.ToArray();
        return width == GameResolution.BaseWidth && height == GameResolution.BaseHeight
            ? png : ResolutionReplay.Png(png, width, height);
    }
}
