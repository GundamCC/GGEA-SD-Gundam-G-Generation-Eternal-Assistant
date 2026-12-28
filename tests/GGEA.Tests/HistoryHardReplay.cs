using System.IO;
using System.IO.Compression;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>仅在本机回放历史 HARD 诊断包。标准尺寸保留原帧，其余尺寸走设备归一化。</summary>
internal static class HistoryHardReplay
{
    internal static byte[]? Frame(string entry, int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_HISTORY_HARD_ZIP");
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
