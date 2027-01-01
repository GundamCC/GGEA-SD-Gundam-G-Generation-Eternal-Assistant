#if DEBUG
using System.IO;
using System.Text.Json;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Logging;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

public sealed class ProgressMonitorTests : IDisposable
{
    private const string Serial = "emulator-5556", Session = "test-session";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly CancellationTokenSource _owner = new();
    private readonly Clock _time = new();
    private readonly GgeaLogger _logger;
    private readonly AutomationDevice _device;
    private readonly ProgressMonitor _monitor;
    private byte[] _png = [];
    private int _captures;

    private sealed class Clock : TimeProvider
    {
        internal int Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    public ProgressMonitorTests()
    {
        _logger = new(_directory.FullName);
        _monitor = new(_time);
        _device = new(new AdbService("missing-adb.exe", new TestLog())
        {
            DeviceTextAsync = (_, _, _) => Task.FromResult(string.Empty),
            DeviceBytesAsync = (_, _, _) => { _captures++; return Task.FromResult(_png); }
        });
        _monitor.Begin(Serial, ["G", "ZZ"], _logger, _device);
    }

    private LocalControlPipe.Request Request(string action = "progress") =>
        new(action, Serial, Session: Session) { Pid = Environment.ProcessId, RunId = _monitor.RunId(Serial) };

    [Fact]
    public void MainContinuationRequiresExplicitDeviceAndFreshInstanceAndFreezesOneTarget()
    {
        var fresh = new ProgressMonitor();
        var work = new HardStageEntry { Id = 21, Work = "Reconguista in G", HasExpert = true };
        var request = Request("progressStartMain") with { RunId = null, MainWork = work.Work, IncludeExpert = true };
        Assert.Null(_monitor.TakeMainTarget(request, Session, Serial, Serial, [work]));
        Assert.Null(fresh.TakeMainTarget(request, Session, Serial, null, [work]));
        Assert.Null(fresh.TakeMainTarget(request, Session, Serial, "other", [work]));
        Assert.Null(fresh.TakeMainTarget(request, Session, Serial, Serial, [work, work]));
        foreach (var bad in new[] { request with { Pid = 0 }, request with { Session = "old" },
            request with { RunId = "old" }, request with { Serial = null }, request with { IncludeExpert = null },
            request with { MainWork = "other" }, request with { Action = "start" } })
            Assert.Null(fresh.TakeMainTarget(bad, Session, Serial, Serial, [work]));
        work.HasExpert = false;
        Assert.Null(fresh.TakeMainTarget(request, Session, Serial, Serial, [work]));
        work.HasExpert = true;
        var target = Assert.IsType<HardStageEntry>(fresh.TakeMainTarget(request, Session, Serial, Serial, [work]));
        Assert.True(target.IncludeExpert);
        Assert.False(work.IncludeExpert);
        Assert.Null(fresh.TakeMainTarget(request, Session, Serial, Serial, [work]));
    }

