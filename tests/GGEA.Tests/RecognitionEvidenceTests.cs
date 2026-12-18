using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>不同流程并发保存时共享目录轮转，不能重置槽位覆盖刚保存的证据。</summary>
public class RecognitionEvidenceTests
{
    [Fact]
    public async Task MultipleInstances_ShareSlotsAndRateLimit()
    {
        using var temp = new TempDirectory();
        var png = ImageCodec.EncodePng(TestImageFactory.CreateBgra(16, 16, 20), 16, 16);
        var screen = ImageCodec.DecodePng(png);
        var first = new RecognitionEvidence(temp.Path, new TestLog());
        var second = new RecognitionEvidence(Path.Combine(temp.Path, "."), new TestLog());
        await Task.WhenAll(first.SaveAsync("home", "serial", png, screen),
            second.SaveAsync("logo", "serial", png, screen));
        Assert.Equal(2, Directory.GetFiles(temp.Path, "*.zip").Length);
        await second.SaveAsync("home", "serial", png, screen);
        Assert.Equal(2, Directory.GetFiles(temp.Path, "*.zip").Length);
        for (var i = 0; i < 4; i++)
            await new RecognitionEvidence(temp.Path, new TestLog()).SaveAsync("next" + i, "serial", png, screen);
        var paths = Directory.GetFiles(temp.Path, "*.zip");
        Assert.Equal(5, paths.Length);
        var kinds = paths.Select(path =>
        {
            using var zip = ZipFile.OpenRead(path);
            using var stream = zip.GetEntry("diagnostic.json")!.Open();
            using var json = JsonDocument.Parse(stream);
            Assert.Equal(System.Reflection.Assembly.GetEntryAssembly()!.GetName().Version!.ToString(),
                json.RootElement.GetProperty("version").GetString());
            Assert.NotEqual(typeof(RecognitionEvidence).Assembly.GetName().Version!.ToString(),
                json.RootElement.GetProperty("version").GetString());
            return json.RootElement.GetProperty("kind").GetString();
        }).ToArray();
        foreach (var i in Enumerable.Range(0, 4)) Assert.Contains("next" + i, kinds);
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
    }

