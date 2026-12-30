using System.IO;
using System.IO.Compression;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>材料与选关故障共用一个本地诊断包。保留标准空间原帧，其余尺寸经生产归一化入口回放。</summary>
internal static class RequestDiagnosticReplay
{
    internal static byte[]? Frame(string entry, int width, int height)
        => Read("GGEA_TEST_REQUEST_MATERIAL_SORTIE_ZIP", entry, width, height);

    internal static byte[]? SkipFrame(string entry, int width, int height)
        => Read("GGEA_TEST_REQUEST_SKIP_ZIP", entry, width, height);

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
