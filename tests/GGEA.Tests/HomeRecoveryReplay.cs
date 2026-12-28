using System.IO;
using System.IO.Compression;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>只在本机读取回主页诊断包。标准分辨率保留原帧，其余尺寸经设备归一化入口回放。</summary>
internal static class HomeRecoveryReplay
{
    internal static byte[]? Frame(string entry, int width, int height)
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_HOME_RECOVERY_ZIP");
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
