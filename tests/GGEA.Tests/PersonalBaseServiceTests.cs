using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Tasks;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.Tests;

/// <summary>
/// 收获战舰服务测试：可回收、出航中（暗灰）、超时三种状态。
/// </summary>
public class PersonalBaseServiceTests
{
    /// <summary>真实失败证据裁剪在统一底部区域匹配共享完整 OK 模板，保留原阈值。</summary>
    [Fact]
    public void RewardOk_RealEvidence_MatchesWithExistingConfiguration()
    {
        var crop = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures/Base/reward_ok.png")));
        var template = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "resources/common/templates/dialog/button_ok.png")));
        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);
        for (var y = 0; y < crop.Height; y++)
            Buffer.BlockCopy(crop.Bgra, y * crop.Width * 4, screen, ((905 + y) * 1920 + 770) * 4, crop.Width * 4);
        var matcher = new TemplateMatcher();
        var found = matcher.Match(screen, 1920, 1080, template.Bgra, template.Width, template.Height,
            0.85, RecognitionRegions.Resolve(RecognitionRegion.BottomButtons, 1920, 1080));
        Assert.NotNull(found);
        Assert.InRange(found.CenterX, 900, 1020);
        Assert.InRange(found.CenterY, 950, 1030);
    }

    /// <summary>随包区域必须容纳两种完整回收按钮，防止换素材后静默漏检。</summary>
    [Fact]
    public void RecycleTemplates_FitShippedSearchRegion()
    {
        var root = AppContext.BaseDirectory;
        var roi = ShippedBaseLayout().Find("claimAll")!.Roi;
        foreach (var name in new[] { "button_recycle_all.png", "button_recycle_all_disabled.png" })
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(Path.Combine(root, "resources/zh-CN/templates/base/battleship_cruise", name)));
            Assert.True(image.Width <= roi.Width && image.Height <= roi.Height);
        }
    }

    private static UiLayout ShippedBaseLayout() => System.Text.Json.JsonSerializer.Deserialize<UiLayout>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "resources/common/ui_layout/personal_base.json")))!;

    private static string BaseFixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures/Base", name + ".png");

    private static byte[] BaseFrame(params (string Path, int X, int Y)[] parts) =>
        BaseFrame(TestImageFactory.CreateBgra(1920, 1080, 20), parts);

    private static byte[] BaseFrame(byte[] pixels, params (string Path, int X, int Y)[] parts)
    {
        foreach (var (path, x, y) in parts)
        {
            var image = ImageCodec.DecodePng(File.ReadAllBytes(path));
            for (var row = 0; row < image.Height; row++)
                Buffer.BlockCopy(image.Bgra, row * image.Width * 4, pixels,
                    ((y + row) * 1920 + x) * 4, image.Width * 4);
        }
        return ImageCodec.EncodePng(pixels, 1920, 1080);
    }

    // 专项诊断必须来自超时前最后一次实际观察，不能用点击前画面或事后补截替代。
    private static void AssertHarvestEvidence(TempDirectory temp, byte[] expectedPng, bool recycleClicked,
        bool awaitingOkDisappear, bool reentered = false)
    {
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(temp.Path, "*.zip")));
        using var metadata = zip.GetEntry("diagnostic.json")!.Open();
        using var json = JsonDocument.Parse(metadata);
        Assert.Equal("battleship-harvest", json.RootElement.GetProperty("kind").GetString());
        var context = json.RootElement.GetProperty("context");
        Assert.Equal(recycleClicked, context.GetProperty("recycleClicked").GetBoolean());
        Assert.Equal(awaitingOkDisappear, context.GetProperty("awaitingOkDisappear").GetBoolean());
        Assert.Equal(reentered, context.GetProperty("reentered").GetBoolean());
        Assert.True(context.GetProperty("observations").GetInt32() > 0);
        Assert.False(string.IsNullOrWhiteSpace(context.GetProperty("lastObservation").GetString()));
        using var frame = zip.GetEntry("frame.png")!.Open();
        using var bytes = new MemoryStream();
        frame.CopyTo(bytes);
        var expected = ImageCodec.DecodePng(expectedPng);
        var actual = ImageCodec.DecodePng(bytes.ToArray());
        Assert.True(expected.Bgra.AsSpan().SequenceEqual(actual.Bgra));
    }

    /// <summary>只凭回收后的灰色按钮不能确认到账。退出巡航、重新定位战舰后，才可核对是否还有可收内容。</summary>
    [Theory]
    [InlineData("disabled")]
    [InlineData("disabled", 1280)]
    [InlineData("enabled")]
    [InlineData("no-reopened-title")]
    [InlineData("no-reopened-button")]
    [InlineData("no-back")]
    [InlineData("gray-only")]
    [InlineData("no-map")]
    [InlineData("no-entry")]
    [InlineData("reward")]
    [InlineData("reward", 1280)]
    [InlineData("blank-after-ok")]
    [InlineData("cancel")]
    public async Task HarvestBattleshipAsync_ReceiptVerificationNeverSubmitsTwice(string scene, int deviceWidth = 1920)
    {
        using var temp = new TempDirectory();
        using var stop = new CancellationTokenSource();
        var config = new AppConfig();
        var header = (BaseFixture("cruise_header"), 0, 0);
        var baseHeader = (BaseFixture("base_header"), 0, 0);
        var ship = ConfigService.ResolvePath(config.BattleshipTemplate);
        var enabled = (Path: ConfigService.ResolvePath(config.RecycleAllTemplate), 1500, 810);
        var disabled = (Path: ConfigService.ResolvePath(config.RecycleAllDisabledTemplate), 1500, 810);
        // 按反馈设备的实际分辨率经历一次缩放，再用业务层收到的归一化画面回放。
        byte[] Frame(params (string Path, int X, int Y)[] parts) =>
            TestImageFactory.ThroughResolution(BaseFrame(parts), deviceWidth);
        var map = Frame(baseHeader, (ship, 410, 300));
        var ready = Frame(header, enabled);
        var sailing = Frame(header, disabled);
        var gray = Frame(disabled);
        var submitted = scene switch
        {
            "no-back" => Frame((ConfigService.ResolvePath("resources/templates/base/battleship_cruise/title_cruise.png"), 216, 17), disabled),
            "gray-only" => gray,
            "reward" or "blank-after-ok" => Frame(header, disabled, (BaseFixture("reward_ok"), 770, 905)),
            _ => sailing
        };
        var relocated = (ship, 615, 428);
        var secondMap = scene switch
        {
            "no-map" => Frame(relocated),
            "no-entry" => Frame(baseHeader),
            _ => Frame(baseHeader, relocated)
        };
        var titleOnly = Frame(header);
        var blank = Frame();
        var adb = new FakeAdbService(map);
        int initialFrames = 0, receiptFrames = 0, entries = 0, reopenedFrames = 0;
        adb.ScreenshotProvider = () => adb.Taps.Count switch
        {
            1 => map,
            2 when initialFrames++ == 0 => ready,
            // 回收响应先把按钮置灰。OK 只出现一帧，此时仍有灰色按钮和返回箭头。
            3 when scene == "reward" => ++receiptFrames == 2 ? submitted : sailing,
            3 => submitted,
            4 when scene == "reward" => sailing,
            4 when scene == "blank-after-ok" => blank,
            4 when scene is "no-map" or "no-entry" => secondMap,
            // 返回后只有地图首帧出现战舰，且位置已经改变。不能复用第一次打开的坐标。
            4 when entries++ == 0 => secondMap,
            5 when scene == "enabled" => ready,
            5 when scene == "no-reopened-button" => titleOnly,
            // 详情页标题只可见一帧，下一帧才出现灰色按钮。没看到标题则不能沿用返回前的页面身份。
            5 when scene == "disabled" && reopenedFrames++ == 0 => titleOnly,
            5 => gray,
            _ => throw new InvalidOperationException("战舰复核出现非预期点击或遗漏单帧入口。")
        };
        if (scene == "cancel")
            adb.BeforeScreenshotAsync = (_, token) =>
            {
                if (adb.Taps.Count == 3) stop.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            };
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(adb, matcher, log);
        var service = new PersonalBaseService(automation, new BattleshipLocator(adb, matcher, log), log)
        {
            HarvestEvidence = new RecognitionEvidence(temp.Path, log)
        };
        var harvest = service.HarvestBattleshipAsync("serial", CreateMainLayout(), ShippedBaseLayout(),
            ship, null, enabled.Path, disabled.Path, ConfigService.ResolvePath(config.HarvestOkTemplate),
            maxDrags: 0, stepDelayMs: 0, networkSettleDelayMs: 0, waitTimeoutMs: 1800, ct: stop.Token, pollIntervalMs: 40);
        if (scene == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harvest);
            Assert.Equal(3, adb.Taps.Count);
            Assert.Empty(Directory.GetFiles(temp.Path, "*.zip"));
            return;
        }
        var result = await harvest;
        Assert.Empty(adb.Swipes);
        Assert.Equal((184, 977), adb.Taps[0]);
        Assert.Equal((495, 323), adb.Taps[1]);
        Assert.InRange(adb.Taps[2].X, 1660, 1690);
        Assert.InRange(adb.Taps[2].Y, 850, 890);
        if (scene == "reward")
        {
            Assert.True(result.Success);
            Assert.Equal(2, receiptFrames);
            Assert.Equal(4, adb.Taps.Count);
            Assert.InRange(adb.Taps[3].X, 900, 1020);
            Assert.InRange(adb.Taps[3].Y, 950, 1030);
            return;
        }
        if (scene == "blank-after-ok")
        {
            Assert.Equal(BattleshipHarvestStatus.Timeout, result.Status);
            Assert.Equal(4, adb.Taps.Count);
            AssertHarvestEvidence(temp, blank, recycleClicked: true, awaitingOkDisappear: true, reentered: false);
            return;
        }
        var reopened = scene is "disabled" or "enabled" or "no-reopened-title" or "no-reopened-button";
        var returned = reopened || scene is "no-map" or "no-entry";
        Assert.Equal(reopened ? 5 : returned ? 4 : 3, adb.Taps.Count);
        if (returned)
        {
            Assert.InRange(adb.Taps[3].X, 60, 170);
            Assert.InRange(adb.Taps[3].Y, 14, 89);
        }
        if (reopened) Assert.Equal((700, 451), adb.Taps[4]);
        Assert.False(result.Success);
        Assert.Equal(scene == "disabled", result.Completed);
        Assert.Equal(scene == "disabled" ? BattleshipHarvestStatus.NotReady : BattleshipHarvestStatus.Timeout, result.Status);
        if (result.Completed) Assert.Contains("未确认奖励到账", result.Message);
        if (!result.Completed)
        {
            var last = scene switch
            {
                "enabled" => ready,
                "no-reopened-title" => gray,
                "no-reopened-button" => titleOnly,
                "no-map" or "no-entry" => secondMap,
                _ => submitted
            };
            AssertHarvestEvidence(temp, last, recycleClicked: true, awaitingOkDisappear: false, reentered: reopened);
        }
    }

    [Theory]
    [InlineData(true, false, 1280)]
    [InlineData(true, false, 1600)]
    [InlineData(true, false, 1920)]
    [InlineData(true, false, 2560)]
    [InlineData(false, false, 1920)]
    [InlineData(false, true, 1920)]
    public async Task RequestsAfterHarvest_ConfirmsMapBeforeOneEastwardPan(bool inCruise, bool alreadyVisible, int deviceWidth)
    {
        var header = (BaseFixture("base_header"), 0, 0);
        var cruise = TestImageFactory.ThroughResolution(BaseFrame((BaseFixture("cruise_header"), 0, 0)), deviceWidth);
        var map = TestImageFactory.ThroughResolution(BaseFrame(header), deviceWidth);
        var target = TestImageFactory.ThroughResolution(
            BaseFrame(header, (BaseFixture("character_requests_and_training"), 800, 200)), deviceWidth);
        var adb = new FakeAdbService(cruise);
        int postDragFrames = 0;
        adb.ScreenshotProvider = () =>
        {
            if (inCruise && adb.Taps.Count == 0) return cruise;
            if (adb.Swipes.Count > 0 && !alreadyVisible && postDragFrames++ < 2) return map;
            return alreadyVisible || adb.Swipes.Count > 0 ? target : map;
        };
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        var service = new PersonalBaseService(new AutomationService(adb, matcher, log),
            new BattleshipLocator(adb, matcher, log), log);
        await service.OpenRequestsAsync("serial", CreateMainLayout(), default, fromHarvest: true);
        Assert.Equal(inCruise ? 2 : 1, adb.Taps.Count);
        if (inCruise) Assert.InRange(adb.Taps[0].X, 60, 170);
        if (alreadyVisible) Assert.Empty(adb.Swipes);
        else Assert.Equal((1460, 540, 460, 540, 700), Assert.Single(adb.Swipes));
        Assert.InRange(adb.Taps[^1].X, 986, 996);
        Assert.InRange(adb.Taps[^1].Y, 231, 241);
    }

    // 只替换 ADB 传输。模拟精确拖动被拒、已部分生效、重启复用相同端口以及回执丢失。
    [Theory]
    [InlineData("stationary", 0)]
    [InlineData("stationary", 2)]
    [InlineData("arrived", 0)]
    [InlineData("reboot", 0)]
    [InlineData("lost", 0)]
    public async Task RejectedBasePan_OnlySwipesOnSameUnmovedMap(string scenario, int display)
    {
        const string serial = "emulator-5556";
        const string rejected = "java.lang.IllegalStateException: touch injection rejected";
        var boot = Guid.NewGuid();
        var map = BaseFrame((BaseFixture("base_header"), 0, 0),
            (ConfigService.ResolvePath(new AppConfig().BattleshipTemplate), 410, 300));
        var target = BaseFrame((BaseFixture("character_requests_and_training"), 800, 200));
        var log = new TestLog();
        int precise = 0, swipe = 0, tap = 0, seen = 0, verified = 0;
        var transport = new AdbService("missing-adb.exe", log)
        {
            DeviceTextAsync = (args, _, _) =>
            {
                Assert.Equal(serial, args[1]);
                var command = args[^1];
                if (command == "/proc/sys/kernel/random/boot_id")
                {
                    if (precise > 0) verified++;
                    return Task.FromResult(boot.ToString());
                }
                if (command == "activities")
                    return Task.FromResult($"Display #{display} (activities from top to bottom):\n topResumedActivity=ActivityRecord{{a u0 com.bandainamcoent.gget_WW/.Main t1}}");
                if (command == "display") return Task.FromResult($"mBaseDisplayInfo=DisplayInfo{{displayId {display}, uniqueId \"local:123\"}}");
                if (command.StartsWith("CLASSPATH="))
                {
                    precise++;
                    if (scenario == "reboot") boot = Guid.NewGuid();
                    if (scenario == "lost") return Task.FromResult("");
                    if (display > 0) return Task.FromResult(rejected);
                    throw new AdbException($"ADB 执行失败（exit 1）: {rejected}\n at org.ggea.input.PreciseDrag.send");
                }
                if (args.Contains("input"))
                {
                    Assert.Equal(display > 0, args.Contains("-d"));
                    if (args.Contains("swipe"))
                    {
                        Assert.Equal("stationary", scenario);
                        Assert.True(verified >= 2);
                        Assert.Equal(new[] { "1460", "540", "460", "540", "700" }, args.TakeLast(5));
                        swipe++;
                    }
                    else
                    {
                        Assert.Contains("tap", args);
                        Assert.InRange(int.Parse(args[^2]), 986, 996);
                        tap++;
                    }
                }
                return Task.FromResult(command.EndsWith("echo READY") ? "READY" : "");
            },
            DeviceBytesAsync = (args, _, _) =>
            {
                Assert.Equal(serial, args[1]);
                Assert.Equal(display > 0, args.Contains("-d"));
                // 已经到达时，标题消失，入口仅出现一帧。迟到的入口前先返回一帧原地图。
                if (swipe > 0 || precise > 0 && scenario == "arrived")
                    return Task.FromResult(++seen == 2 ? target : map);
                return Task.FromResult(map);
            }
        };
        var adb = new AutomationDevice(transport);
        adb.BindOperation(serial, boot);
        var matcher = new TemplateMatcher();
        var service = new PersonalBaseService(new AutomationService(adb, matcher, log),
            new BattleshipLocator(adb, matcher, log), log);
        Task Open() => service.OpenRequestsAsync(serial, CreateMainLayout(), default, fromHarvest: true);
        if (scenario is "reboot" or "lost")
        {
            var error = await Assert.ThrowsAsync<AdbException>(Open);
            if (scenario == "reboot") Assert.Equal(ScreenshotFault.Terminal, error.Fault);
            else Assert.False(error.DragRejected);
            Assert.Equal(0, tap);
        }
        else
        {
            await Open();
            Assert.Equal(1, tap);
        }
        Assert.Equal(1, precise);
        Assert.Equal(scenario == "stationary" ? 1 : 0, swipe);
    }

    [Fact]
    public void RejectedBasePan_MotionMissingTitleOrBlankSceneForbidsSecondGesture()
    {
        var header = (BaseFixture("base_header"), 0, 0);
        var ship = ConfigService.ResolvePath(new AppConfig().BattleshipTemplate);
        var before = ImageCodec.DecodePng(BaseFrame(header, (ship, 410, 300)));
        var moved = ImageCodec.DecodePng(BaseFrame(header, (ship, 450, 300)));
        var noTitle = ImageCodec.DecodePng(BaseFrame((ship, 410, 300)));
        var blank = ImageCodec.DecodePng(BaseFrame(header));
        var locator = new BattleshipLocator(new FakeAdbService([]), new TemplateMatcher(), new TestLog());
        Assert.True(locator.SameBaseView(before, before, default));
        Assert.False(locator.SameBaseView(before, moved, default));
        Assert.False(locator.SameBaseView(before, noTitle, default));
        Assert.False(locator.SameBaseView(blank, blank, default));
    }

    // 返回后先保留一帧原列表。战舰仅在地图首帧或拖动结束后出现一次，后者不再显示地图标题。
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task HarvestAfterRequests_UsesFirstVisibleShipAndReturnsOnce(bool alreadyVisible, bool viaHome)
    {
        var config = new AppConfig();
        var cards = CharacterRequestPageTests.CreateList(locked: true, thirdRank: false, hasTitle: true);
        var list = BaseFrame(cards.Bgra, (ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14));
        var header = (BaseFixture("base_header"), 0, 0);
        var ship = (ConfigService.ResolvePath(config.BattleshipTemplate), 410, 300);
        var map = BaseFrame(header);
        var target = alreadyVisible ? BaseFrame(header, ship) : BaseFrame(ship);
        var sailing = BaseFrame((ConfigService.ResolvePath(config.RecycleAllDisabledTemplate), 1500, 810));
        var adb = new FakeAdbService(list);
        int returnedFrames = 0, postDragFrames = 0;
        bool shown = false;
        adb.ScreenshotProvider = () =>
        {
            if (adb.Taps.Count >= 2) return sailing;
            if (adb.Taps.Count == 0 || returnedFrames++ == 0) return list;
            if (returnedFrames == 2) Assert.Empty(adb.Swipes);
            if (!alreadyVisible && (adb.Swipes.Count == 0 || postDragFrames++ == 0)) return map;
            Assert.False(shown, "战舰首次出现后应使用当帧坐标点击。");
            shown = true;
            return target;
        };

        var result = await HarvestFromRequestsAsync(adb, config, default, viaHome);

        Assert.Equal(BattleshipHarvestStatus.NotReady, result.Status);
        Assert.True(shown);
        Assert.Equal(2, adb.Taps.Count);
        if (viaHome) Assert.Equal((184, 977), adb.Taps[0]);
        else
        {
            Assert.InRange(adb.Taps[0].X, 60, 170);
            Assert.InRange(adb.Taps[0].Y, 14, 89);
        }
        Assert.Equal((495, 323), adb.Taps[1]);
        if (alreadyVisible) Assert.Empty(adb.Swipes);
        else Assert.Equal((460, 540, 1460, 540, 700), Assert.Single(adb.Swipes));
    }

    // 详情与列表共享标题和返回箭头，没有角色卡证据时不能执行列表返回。
    [Fact]
    public async Task HarvestAfterRequests_TitleAndBackWithoutList_CancelsWithoutInput()
    {
        var detail = BaseFrame(
            (ConfigService.ResolvePath("resources/templates/base/character_requests/title_character_requests.png"), 216, 17),
            (ConfigService.ResolvePath("resources/templates/common/back.png"), 40, 14));
        using var stop = new CancellationTokenSource();
        var adb = new FakeAdbService(detail);
        adb.BeforeScreenshotAsync = (count, token) =>
        {
            if (count == 3) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HarvestFromRequestsAsync(adb, new AppConfig(), stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.Empty(adb.Taps);
        Assert.Empty(adb.Swipes);
    }

    private static async Task<BattleshipHarvestResult> HarvestFromRequestsAsync(
        FakeAdbService adb, AppConfig config, CancellationToken ct, bool viaHome = false)
    {
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(adb, matcher, log);
        var service = new PersonalBaseService(automation, new BattleshipLocator(adb, matcher, log), log);
        return await service.HarvestBattleshipAsync("serial", CreateMainLayout(), ShippedBaseLayout(),
            ConfigService.ResolvePath(config.BattleshipTemplate), null,
            ConfigService.ResolvePath(config.RecycleAllTemplate), ConfigService.ResolvePath(config.RecycleAllDisabledTemplate),
            ConfigService.ResolvePath(config.HarvestOkTemplate), stepDelayMs: 0, networkSettleDelayMs: 0,
            waitTimeoutMs: 3000, ct: ct, pollIntervalMs: 50, fromRequests: !viaHome, preferWest: viaHome);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task RequestsViaMission_EntersExistingListOrRecoversFromHomeOnce(bool missionReady, bool reachedList)
    {
        var cards = CharacterRequestPageTests.CreateList(locked: false, thirdRank: false, hasTitle: true);
        for (var y = 604; y < 677; y++) Array.Clear(cards.Bgra, y * 1920 * 4, 1920 * 4);
        var done = ImageCodec.EncodePng(cards.Bgra, 1920, 1080);
        var entry = BaseFrame((BaseFixture("character_requests_and_training"), 800, 200));
        var adb = new FakeAdbService(done);
        adb.ScreenshotProvider = () => reachedList || adb.Taps.Count == 2 ? done : entry;
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        using var automation = new AutomationService(adb, matcher, log);
        var service = new PersonalBaseService(automation, new BattleshipLocator(adb, matcher, log), log);
        int mission = 0, recoveries = 0;
        var result = await service.RunCharacterRequestsAsync("serial", CreateMainLayout(), null,
            recoverMain: (_, _) =>
            {
                Assert.Empty(adb.Taps);
                Assert.Equal(1, ++recoveries);
                return Task.FromResult(true);
            }, openViaMission: (_, _) =>
            {
                Assert.Equal(1, ++mission);
                return Task.FromResult(missionReady);
            });
        Assert.Empty(result.FailedRoles);
        Assert.Equal(1, mission);
        Assert.Equal(reachedList ? 0 : 1, recoveries);
        Assert.Equal(reachedList ? 0 : 2, adb.Taps.Count);
        Assert.Empty(adb.Swipes);
    }

    private static UiLayout CreateMainLayout() => new()
    {
        Anchors = new List<UiAnchor>
        {
            new() { Name = "navBase", X = 74, Y = 900, Width = 220, Height = 155 },
        },
    };

    private static UiLayout CreateBaseLayout() => new()
    {
        Anchors = new List<UiAnchor>
        {
            new() { Name = "battleshipCruise", X = 170, Y = 215, Width = 160, Height = 80 },
            new() { Name = "claimAll", X = 1575, Y = 830, Width = 220, Height = 90 },
            new() { Name = "claimResultOk", X = 870, Y = 945, Width = 160, Height = 70 },
        },
    };

    /// <summary>创建战舰模板与遮罩文件（100x100 灰色块 + 全白遮罩）。</summary>
    private static (string Template, string Mask) CreateBattleshipFiles(TempDirectory temp)
    {
        var templatePath = Path.Combine(temp.Path, "hexagon.png");
        var maskPath = Path.Combine(temp.Path, "hexagon_mask.png");
        File.WriteAllBytes(templatePath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(100, 100, 150), 100, 100));
        File.WriteAllBytes(maskPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(100, 100, 255), 100, 100));
        return (templatePath, maskPath);
    }

    // 模拟正在处理按钮事件且暂时无法泵送消息的窗口，回收流程应能独立到达截图并响应取消。
    [Fact]
    public async Task HarvestBattleshipAsync_SearchDoesNotRequireDispatcher()
    {
        using var stop = new CancellationTokenSource();
        var adb = new FakeAdbService(Array.Empty<byte>());
        adb.BeforeScreenshotAsync = (_, token) =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        var matcher = new TemplateMatcher();
        var log = new TestLog();
        var service = new PersonalBaseService(new AutomationService(adb, matcher, log),
            new BattleshipLocator(adb, matcher, log), log);
        var previous = SynchronizationContext.Current;
        Task<BattleshipHarvestResult> harvest;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            harvest = service.HarvestBattleshipAsync("serial", CreateMainLayout(), CreateBaseLayout(),
                "", null, "", "", "", stepDelayMs: 10, ct: stop.Token);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harvest.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public async Task HarvestBattleshipAsync_Ready_TapsInOrder()
    {
        // 顺序呈现基地、可回收、结果弹窗及关闭后的基地，验证真实状态转换。
        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(screen, 1920, 100, 100, 400, 300, 150); // 战舰六边形
        TestImageFactory.PasteBlock(screen, 1920, 200, 70, 1590, 840, 200); // 全部回收
        var reward = (byte[])screen.Clone();
        TestImageFactory.PasteBlock(reward, 1920, 160, 70, 870, 945, 180);

        using var temp = new TempDirectory();
        var (battleshipTemplate, battleshipMask) = CreateBattleshipFiles(temp);
        var recyclePath = Path.Combine(temp.Path, "recycle.png");
        var disabledPath = Path.Combine(temp.Path, "recycle_disabled.png");
        var okPath = Path.Combine(temp.Path, "ok.png");
        File.WriteAllBytes(recyclePath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(200, 70, 200), 200, 70));
        File.WriteAllBytes(disabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 90), 190, 70));
        File.WriteAllBytes(okPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(160, 70, 180), 160, 70));

        var fakeAdb = new FakeAdbService(ImageCodec.EncodePng(screen, 1920, 1080));
        fakeAdb.EnqueueScreenshots(ImageCodec.EncodePng(screen, 1920, 1080), ImageCodec.EncodePng(screen, 1920, 1080),
            ImageCodec.EncodePng(screen, 1920, 1080), ImageCodec.EncodePng(reward, 1920, 1080), ImageCodec.EncodePng(screen, 1920, 1080));
        var automation = new AutomationService(fakeAdb, new TemplateMatcher(), new TestLog());
        var locator = new BattleshipLocator(fakeAdb, new TemplateMatcher(), new TestLog());
        var service = new PersonalBaseService(automation, locator, new TestLog());

        var result = await service.HarvestBattleshipAsync(
            "serial",
            CreateMainLayout(),
            CreateBaseLayout(),
            battleshipTemplate,
            battleshipMask,
            recyclePath,
            disabledPath,
            okPath,
            maxDrags: 4,
            dragDurationMs: 50,
            stepDelayMs: 10,
            networkSettleDelayMs: 10,
            waitTimeoutMs: 3000,
            threshold: 0.9, pollIntervalMs: 10);

        Assert.Equal(BattleshipHarvestStatus.Success, result.Status);
        Assert.True(result.Completed);
        Assert.Equal(new[] { (184, 977), (450, 350), (1690, 875), (950, 980) }, fakeAdb.Taps);
    }

    [Fact]
    public async Task HarvestBattleshipAsync_NotReady_ReturnsWithoutClicking()
    {
        // 屏幕：战舰区域存在，全部回收区域是暗灰（90）
        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(screen, 1920, 100, 100, 400, 300, 150);
        TestImageFactory.PasteBlock(screen, 1920, 190, 70, 1590, 840, 90);

        using var temp = new TempDirectory();
        var (battleshipTemplate, battleshipMask) = CreateBattleshipFiles(temp);
        var recyclePath = Path.Combine(temp.Path, "recycle.png");
        var disabledPath = Path.Combine(temp.Path, "recycle_disabled.png");
        var okPath = Path.Combine(temp.Path, "ok.png");
        File.WriteAllBytes(recyclePath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 200), 190, 70));
        File.WriteAllBytes(disabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 90), 190, 70));
        File.WriteAllBytes(okPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(160, 70, 180), 160, 70));

        var fakeAdb = new FakeAdbService(ImageCodec.EncodePng(screen, 1920, 1080));
        var automation = new AutomationService(fakeAdb, new TemplateMatcher(), new TestLog());
        var locator = new BattleshipLocator(fakeAdb, new TemplateMatcher(), new TestLog());
        var service = new PersonalBaseService(automation, locator, new TestLog());

        var result = await service.HarvestBattleshipAsync(
            "serial",
            CreateMainLayout(),
            CreateBaseLayout(),
            battleshipTemplate,
            battleshipMask,
            recyclePath,
            disabledPath,
            okPath,
            maxDrags: 4,
            dragDurationMs: 50,
            stepDelayMs: 10,
            networkSettleDelayMs: 10,
            waitTimeoutMs: 3000,
            threshold: 0.9, pollIntervalMs: 10);

        Assert.Equal(BattleshipHarvestStatus.NotReady, result.Status);
        Assert.True(result.Completed);
        Assert.Contains("出航中", result.Message);
        Assert.Equal(new[] { (184, 977), (450, 350) }, fakeAdb.Taps);
    }

    [Fact]
    public async Task HarvestBattleshipAsync_NoBattleship_TimesOut()
    {
        // 屏幕上没有战舰六边形，拖动后仍找不到
        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);

        using var temp = new TempDirectory();
        var (battleshipTemplate, battleshipMask) = CreateBattleshipFiles(temp);
        var recyclePath = Path.Combine(temp.Path, "recycle.png");
        var disabledPath = Path.Combine(temp.Path, "recycle_disabled.png");
        var okPath = Path.Combine(temp.Path, "ok.png");
        File.WriteAllBytes(recyclePath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 200), 190, 70));
        File.WriteAllBytes(disabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 90), 190, 70));
        File.WriteAllBytes(okPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(160, 70, 180), 160, 70));

        var fakeAdb = new FakeAdbService(ImageCodec.EncodePng(screen, 1920, 1080));
        var automation = new AutomationService(fakeAdb, new TemplateMatcher(), new TestLog());
        var locator = new BattleshipLocator(fakeAdb, new TemplateMatcher(), new TestLog());
        var service = new PersonalBaseService(automation, locator, new TestLog());

        var result = await service.HarvestBattleshipAsync(
            "serial",
            CreateMainLayout(),
            CreateBaseLayout(),
            battleshipTemplate,
            battleshipMask,
            recyclePath,
            disabledPath,
            okPath,
            maxDrags: 2,
            dragDurationMs: 50,
            stepDelayMs: 10,
            networkSettleDelayMs: 10,
            waitTimeoutMs: 300,
            threshold: 0.9, pollIntervalMs: 10);

        Assert.Equal(BattleshipHarvestStatus.Timeout, result.Status);
        Assert.False(result.Completed);
        Assert.Equal(new[] { (184, 977) }, fakeAdb.Taps);
        Assert.Equal(2, fakeAdb.Swipes.Count);
    }

    /// <summary>奖励覆盖灰色按钮时先关闭奖励；消失后重新判断，禁止把背景当成出航中。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task HarvestBattleshipAsync_RewardOverlay_PrecedesDisabledState(bool staysOpen, bool slowCapture)
    {
        using var temp = new TempDirectory();
        var (ship, mask) = CreateBattleshipFiles(temp);
        var enabledPath = Path.Combine(temp.Path, "enabled.png");
        var disabledPath = Path.Combine(temp.Path, "disabled.png");
        var okPath = Path.Combine(temp.Path, "ok.png");
        File.WriteAllBytes(enabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 200), 190, 70));
        File.WriteAllBytes(disabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 90), 190, 70));
        File.WriteAllBytes(okPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(160, 70, 180), 160, 70));
        var baseScreen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(baseScreen, 1920, 100, 100, 400, 300, 150);
        TestImageFactory.PasteBlock(baseScreen, 1920, 190, 70, 1590, 840, 90);
        var reward = (byte[])baseScreen.Clone();
        // OK 与灰色回收按钮同时存在，必须优先处理前景弹窗。
        TestImageFactory.PasteBlock(reward, 1920, 160, 70, 870, 945, 180);
        var adb = new FakeAdbService(ImageCodec.EncodePng(baseScreen, 1920, 1080));
        // 第一张巡航截图本身就比灰色状态的等待窗口慢，不能在这一帧提前判定出航。
        if (slowCapture)
            adb.BeforeScreenshotAsync = (count, token) => count == 2
                ? Task.Delay(GameTiming.ConfirmationIntervalMs + 50, token) : Task.CompletedTask;
        adb.EnqueueScreenshots(ImageCodec.EncodePng(baseScreen, 1920, 1080), ImageCodec.EncodePng(baseScreen, 1920, 1080),
            ImageCodec.EncodePng(reward, 1920, 1080));
        if (!staysOpen) adb.EnqueueScreenshots(ImageCodec.EncodePng(baseScreen, 1920, 1080));
        var log = new TestLog();
        var service = new PersonalBaseService(new AutomationService(adb, new TemplateMatcher(), log),
            new BattleshipLocator(adb, new TemplateMatcher(), log), log)
        {
            HarvestEvidence = new RecognitionEvidence(temp.Path, log)
        };
        var result = await service.HarvestBattleshipAsync("serial", CreateMainLayout(), CreateBaseLayout(),
            ship, mask, enabledPath, disabledPath, okPath, stepDelayMs: 0, networkSettleDelayMs: 0,
            waitTimeoutMs: slowCapture ? 4400 : 2200, threshold: 0.9, pollIntervalMs: 10);
        Assert.Equal(staysOpen ? BattleshipHarvestStatus.Timeout : BattleshipHarvestStatus.NotReady, result.Status);
        Assert.Equal(new[] { (184, 977), (450, 350), (950, 980) }, adb.Taps);
        if (staysOpen)
        {
            Assert.DoesNotContain(log.Entries, e => e.Message.Contains("战舰出航中"));
            AssertHarvestEvidence(temp, ImageCodec.EncodePng(reward, 1920, 1080), recycleClicked: false, awaitingOkDisappear: true);
        }
    }

    /// <summary>回收后没出现结果弹窗，不能将点击请求当成已成功收获。</summary>
    [Fact]
    public async Task HarvestBattleshipAsync_ResultMissing_ReturnsTimeout()
    {
        using var temp = new TempDirectory();
        var (ship, mask) = CreateBattleshipFiles(temp);
        var enabledPath = Path.Combine(temp.Path, "enabled.png");
        var disabledPath = Path.Combine(temp.Path, "disabled.png");
        var okPath = Path.Combine(temp.Path, "ok.png");
        File.WriteAllBytes(enabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 200), 190, 70));
        File.WriteAllBytes(disabledPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(190, 70, 90), 190, 70));
        File.WriteAllBytes(okPath, ImageCodec.EncodePng(TestImageFactory.CreateBgra(160, 70, 180), 160, 70));
        var screen = TestImageFactory.CreateBgra(1920, 1080, 20);
        TestImageFactory.PasteBlock(screen, 1920, 100, 100, 400, 300, 150);
        TestImageFactory.PasteBlock(screen, 1920, 190, 70, 1590, 840, 200);
        var before = ImageCodec.EncodePng(screen, 1920, 1080);
        var adb = new FakeAdbService(before);
        TestImageFactory.PasteBlock(screen, 1920, 30, 30, 1200, 400, 120);
        var after = ImageCodec.EncodePng(screen, 1920, 1080);
        adb.ScreenshotProvider = () => adb.Taps.Count >= 3 ? after : before;
        var log = new TestLog();
        var service = new PersonalBaseService(new AutomationService(adb, new TemplateMatcher(), log),
            new BattleshipLocator(adb, new TemplateMatcher(), log), log)
        {
            HarvestEvidence = new RecognitionEvidence(temp.Path, log)
        };
        var result = await service.HarvestBattleshipAsync("serial", CreateMainLayout(), CreateBaseLayout(),
            ship, mask, enabledPath, disabledPath, okPath, stepDelayMs: 0, networkSettleDelayMs: 0,
            waitTimeoutMs: 1100, threshold: 0.9, pollIntervalMs: 10);
        Assert.Equal(BattleshipHarvestStatus.Timeout, result.Status);
        Assert.False(result.Completed);
        Assert.Equal(3, adb.Taps.Count);
        AssertHarvestEvidence(temp, after, recycleClicked: true, awaitingOkDisappear: false);
    }

    /// <summary>测试用临时目录，自动清理。</summary>
    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ggea-tests-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // 清理失败不影响测试结论
            }
        }
    }
}