    private JsonElement Call(LocalControlPipe.Request request) =>
        JsonSerializer.SerializeToElement(_monitor.Handle(request, Session, Serial, _owner, "推图中"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public async Task ReadingOriginalFrameAndLatestStageNeverDrivesTheDevice(int width, int height)
    {
        _png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(width, height, 40), width, height);
        _monitor.Target("G", 0, 0);
        _monitor.Stage("stage-selected", "G / EXPERT 1");
        using (ProgressTrace.Listen(_monitor.Stage))
            await Task.Run(() => ProgressTrace.Stage("stage-confirmed"));
        _monitor.Stage("opening", "出击准备");
        await _device.ScreenshotAsync(Serial);
        await _device.KeyEventAsync(Serial, "4");
        var current = Request() with { IncludeFrame = true };
        var snapshot = Call(current);
        Assert.Equal("G / EXPERT 1", snapshot.GetProperty("stageLabel").GetString());
        Assert.Equal(1, snapshot.GetProperty("completedStages").GetInt32());
        Assert.Equal("opening", snapshot.GetProperty("phase").GetString());
        Assert.Equal("key", snapshot.GetProperty("inputs")[0].GetProperty("action").GetString());
        var frame = snapshot.GetProperty("frame");
        Assert.Equal(width, frame.GetProperty("width").GetInt32());
        Assert.Equal(height, frame.GetProperty("height").GetInt32());
        Assert.Equal(_png, frame.GetProperty("png").GetBytesFromBase64());
        Assert.Equal(JsonValueKind.Null, Call(Request()).GetProperty("frame").GetProperty("png").ValueKind);
        Assert.Equal(JsonValueKind.Null, Call(current with { AfterFrame = 1 }).GetProperty("frame").GetProperty("png").ValueKind);
        _time.Seconds = 61;
        Assert.True(Call(current).GetProperty("stale").GetBoolean());
        Assert.Equal(1, _captures);
        _monitor.End(false, false, "未进入战斗");
        Assert.Equal(_png, Call(current).GetProperty("frame").GetProperty("png").GetBytesFromBase64());
        Assert.Equal("failed", Call(current).GetProperty("state").GetString());
        _time.Seconds += 60;
        Assert.Equal(JsonValueKind.Null, Call(current).GetProperty("frame").GetProperty("png").ValueKind);
    }

    [Fact]
    public async Task OnlyMatchingRunCanPauseAndStopAndNoGateLeaksIntoNextRun()
    {
        var pause = Request("progressPause");
        foreach (var wrong in new[] { pause with { Session = null }, pause with { Serial = "other" },
                     pause with { Pid = -1 }, pause with { RunId = null }, pause with { Action = "progressStart" } })
            Assert.False(Call(wrong).GetProperty("ok").GetBoolean());
        Assert.Equal("running", _device.PauseGate.State);
        Assert.Equal("paused", Call(pause).GetProperty("state").GetString());
        Assert.Equal("running", Call(Request("progressResume")).GetProperty("state").GetString());
        Assert.Equal("paused", Call(pause).GetProperty("state").GetString());
        var waiting = _device.PauseGate.WaitForRunningAsync(_owner.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal("stopping", Call(Request("progressStop")).GetProperty("state").GetString());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        _monitor.End(false, true, "已中止");
        Assert.Equal("running", _device.PauseGate.State);
        Assert.Equal("canceled", Call(Request()).GetProperty("state").GetString());
        _monitor.Begin(Serial, ["ZZ"], _logger, _device);
        Assert.Equal("run_changed", Call(pause).GetProperty("error").GetString());
        Assert.Equal("run_changed", Call(pause with { Action = "progress", IncludeFrame = true }).GetProperty("error").GetString());
        Assert.Empty(Call(Request()).GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public void LogsHaveBoundedCursorsAndTerminalCountsBelongToThisRun()
    {
        for (int i = 0; i < 251; i++) _logger.Info(i.ToString());
        var status = Call(Request());
        Assert.True(status.GetProperty("gap").GetBoolean());
        Assert.Equal(250, status.GetProperty("entries").GetArrayLength());
        var after = status.GetProperty("next").GetInt64();
        Assert.False(Call(Request() with { After = after + 1 }).GetProperty("ok").GetBoolean());
        _monitor.Target("G", 0, 0);
        _monitor.Stage("stage-selected", "G / EXPERT 1");
        _monitor.Target("ZZ", 1, 4);
        _logger.Warn("one warning");
        _monitor.Counts(2, 7);
        _monitor.End(true, false, "完成");
        _logger.Info("other task");
        var done = Call(Request() with { After = after });
        Assert.Equal("completed", done.GetProperty("state").GetString());
        Assert.Equal("ZZ", done.GetProperty("target").GetString());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("stageLabel").ValueKind);
        Assert.Equal(7, done.GetProperty("completedStages").GetInt32());
        Assert.Equal("WARN", Assert.Single(done.GetProperty("entries").EnumerateArray()).GetProperty("level").GetString());
    }

    public void Dispose()
    {
        _monitor.End(false, true, "结束");
        _logger.Dispose();
        _owner.Dispose();
        _directory.Delete(recursive: true);
    }
}
#endif
