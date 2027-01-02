using GGEA.App.Config;
using GGEA.App.Device;
using GGEA.App.Localization;
using GGEA.App.Logging;
using GGEA.App.Vision;

namespace GGEA.App.Automation;

/// <summary>主界面等待和恢复的唯一流程所有者：同一个总时限覆盖截图、重试、导航与最终确认。</summary>
public sealed class MainScreenNavigator(MainScreenDetector detector, IAdbService adb, IGgeaLog log,
    RecognitionEvidence? evidence = null)
{
    // 主页左上角与子页返回重叠。计时覆盖取图、识别、暂停及设备预检，过期后只能重新取证。
    private const int BackEvidenceLifetimeMs = 2000;

    /// <summary>出击未推进时只退一层，选关进度交给原作品复核。未核实页面时不使用通用返回。</summary>
    internal async Task<bool> TryLeaveApPreparationAsync(string serial, CancellationToken ct)
    {
        using var path = new HomeRecoveryPath(detector.GlobalScreens?.TextOcr);
        var deadline = adb.ActiveTickCount + GameTiming.MinimumRecognitionWindowMs;
        do
        {
            var started = Environment.TickCount64;
            var observation = await detector.ObserveAsync(serial, includeBackButton: true, ct);
            if (observation.Frame is not { } frame) return false;
            if (path.Next(observation, true, null, ct) is { Page: HomeRecoveryPath.Page.ApPreparation } exit)
            {
                await detector.CheckFailureAsync(frame.Screen, ct);
                if (adb.ActiveTickCount < deadline && await TryBackAsync(serial, path, exit, started, ct)) return true;
            }
            else if (!path.IsApPreparation(frame.Screen, ct)) return false;
            // 箭头可能晚于准备页出现，过期落点未发送时也需重新截图。发送成功后只观察选关页。
        } while (await GameTiming.WaitForNextObservationAsync(deadline, GameTiming.ConfirmationIntervalMs, ct, adb.ActiveTickCount));
        return false;
    }

    private async Task<bool> TryBackAsync(string serial, HomeRecoveryPath path, HomeRecoveryPath.Exit exit,
        long captureStarted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var back = exit.Button;
        var expiresAt = captureStarted + BackEvidenceLifetimeMs;
        var changed = false;
        var renewing = false;
        bool CanSend(ScreenImage screen)
        {
            changed = detector.IsMainScreen(screen, ct) || !path.StillOnPage(exit, screen, ct);
            return !changed && (!renewing || path.HasFreshBackAt(exit, screen, detector, ct));
        }

        if (adb is INavigationTapGuard guard)
        {
            if (await guard.TryTapNavigationAsync(serial, back.CenterX, back.CenterY, expiresAt, CanSend, ct))
                return true;
            ct.ThrowIfCancellationRequested();
            // 慢设备完整的弹窗排查和输入预检合计可能每轮都超过两秒。只有确定未发出、
            // 未发现切页、原授权过期的已知页，才允许用一张全新设备帧独立授权一次。
            // 禁止给旧坐标续期，新的两秒从请求这张图前开始计，仍包含暂停和最终下发。
            if (!changed && exit.Page != HomeRecoveryPath.Page.Generic && Environment.TickCount64 > expiresAt)
            {
                log.Info(L.Text("返回坐标已过期，使用设备新截图重新检查当前页和返回按钮。"));
                renewing = true;
                expiresAt = Environment.TickCount64 + BackEvidenceLifetimeMs;
                if (await guard.TryTapNavigationAsync(serial, back.CenterX, back.CenterY, expiresAt, CanSend, ct))
                    return true;
            }
        }
        else if (await adb.TryTapBeforeAsync(serial, back.CenterX, back.CenterY, expiresAt, ct)) return true;

        ct.ThrowIfCancellationRequested();
        log.Info(changed ? L.Text("返回前页面已变化，取消本次点击并重新识别。")
            : Environment.TickCount64 > expiresAt ? L.Text("返回坐标已过期，未发送点击。")
            : L.Text("当前页未确认有效的返回落点，未发送点击。"));
        return false;
    }

    /// <summary>打开已有游戏标签后只读确认，避免在主界面等待标题画面。</summary>
    public Task<bool> IsMainScreenAsync(string serial, CancellationToken ct) => detector.IsMainScreenAsync(serial, ct);

    /// <summary>启动或点击后的只读等待；特殊弹窗终止检查优先于主界面成功判定。</summary>
    public Task<bool> WaitForMainScreenAsync(string serial, int timeoutMs = 30000, int pollIntervalMs = GameTiming.ConfirmationIntervalMs,
        CancellationToken ct = default, Func<CancellationToken, Task<bool>>? stopWhen = null)
        => RunAsync(serial, timeoutMs, pollIntervalMs, 0, null, null, stopWhen, ct);

    /// <summary>先恢复主界面，再点击既定主画面入口并重新确认；各已知页面只允许返回一次。</summary>
    public Task<bool> RecoverAsync(string serial, int timeoutMs, int settleDelayMs, int activationX, int activationY,
        CancellationToken ct = default, Func<CancellationToken, Task<bool>>? closeAnnouncement = null,
        int pollIntervalMs = GameTiming.ConfirmationIntervalMs)
        => RunAsync(serial, timeoutMs, pollIntervalMs, settleDelayMs, (activationX, activationY), closeAnnouncement, null, ct);

    /// <summary>仅登录和任务入口允许处理公告。登录不导航，先检查人机验证、解除同步和下载提示。</summary>
    internal Task<bool> EnterHomeAsync(string serial, int timeoutMs, int settleDelayMs, (int X, int Y)? activation,
        AnnouncementSequence? notices, CancellationToken ct, Func<ScreenImage, CancellationToken, Task<bool>>? stopOnFrame = null,
        int pollIntervalMs = GameTiming.ConfirmationIntervalMs)
        => RunAsync(serial, timeoutMs, pollIntervalMs, settleDelayMs, activation, null, null, ct,
            notices: notices, stopOnFrame: stopOnFrame);

    /// <summary>任务失败后只允许已确认的返回路径，不处理公告或通用确认弹窗。</summary>
    internal Task<bool> RecoverAfterFailureAsync(string serial, int timeoutMs, int settleDelayMs, int activationX,
        int activationY, CancellationToken ct, int pollIntervalMs = GameTiming.ConfirmationIntervalMs)
        => RunAsync(serial, timeoutMs, pollIntervalMs, settleDelayMs, (activationX, activationY), null, null, ct, strict: true);

    /// <summary>状态只属于本次调用，成功、取消、捕获异常与已知弹窗都不会提交中间帧作为识图故障。</summary>
    private async Task<bool> RunAsync(string serial, int timeoutMs, int pollIntervalMs, int settleDelayMs,
        (int X, int Y)? activation, Func<CancellationToken, Task<bool>>? closeAnnouncement,
        Func<CancellationToken, Task<bool>>? stopWhen, CancellationToken ct, bool strict = false,
        AnnouncementSequence? notices = null, Func<ScreenImage, CancellationToken, Task<bool>>? stopOnFrame = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = Environment.TickCount64;
        var timeout = Math.Max(0, timeoutMs);
        var deadline = start + timeout;
        if (activation is null) notices?.BeginLogin();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        var token = budget.Token;
        using var ownedScreens = activation is not null && detector.GlobalScreens is null
            ? new GlobalScreenHandler(adb, log) : null;
        var screens = detector.GlobalScreens ?? ownedScreens;
        using var path = new HomeRecoveryPath(screens?.TextOcr);
        var seriesRewardSent = false;
        var clearReward = new SeriesClearReward();
        var clock = screens?.Clock ?? TimeProvider.System;
        var gift = activation is null ? null : new GiftResultDialogRecognizer();
        var dialogue = activation is null ? null : new CharacterRequestDialogue();
        var itemDetail = activation is null ? null : new ItemDetailDialogRecognizer();
        var seriesOffer = activation is null ? null : new SeriesCompleteOffer();
        var pendingSkip = activation is null ? null : new SkipDialogRecovery();
        var development = activation is null ? null : new DevelopmentDialogRecovery(
            ConfigService.ResolvePath(new AppConfig().DevelopExecuteConfirmTemplate));
        var grace = strict ? Math.Min(timeout / 4, 10000) : 0;
        // 只给已确认切换的导航动作留出观察时间。重复帧、未知页和普通轮询均不能续期。
        void AllowTransition()
        {
            var now = Environment.TickCount64;
            var next = Math.Min(start + timeout + grace, now + grace);
            if (next <= deadline || now >= deadline) return;
            deadline = next;
            budget.CancelAfter(TimeSpan.FromMilliseconds(next - now));
        }
        // 主画面请求仅在当前页面防重。若被弹窗或子页截住，完成有证据的关闭或返回后才允许重新定位入口。
        ScreenImage? homeOrigin = null;
        long homeSentAt = 0;
        var homeRetried = false;
        SelectStageTitleRecognizer? stageTitle = null;
        var requireKnownPage = strict;
        var activationClicked = false;
        RecognitionFrame? lastFrame = null;
        MainScreenButtonState? lastState = null;
        // 只在主动恢复中处理已知遮罩。公告探测可能换帧，返回前也要检查新帧。
        async Task<bool> HandleDialogAsync(RecognitionFrame? frame)
        {
            if (itemDetail is null || pendingSkip is null || development is null || activationClicked || frame is null)
                return false;
            if (screens is not null)
            {
                var result = await clearReward.HandleAsync(serial, frame.Screen, screens, token, detector.CheckFailureAsync);
                if (result == GlobalScreenResult.ActionSent)
                {
                    log.Info(L.Text("恢复主界面时已点击系列通关奖励的继续提示，等待新画面。"));
                    AllowTransition();
                    homeOrigin = null;
                    lastFrame = null;
                    return true;
                }
                if (result == GlobalScreenResult.Blocked)
                {
                    await Task.Delay(Math.Max(1, pollIntervalMs), token);
                    return true;
                }
            }
            if (screens is not null && SeriesRewardPanel.HasEdges(frame.Screen))
            {
                var reward = await Task.Run(() => SeriesRewardPanel.Read(frame.Screen, screens, seriesRewardSent, token), token);
                if (reward.Visible)
                {
                    await detector.CheckFailureAsync(frame.Screen, token);
                    if (reward.Prompt is { } prompt &&
                        await screens.SendTapToNextAsync(serial, prompt, token) == GlobalScreenResult.ActionSent)
                    {
                        log.Info(L.Text("恢复主界面时已点击系列初始部队奖励的继续提示，等待新画面。"));
                        seriesRewardSent = true;
                        AllowTransition();
                        homeOrigin = null;
                        lastFrame = null;
                    }
                    else await Task.Delay(Math.Max(1, pollIntervalMs), token);
                    return true;
                }
            }
            var dialog = await Task.Run<(Roi? Button, string Message)?>(() =>
            {
                // 通讯期间底栏仍显示「主画面」，此时点底栏只会推进一句台词。
                if (dialogue?.Observe(frame.Screen, token) is { } communication)
                    return (communication.Skip, L.Text("已确认角色通讯，点击略过后重新核对页面。"));
                if (seriesOffer?.Observe(frame.Screen, token) is { } offer)
                    return (offer.Close?.Region, L.Text("恢复主界面时发现系列完成奖励包，点击关闭后重新确认当前页面。"));
                if (gift?.ObserveRecovery(frame.Screen, token) is { } reward)
                    return (reward.Button?.Region, reward.IsList
                        ? L.Text("已确认礼物页底栏，点击关闭后重新检查主界面。")
                        : L.Text("已确认礼物领取结果，点击 OK 后重新检查礼物页。"));
                if (itemDetail.Observe(frame.Screen, token) is { } item)
                    return (item.Close?.Region, L.Text("恢复主界面时发现道具详情，点击关闭后重新确认当前页面。"));
                if (pendingSkip.Observe(frame.Screen, token) is { } skip)
                    return (skip.Cancel?.Region, L.Text("恢复时发现略过确认窗口，点击取消后重新确认当前页面。"));
                var develop = development.ReadConfirmation(frame.Screen, token) ?? development.ReadDetail(frame.Screen, token);
                if (develop is not null)
                    return (develop.Button, L.Text("恢复时发现开发窗口，点击取消后重新确认当前页面。"));
                return null;
            }, token);
            if (dialog is not { } mask) return false;
            await detector.CheckFailureAsync(frame.Screen, token);
            if (mask.Button is { } close)
            {
                log.Info(mask.Message);
                AllowTransition();
                await adb.TapAsync(serial, close.CenterX, close.CenterY, token);
                // 退出开发后只沿已知页面返回，过渡帧露出的通用箭头不能单独授权点击。
                if (development.ExitSent) requireKnownPage = true;
                homeOrigin = null;
                lastFrame = null;
                await Task.Delay(Math.Max(0, settleDelayMs), token);
            }
            else await Task.Delay(Math.Max(1, pollIntervalMs), token);
            return true;
        }

        log.Info($"等待主界面…（最长 {(timeout + (long)grace) / 1000.0:F1} 秒）");
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                token.ThrowIfCancellationRequested();
                if (stopWhen is not null && await stopWhen(token)) return false;
                var captureStarted = Environment.TickCount64;
                var observation = await detector.ObserveAsync(serial, activation is not null && !activationClicked, token);
                lastFrame = observation.Frame;
                lastState = observation.State;
                token.ThrowIfCancellationRequested();
                if (stopOnFrame is not null && lastFrame is not null && await stopOnFrame(lastFrame.Screen, token))
                    return false;
                if (await HandleDialogAsync(lastFrame)) continue;
                // 直接消费导航观察帧。关闭后即使主画面入口已点过，也要先处理迟到的下一张广告。
                if (notices is not null && lastFrame is not null)
                {
                    var result = await notices.HandleAsync(serial, lastFrame.Screen, activation is null, token);
                    if (result == GlobalScreenResult.ActionSent)
                    {
                        lastFrame = null;
                        homeOrigin = null;
                        await Task.Delay(Math.Max(0, settleDelayMs), token);
                        continue;
                    }
                    if (result == GlobalScreenResult.Blocked || notices.WaitingForNext)
                    {
                        await Task.Delay(Math.Max(1, pollIntervalMs), token);
                        continue;
                    }
                }
                if (strict && lastFrame is not null && observation.State != MainScreenButtonState.NotFound)
                    await detector.CheckFailureAsync(lastFrame.Screen, token);
                if (observation.State == MainScreenButtonState.Activated)
                {
                    if (activation is not null && !activationClicked)
                    {
                        log.Info($"主界面已确认，固定点击主画面入口: ({activation.Value.X}, {activation.Value.Y})");
                        AllowTransition();
                        await adb.TapAsync(serial, activation.Value.X, activation.Value.Y, token);
                        activationClicked = true;
                        // 动作前的截图不能解释动作后超时；下一张有效帧才是新的诊断依据。
                        lastFrame = null;
                        await Task.Delay(Math.Max(0, settleDelayMs), token);
                        continue;
                    }
                    log.Info($"已确认主界面，耗时 {(Environment.TickCount64 - start) / 1000.0:F1} 秒");
                    return true;
                }

                if (activation is not null && !activationClicked)
                {
                    if (observation.State == MainScreenButtonState.Inactive)
                    {
                        // 奖励关闭后的选关动画可能吞掉第一次主页请求。只有前后均为选关页、
                        // 当前仍命中未激活入口时补一次，绝不据残留底栏或旧坐标盲点。
                        if (homeOrigin is { } origin)
                        {
                            if (homeRetried || clock.GetElapsedTime(homeSentAt).TotalMilliseconds < GameTiming.RecognitionIntervalMs ||
                                !await Task.Run(() =>
                                {
                                    stageTitle ??= new SelectStageTitleRecognizer("resources/templates/stage/sortie/title_select_stage.png");
                                    return stageTitle.Recognize(origin, token) && stageTitle.Recognize(lastFrame!.Screen, token);
                                }, token))
                            {
                                await Task.Delay(Math.Max(1, pollIntervalMs), token);
                                continue;
                            }
                            homeRetried = true;
                            log.Info(L.Text("点击主画面后仍停留在选择关卡页，按当前入口位置重试一次。"));
                        }
                        var match = observation.Match!;
                        log.Info($"识别到未选中主界面按钮（{match.Confidence:P1}），点击: ({match.CenterX}, {match.CenterY})");
                        AllowTransition();
                        await adb.TapAsync(serial, match.CenterX, match.CenterY, token);
                        homeSentAt = clock.GetTimestamp();
                        homeOrigin = lastFrame!.Screen;
                        requireKnownPage = true;
                        lastFrame = null;
                        await Task.Delay(Math.Max(0, settleDelayMs), token);
                        continue;
                    }
                    if (observation.State == MainScreenButtonState.NotFound)
                    {
                        // 点过主画面后，过渡帧也可能露出返回箭头。只接受白名单页面及其父页，不点通用返回。
                        if (!requireKnownPage && closeAnnouncement is not null)
                        {
                            if (await closeAnnouncement(token))
                            {
                                lastFrame = null;
                                await Task.Delay(Math.Max(0, settleDelayMs), token);
                                continue;
                            }
                            // 公告探测会额外截图，返回按钮必须重新取当前帧，不能点击探测前的旧坐标。
                            captureStarted = Environment.TickCount64;
                            observation = await detector.ObserveAsync(serial, includeBackButton: true, token);
                            lastFrame = observation.Frame;
                            lastState = observation.State;
                            if (await HandleDialogAsync(lastFrame)) continue;
                        }
                        if (await Task.Run(() => path.Next(observation, requireKnownPage, homeOrigin, token), token) is { } exit)
                        {
                            if ((requireKnownPage || exit.Page == HomeRecoveryPath.Page.Profile) && lastFrame is not null)
                                await detector.CheckFailureAsync(lastFrame.Screen, token);
                            token.ThrowIfCancellationRequested();
                            var back = exit.Button;
                            var sent = await TryBackAsync(serial, path, exit, captureStarted, token);
                            if (!sent)
                            {
                                // 已知页面切走后，后续残影不能退化为仅凭通用箭头授权返回。
                                if (exit.Page != HomeRecoveryPath.Page.Generic) requireKnownPage = true;
                                await Task.Delay(Math.Max(1, pollIntervalMs), token);
                                continue;
                            }
                            path.Sent(exit);
                            if (exit.Page == HomeRecoveryPath.Page.Profile)
                                log.Info(L.Text("已从玩家资料页点击返回，正在确认主画面。"));
                            else log.Info($"主界面按钮未命中，点击返回按钮（{back.Confidence:P1}）: ({back.CenterX}, {back.CenterY})");
                            AllowTransition();
                            homeOrigin = null;
                            lastFrame = null;
                            await Task.Delay(Math.Max(0, settleDelayMs), token);
                            continue;
                        }
                    }
                }

                await Task.Delay(Math.Max(1, pollIntervalMs), token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            // 内部预算耗尽属于超时；用户取消必须继续抛出，不能落入取证路径。
        }
        ct.ThrowIfCancellationRequested();
        // 总等待预算耗尽才诊断弹窗；用户取消使用外层令牌，不能继续诊断或点击。
        if (lastFrame is not null)
            await detector.CheckFailureAsync(lastFrame.Screen, ct);
        if (lastFrame is not null && evidence is not null)
            await evidence.SaveAsync(activation is null ? "home-confirmation-timeout" : "home-recovery-timeout", lastFrame);
        var last = lastFrame is null ? "无动作后有效帧" : lastState?.ToString();
        log.Warn($"等待主界面超时（{(Environment.TickCount64 - start) / 1000.0:F1} 秒），等待主画面激活，最后观察：{last}，请检查网络或当前弹窗");
        return false;
    }
}
