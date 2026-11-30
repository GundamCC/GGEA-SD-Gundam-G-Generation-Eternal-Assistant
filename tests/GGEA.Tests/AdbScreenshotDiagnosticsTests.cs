using GGEA.App.Device;

namespace GGEA.Tests;

/// <summary>验证截图结构诊断能够区分故障且不泄露未知输出内容。</summary>
public sealed class AdbScreenshotDiagnosticsTests
{
    [Theory]
    [InlineData("MemAvailable: 47892 kB", true)]
    [InlineData("MemAvailable: 204800 kB", false)]
    [InlineData("MemFree: 47892 kB", false)]
    [InlineData("MemAvailable: 47 MB", false)]
    public void ScreenshotMemoryWarningRequiresLowAvailableMemory(string sample, bool expected)
    {
        var warning = AdbService.LowMemoryWarning($"MemTotal: 6086724 kB\n{sample}\n");
        if (expected) Assert.Contains("46 MiB", warning);
        else Assert.Null(warning);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ScreenshotTimeoutReportsOnlyConfirmedLowMemory(bool probeResponds, bool pcLow)
    {
        var log = new TestLog();
        var adb = new AdbService("adb.exe", log, screenshotTimeoutMs: 25);
        adb.ReadHostMemory = () => (pcLow ? 512UL << 20 : 4UL << 30, 16UL << 30);
        adb.DeviceBytesAsync = async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        adb.DeviceTextAsync = (args, _, _) =>
        {
            if (args[^1] != "/proc/meminfo") return Task.FromResult("");
            Assert.Equal("test-device", args[1]);
            if (!probeResponds) throw new AdbException("设备无响应");
            return Task.FromResult("MemTotal: 6086724 kB\nMemAvailable: 47892 kB");
        };
        var capture = new GGEA.App.Automation.ScreenshotCapture(adb, log);
        var error = await Assert.ThrowsAsync<GGEA.App.Automation.ScreenshotCaptureException>(
            () => capture.CaptureAsync("test-device"));
        Assert.Contains("连续截图捕获失败", error.Message);
        Assert.Equal(pcLow, error.Message.Contains("PC 物理内存不足"));
        Assert.Equal(probeResponds, error.Message.Contains("46 MiB"));
        Assert.Equal(probeResponds, log.Entries.Any(e => e.Level == "WARN" && e.Message.Contains("46 MiB")));
    }

    /// <summary>完整签名保持原样；后四字节损坏不能再误判为 PNG。</summary>
    [Fact]
    public void Signature_RequiresAllEightBytes()
    {
        AdbService.ValidateScreenshot([137, 80, 78, 71, 13, 10, 26, 10]);
        Assert.Throws<AdbException>(() => AdbService.ValidateScreenshot([137, 80, 78, 71, 0, 0, 0, 0]));
    }

    /// <summary>典型异常输出产生可区分的诊断，而不是统一的长度错误。</summary>
    [Theory]
    [InlineData("", "空输出")]
    [InlineData("0102", "输出不足")]
    [InlineData("010289504E470D0A1A0A", "PNG 前存在额外输出")]
    [InlineData("89504E470D0D0A1A0D0A", "疑似发生换行转换")]
    [InlineData("0000000000000000", "未知格式")]
    public void InvalidOutput_IsClassified(string hex, string expected)
    {
        var error = Assert.Throws<AdbException>(() => AdbService.ValidateScreenshot(Convert.FromHexString(hex)));
        Assert.Contains(expected, error.Message);
    }

    /// <summary>诊断扫描有界，且不会把未知文本当作日志内容回传。</summary>
    [Fact]
    public void UnknownOutput_IsNotDisclosedAndScanIsBounded()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("private-output-example" + new string('x', 5000));
        bytes = [.. bytes, 137, 80, 78, 71, 13, 10, 26, 10];
        var error = Assert.Throws<AdbException>(() => AdbService.ValidateScreenshot(bytes));
        Assert.DoesNotContain("private-output-example", error.Message);
        Assert.Contains("PNG偏移=-1", error.Message);
    }

    /// <summary>真实启动失败也必须保留所选目标和失败阶段，不依赖品牌名称。</summary>
    [Fact]
    public async Task StartFailure_ContainsScreenshotContext()
    {
        var service = new AdbService("ggea-missing-adb-for-test.exe", new TestLog());
        var error = await Assert.ThrowsAsync<AdbException>(() => service.ScreenshotAsync("emulator-5558"));
        Assert.Contains("serial=emulator-5558", error.Message);
        Assert.Contains("stage=执行命令", error.Message);
        Assert.Contains("command=exec-out screencap -p", error.Message);
        Assert.Contains("elapsedMs=", error.Message);
    }
}