    [Fact]
    public async Task Recovery_UpdatesOnePacketWithoutReplacingFirstFailureOrUsingLaterFrames()
    {
        using var temp = new TempDirectory();
        const string serial = "private-device-id";
        var sink = new RecognitionEvidence(temp.Path, new TestLog());
        var before = Frame(10);
        var after = Frame(20);
        var failure = Frame(30);
        var recovery = Frame(40);
        var final = Frame(50);
        await using (sink.BeginTask(serial, "Daily"))
        {
            RecognitionEvidence.Observe(serial, before);
            RecognitionEvidence.Tap(serial, 11, 22);
            RecognitionEvidence.Observe(serial, after);
            RecognitionEvidence.Observe(serial, failure);
            await new RecognitionEvidence(temp.Path, new TestLog())
                .SaveAsync("unit", serial, failure, ImageCodec.DecodePng(failure));
            using (var initial = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(temp.Path, "*.zip"))))
                Assert.Equal(failure, Read(initial, "frame.png"));
            RecognitionEvidence.BeginRecovery(serial);
            RecognitionEvidence.Observe(serial, recovery);
            await sink.SaveContextAsync("home", serial, ImageCodec.DecodePng(recovery), new { step = 1 },
                new RecognitionAttachment("selection.png", recovery));
            RecognitionEvidence.Input(serial, "back", 0, 0);
            RecognitionEvidence.Input(serial, "sensitive-parameter", 0, 0);
            RecognitionEvidence.Observe(serial, final);
            RecognitionEvidence.EndRecovery(serial, true);
            RecognitionEvidence.Observe(serial, Frame(60));
        }

        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(temp.Path, "*.zip")));
        Assert.Equal(failure, Read(zip, "frame.png"));
        Assert.Equal(failure, Read(zip, "first-failure.png"));
        Assert.Equal(before, Read(zip, "before-click.png"));
        Assert.Equal(after, Read(zip, "after-click.png"));
        Assert.Equal(recovery, Read(zip, "recovery.png"));
        Assert.Equal(recovery, Read(zip, "followup-1/selection.png"));
        Assert.Equal(final, Read(zip, "final.png"));
        using var first = JsonDocument.Parse(Read(zip, "diagnostic.json"));
        Assert.Equal("unit", first.RootElement.GetProperty("kind").GetString());
        using var next = JsonDocument.Parse(Read(zip, "followup-1/diagnostic.json"));
        Assert.Equal(1, next.RootElement.GetProperty("context").GetProperty("step").GetInt32());
        using var actions = JsonDocument.Parse(Read(zip, "actions.json"));
        Assert.Equal("tap", actions.RootElement[0].GetProperty("Event").GetString());
        Assert.Equal(11, actions.RootElement[0].GetProperty("X").GetInt32());
        Assert.DoesNotContain(serial, actions.RootElement.GetRawText());
        Assert.DoesNotContain("sensitive-parameter", actions.RootElement.GetRawText());
        var log = Encoding.UTF8.GetString(Read(zip, "task.log"));
        Assert.Contains("recovery.success", log);
        Assert.Contains("back", log);
        Assert.DoesNotContain(serial, log);
        Assert.DoesNotContain("sensitive-parameter", log);
        Assert.DoesNotContain(temp.Path, log);
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
    }

    [Fact]
    public async Task Recovery_UsesOnlyActualFramesOfCurrentTaskAndDevice()
    {
        using var temp = new TempDirectory();
        var sink = new RecognitionEvidence(temp.Path, new TestLog());
        var failure = Frame(10);
        var other = Frame(20);
        await using (sink.BeginTask("one", "Daily"))
        {
            RecognitionEvidence.Observe("one", failure);
            await using (sink.BeginTask("one", "Nested"))
            {
                RecognitionEvidence.Observe("one", other);
                RecognitionEvidence.Tap("one", 10, 10);
            }
            RecognitionEvidence.Observe("two", other);
            RecognitionEvidence.Tap("two", 10, 10);
            RecognitionEvidence.BeginRecovery("one");
        }
        await using (sink.BeginTask("one", "NoFrame"))
        {
            RecognitionEvidence.BeginRecovery("one");
            RecognitionEvidence.EndRecovery("one", false);
        }
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(temp.Path, "*.zip")));
        Assert.Equal(failure, Read(zip, "frame.png"));
        Assert.Null(zip.GetEntry("before-click.png"));
        Assert.Null(zip.GetEntry("after-click.png"));
        Assert.Null(zip.GetEntry("recovery.png"));
        Assert.Contains("recovery.interrupted", Encoding.UTF8.GetString(Read(zip, "task.log")));
    }

    [Fact]
    public async Task FirstDiagnosticDuringRecovery_RetainsOriginalFrameAndBoundsTimeline()
    {
        using var temp = new TempDirectory();
        var sink = new RecognitionEvidence(temp.Path, new TestLog());
        var failure = Frame(10);
        var other = Frame(20);
        await using (sink.BeginTask("one", "Daily"))
        {
            for (var i = 0; i < 40; i++) RecognitionEvidence.Tap("one", i, i);
            RecognitionEvidence.Observe("one", failure);
            RecognitionEvidence.BeginRecovery("one");
            RecognitionEvidence.Observe("one", other);
            for (var i = 0; i < 5; i++)
                await sink.SaveAsync("extra" + i, "one", other, ImageCodec.DecodePng(other));
            RecognitionEvidence.EndRecovery("one", false);
        }
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(temp.Path, "*.zip")));
        Assert.Equal(failure, Read(zip, "frame.png"));
        Assert.Equal(failure, Read(zip, "first-failure.png"));
        Assert.Equal(other, Read(zip, "followup-1/frame.png"));
        Assert.Equal(other, Read(zip, "followup-4/frame.png"));
        Assert.Null(zip.GetEntry("followup-5/frame.png"));
        using var actions = JsonDocument.Parse(Read(zip, "actions.json"));
        Assert.Equal(32, actions.RootElement.GetArrayLength());
        Assert.Equal("recovery.failed", actions.RootElement[31].GetProperty("Event").GetString());
    }

    [Fact]
    public async Task ThrottledDiagnostic_DoesNotCreateAnExtraRecoveryPacket()
    {
        using var temp = new TempDirectory();
        var sink = new RecognitionEvidence(temp.Path, new TestLog());
        var png = Frame(10);
        var screen = ImageCodec.DecodePng(png);
        for (var i = 0; i < 2; i++)
        {
            await using var scope = sink.BeginTask("one", "Daily");
            RecognitionEvidence.Observe("one", png);
            await sink.SaveAsync("home", "one", png, screen);
            RecognitionEvidence.BeginRecovery("one");
            RecognitionEvidence.EndRecovery("one", i == 0);
        }
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(temp.Path, "*.zip")));
        Assert.Contains("recovery.success", Encoding.UTF8.GetString(Read(zip, "task.log")));
    }

    [Fact]
    public async Task LateRecovery_DoesNotOverwriteReusedSlot()
    {
        using var temp = new TempDirectory();
        var sink = new RecognitionEvidence(temp.Path, new TestLog());
        var png = Frame(10);
        var screen = ImageCodec.DecodePng(png);
        await using (sink.BeginTask("one", "Daily"))
        {
            await sink.SaveAsync("expired", "one", png, screen);
            RecognitionEvidence.BeginRecovery("one");
            for (var i = 0; i < 5; i++)
                await sink.SaveAsync("other" + i, "two", png, screen);
            RecognitionEvidence.EndRecovery("one", false);
        }
        var paths = Directory.GetFiles(temp.Path, "*.zip");
        Assert.Equal(5, paths.Length);
        foreach (var path in paths)
        {
            using var zip = ZipFile.OpenRead(path);
            using var metadata = JsonDocument.Parse(Read(zip, "diagnostic.json"));
            Assert.StartsWith("other", metadata.RootElement.GetProperty("kind").GetString());
            Assert.Null(zip.GetEntry("actions.json"));
        }
    }

    private static byte[] Frame(byte value) => ImageCodec.EncodePng(TestImageFactory.CreateBgra(16, 16, value), 16, 16);

    private static byte[] Read(ZipArchive zip, string name)
    {
        using var input = Assert.IsType<ZipArchiveEntry>(zip.GetEntry(name)).Open();
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>只清理本用例创建的唯一临时目录。</summary>
    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ggea-evidence-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
