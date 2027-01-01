using GGEA.App.Localization;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Logging;
using GGEA.App.UI;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>强敌自动推图适配：共享入口与单位导航，独立识别难度，不依赖略过次数。</summary>
public sealed class FierceEnemyProgressService(AutomationService automation, IGgeaLog log, OnnxTextRecognizer ocr,
    RecognitionEvidence? evidence = null)
{
    private readonly FierceEnemyProgressRecognizer _recognizer = new(ocr);
    internal Func<CancellationToken, Task>? RecoverMenuHome { get; init; }

    /// <summary>已确认主界面后导航至指定单位；单位识别器的生命周期覆盖整轮战斗。</summary>
    public async Task<AutoProgressResult> RunAsync(string serial, UiLayout mainLayout, FierceEnemyUnit target,
        Func<CancellationToken, Task<AutoProgressBattleResult>> battle, Action<string> report, CancellationToken ct)
    {
        _recognizer.Validate();
        using var unit = target.IsLatest ? null : new FierceEnemyUnitRecognizer(target.TemplatePath);
        var navigation = new FierceEnemyNavigationService(automation, log, ocr, evidence);
        var entryService = new FierceEnemyAssaultService(automation, log) { RecoverMenuHome = RecoverMenuHome };
        var opened = await entryService.OpenFromHomeAsync(serial, mainLayout, ct: ct);
        if (!opened.Success) return new(false, 0, 0, opened.Message);
        var entry = new FierceEnemyAssaultEntryService(automation, log, new FierceEnemyAssaultSkipCountRecognizer(ocr));
        if (!await entry.EnterAsync(serial, ct))
            return new(false, 0, 0, FierceEnemyAssaultEntryService.EntryFailure);
        // 原略过路径通过读取次数等待活动就绪；推图不读取次数，改为等待真实关卡选择按钮。
        var ready = await automation.WaitForImageAsync(serial, ConfigService.ResolvePath(FierceEnemyNavigationService.SelectStageTemplate),
            new WaitOptions { Roi = FierceEnemyAssaultEntryService.ButtonRegion, Threshold = RecognitionRegions.MaximumButtonThreshold,
                TimeoutMs = GameTiming.ShortRecognitionTimeoutMs, AllowGlobalContinuation = false }, ct);
        if (ready is null || !await navigation.NavigateAsync(serial, unit, ct))
            return new(false, 0, 0, L.Format($"未确认 {target.Name} 的强敌关卡详情。"));

        return await RunDetailAsync(serial, target.Name, navigation, unit, battle, report, ct);
    }

    /// <summary>详情页内按当帧的单位、难度与通关状态选关。滚动和战斗都会使上一帧的按钮位置失效。</summary>
    internal async Task<AutoProgressResult> RunDetailAsync(string serial, string name, FierceEnemyNavigationService navigation,
        FierceEnemyUnitRecognizer? unit, Func<CancellationToken, Task<AutoProgressBattleResult>> battle,
        Action<string> report, CancellationToken ct)
    {
        IReadOnlyList<FierceEnemyProgressObservation> latest = [];

        async Task<IReadOnlyList<FierceEnemyProgressObservation>> ReadViewportAsync(
            FierceEnemyDifficulty? wanted, CancellationToken token)
        {
            IReadOnlyList<FierceEnemyProgressObservation>? last = null;
            await StableObservation.FirstAsync(async () =>
            {
                var screen = await automation.CaptureScreenAsync(serial, token);
                last = navigation.IsDetail(screen, unit, token) ? _recognizer.Read(screen, token) : null;
                return last?.Any(x => (wanted is null || x.Difficulty == wanted) &&
                    x.State != FierceEnemyProgressState.Unknown) == true ? last : null;
            }, wanted is null ? GameTiming.ShortRecognitionTimeoutMs : GameTiming.MinimumRecognitionWindowMs, token);
            // 已确认的其他难度允许继续滚动；最后一帧身份不明时停止，不能沿用先前视口的按钮。
            return last ?? [];
        }

        async Task<IReadOnlyList<FierceEnemyProgressObservation>> Read(CancellationToken token)
        {
            var states = new Dictionary<FierceEnemyDifficulty, FierceEnemyProgressObservation>();
            for (var page = 0; page < 5; page++)
            {
                latest = await ReadViewportAsync(null, token);
                if (latest.Count == 0) break;
                foreach (var observation in latest.Where(x => x.State != FierceEnemyProgressState.Unknown))
                {
                    if (!states.TryGetValue(observation.Difficulty, out var previous) || previous.State != observation.State)
                        log.Info($"强敌 {name} / {observation.Difficulty}：" + (observation.State switch
                        {
                            FierceEnemyProgressState.Passed => "已通关（CLEAR / COMPLETE），跳过。",
                            FierceEnemyProgressState.Locked => "尚未解锁，不点击。",
                            _ => "未通关且挑战按钮可用。",
                        }));
                    states[observation.Difficulty] = observation;
                }
                if (states.Count == 3 || states.Values.Any(x => x.Difficulty == FierceEnemyDifficulty.EXPERT &&
                    x.State == FierceEnemyProgressState.Passed)) break;
                if (page < 4) await ScrollAsync(serial, page < 2, token);
            }
            return states.Values.ToArray();
        }

        async Task<AutoProgressBattleResult> Challenge(FierceEnemyDifficulty difficulty, CancellationToken token)
        {
            var node = latest.SingleOrDefault(x => x.Difficulty == difficulty);
            latest = [];
            for (var page = 0; page < 5; page++)
            {
                if (node is not { State: FierceEnemyProgressState.Available, Challenge: not null })
                    node = (await ReadViewportAsync(difficulty, token)).SingleOrDefault(x => x.Difficulty == difficulty);
                if (node is { State: FierceEnemyProgressState.Available, Challenge: { } button })
                {
                    token.ThrowIfCancellationRequested();
                    await automation.TapAsync(serial, button.CenterX, button.CenterY, token);
                    return await battle(token);
                }
                if (node?.State is FierceEnemyProgressState.Locked or FierceEnemyProgressState.Passed) break;
                if (page < 4) await ScrollAsync(serial, page < 2, token);
                node = null;
            }
            return new(false, L.Text("未重新确认目标难度的亮态挑战按钮，未点击。"));
        }
        return await new FierceEnemyProgressRunner(Read, Challenge).RunAsync(name, report, ct);
    }

    /// <summary>仅在已确认详情页的右侧列表内有限滚动；下一次操作必须重新取帧。</summary>
    private async Task ScrollAsync(string serial, bool down, CancellationToken ct)
    {
        await automation.SwipeAsync(serial, 1500, down ? 870 : 340, 1500, down ? 340 : 870, 650, ct);
        await Task.Delay(GameTiming.RecognitionIntervalMs, ct);
    }
}
