using System.Windows.Documents;
using GGEA.App.Automation;
using GGEA.App.Vision;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Tasks;

namespace GGEA.App.UI;

/// <summary>按列表顺序执行每日任务，记录业务结果，并按当前页面决定是否安全继续。</summary>
public partial class MainWindow
{
    private async Task<DailyQueueOutcome> ExecuteDailyPlanAsync(string serial, IReadOnlyList<DailyTaskItem> dailyPlan,
        ApConsumptionTaskChain? apTaskChain, IReadOnlyList<RewardTaskItem> rewardPlan, DailyRun run, CancellationToken ct)
    {
        var homeExhausted = false;
        // 中断原因属于队列，不借用会被收尾步骤覆盖的状态栏作为唯一存储。
        DailyQueueOutcome StopDailyQueue(DailyTaskItem task, string reason, DailyQueueOutcome outcome)
        {
            if (!homeExhausted) RecognitionEvidence.MarkFailure(serial);
            if (!run.ResultRecorded) run.Record(task, false, reason);
            run.Summary.SetInterruption(task.Name, reason);
            var message = run.Summary.GetInterruptionMessage()!;
            AccountStatusText.Text = message;
            _logger!.Error(message);
            return outcome;
        }

        async Task<DailyQueueOutcome> DiagnoseAndStopAsync(DailyTaskItem task, string reason, DailyQueueOutcome outcome)
        {
            if (await _automation!.GlobalScreens.DiagnoseFailureAsync(serial, ct) is { } error)
            {
                _logger!.Warn(reason);
                return StopDailyQueue(task, ReportConnectionError(L.Text("每日"), error), DailyQueueOutcome.Unsafe);
            }
            return StopDailyQueue(task, reason, outcome);
        }

        var checkedFailure = false;
        async Task<DailyQueueOutcome?> RecoverTaskAsync(DailyTaskItem task, string reason, List<string> failures,
            string? knownError = null)
        {
            ct.ThrowIfCancellationRequested();
            if (homeExhausted)
                return StopDailyQueue(task, L.Format($"{reason}；{task.Name}结束后未能恢复主界面。"), DailyQueueOutcome.Unsafe);
            _logger!.Warn(L.Format($"{task.Name}未完成，尝试恢复主界面：{reason}"));
            // 恢复自身抛错或子流程已经耗尽等待时，外层不可再从头启动相同的导航。
            homeExhausted = true;
            var recovery = await RecoverQueueHomeAsync(serial, ct, knownError);
            if (recovery.Error is { } error)
                return StopDailyQueue(task, ReportConnectionError(L.Text("每日"), error), DailyQueueOutcome.Unsafe);
            if (!recovery.Home)
                return StopDailyQueue(task, L.Format($"{reason}；{task.Name}结束后未能恢复主界面。"), DailyQueueOutcome.Unsafe);
            homeExhausted = false;
            checkedFailure = true;
            failures.Add(reason);
            _logger.Info(L.Format($"已恢复主界面，{task.Name}记为未完成，继续后续每日任务。"));
            return null;
        }

        var allowInitialAnnouncement = true;
        var baseRoute = new DailyBaseRoute(dailyPlan);
        foreach (var task in dailyPlan.Where(task => task.Kind != DailyTaskKind.ClaimMissionReward))
        {
            await _adb!.PauseGate.WaitForRunningAsync(ct);
            await using var incident = GetRecognitionEvidence().BeginTask(serial, task.Kind.ToString());
            _executionMonitor?.ResetTapHistory(serial);
            homeExhausted = checkedFailure = false;
            run.Begin(task);
            ct.ThrowIfCancellationRequested();

            // 只有紧邻且上一项实际确认了所在页面时，才跳过返回主页。
            var entry = baseRoute.Begin(task.Kind);
            var continueAtBase = entry is BaseEntry.Cruise or BaseEntry.Requests;
            bool allowAnnouncement = allowInitialAnnouncement;
            // 默认失败，只有服务明确返回成功才能计入成功；奖励子项合并为一个队列项。
            var taskSucceeded = false;
            var failedSubtasks = new List<string>();
            var developmentResourcesInsufficient = false;
            allowInitialAnnouncement = false;

            try
            {
                if (!continueAtBase && task.Kind != DailyTaskKind.LimitedEvent)
                    await RequireQueueHomeAsync(serial, ct, L.Text("未能确认主界面，任务中止"), allowAnnouncement);
                AccountStatusText.Text = L.Format($"执行：{task.Name}…");
                switch (task.Kind)
                {
                    case DailyTaskKind.HarvestBattleship:
                    {
                        var harvestResult = await _personalBaseService!.HarvestBattleshipAsync(
                            serial,
                            _mainLayout,
                            _personalBaseLayout,
                            ConfigService.ResolvePath(_config.BattleshipTemplate),
                            string.IsNullOrWhiteSpace(_config.BattleshipMask)
                                ? null
                                : ConfigService.ResolvePath(_config.BattleshipMask),
                            ConfigService.ResolvePath(_config.RecycleAllTemplate),
                            ConfigService.ResolvePath(_config.RecycleAllDisabledTemplate),
                            ConfigService.ResolvePath(_config.HarvestOkTemplate),
                            ct: ct, fromRequests: entry == BaseEntry.Requests,
                            preferWest: entry == BaseEntry.HomeAfterRequests);
                        _logger!.Info(L.Format($"回收战舰: {harvestResult.Message}"));
                        // 出航中暂不可回收属于安全略过；只有定位或状态确认失败才计为失败。
                        taskSucceeded = harvestResult.Completed;
                        if (harvestResult.Completed) baseRoute.AtCruise();
                        else failedSubtasks.Add(harvestResult.Message);
                        break;
                    }

                    case DailyTaskKind.CharacterRequests:
                        {
                            var result = await _personalBaseService!.RunCharacterRequestsAsync(serial, _mainLayout, GetTextOcr(), ct,
                                new(_config.ProtectDeliveryLimitBreak, _config.ProtectDeliveryHighLevel), CreateDevelopRequest() with { ProtectLockedDevelopment = _config.ProtectLockedDevelopment },
                                new SortieRequestService(_automation!, _stageService!, _stageSkipService!, _stageLayout, _hardStages,
                                    GetTextOcr(), _logger!) { CaptureApLimit = _config.CaptureApLimit }, entry == BaseEntry.Cruise,
                                message =>
                                {
                                    run.Summary.RecordNotice(message);
                                    Dispatcher.InvokeAsync(() => ShowWindowsNotification(message, L.Text("角色要求"), false));
                                }, recoverMain: async (device, token) =>
                                {
                                    if (homeExhausted) return false;
                                    homeExhausted = true;
                                    var recovery = await RecoverQueueHomeAsync(device, token, diagnose: false);
                                    if (recovery.Error is { } error) throw new ConnectionErrorException(error);
                                    homeExhausted = !recovery.Home;
                                    return recovery.Home;
                                },
                                openViaMission: entry == BaseEntry.Mission
                                    ? (device, token) => new MissionEntryService(_adb!, _automation!)
                                        .OpenCharacterRequestsAsync(device, _config, _mainLayout, _missionLayout, token)
                                    : null);
                            // 正常返回前服务已核对列表，个别栏位失败不改变当前页面。
                            baseRoute.AtRequestList();
                            _logger!.Info(L.Format($"本轮承接 {result.Accepted} 个角色要求，已完成 {result.Reported} 个委托。"));
                            foreach (var notice in result.Notices) run.Summary.RecordNotice(notice);
                            failedSubtasks.AddRange(result.FailedRoles);
                            taskSucceeded = result.FailedRoles.Count == 0;
                        }
                        break;

                    case DailyTaskKind.ShopFreeGift:
                    {
                        var purchase = await _shopService!.BuyWithOutcomeAsync(
                            serial,
                            _mainLayout,
                            _shopLayout,
                            ConfigService.ResolvePath(_config.ShopFreeBuyTemplate),
                            ConfigService.ResolvePath(_config.ShopFreeTextTemplate),
                            ConfigService.ResolvePath(_config.ShopConfirmBuyTemplate),
                            ConfigService.ResolvePath(_config.ShopResultCloseTemplate),
                            ConfigService.ResolvePath(_config.DiamondIconTemplate),
                            ct: ct);
                        if (purchase == ShopService.ShopOutcome.ReceiptUnconfirmed)
                        {
                            if (await RecoverTaskAsync(task, L.Text("已提交购买，未确认结果。"), failedSubtasks) is { } stop) return stop;
                            break;
                        }
                        if (purchase == ShopService.ShopOutcome.ConfirmationUnresolved)
                        {
                            // 购买窗口中只允许关闭已确认的弹窗；关闭后再交给主页导航。
                            var reason = L.Text("商店未完成，等待确认已返回主界面。");
                            if (!await _mainScreenNavigator!.IsMainScreenAsync(serial, ct))
                            {
                                if (!await _shopService.TryDismissPurchaseAsync(serial, _shopLayout, ct))
                                {
                                    if (!await _mainScreenNavigator.IsMainScreenAsync(serial, ct))
                                        return await DiagnoseAndStopAsync(task, reason, DailyQueueOutcome.Unsafe);
                                }
                                else await RequireQueueHomeAsync(serial, ct, reason);
                            }
                            failedSubtasks.Add(reason);
                            break;
                        }
                        _logger!.Info(L.Text("商店购物: 完成或已安全略过"));
                        taskSucceeded = true;
                        break;
                    }

                    case DailyTaskKind.ClaimRewards:
                    {
                        taskSucceeded = await ClaimDailyRewardsAsync(serial, rewardPlan, failedSubtasks, ct);
                        break;
                    }

                    case DailyTaskKind.DevelopOnce:
                    {
                        var developResult = await _developService!.ExecuteAsync(serial, CreateDevelopRequest(), ct);
                        // 保持每日任务语义：无可用开发正常跳过，不能用于工厂的产出计数。
                        var shortageReason = developResult.GetBlockedReason();
                        developmentResourcesInsufficient = shortageReason is not null;
                        if (developmentResourcesInsufficient)
                        {
                            if (!await RecoverDevelopmentResourcesAsync(serial, shortageReason!, message => AccountStatusText.Text = message, ct))
                            {
                                AccountStatusText.Text = L.Format($"{shortageReason}，取消或主界面恢复未完成，每日任务已停止。");
                                _logger!.Error(AccountStatusText.Text);
                                return await DiagnoseAndStopAsync(task, AccountStatusText.Text, DailyQueueOutcome.Unsafe);
                            }
                            failedSubtasks.Add(L.Format($"{shortageReason}，已停止本项并继续后续任务"));
                            _logger!.Warn(L.Format($"{shortageReason}，停止开发&强化一次，继续后续每日任务"));
                        }
                        var developOk = developResult is DevelopResult.Completed or DevelopResult.Unavailable;
                        _logger!.Info(L.Format($"开发&强化一次: {(developOk ? L.Text("完成") : L.Text("未完成"))}"));
                        taskSucceeded = developOk;
                        break;
                    }

                    case DailyTaskKind.UpgradeStages:
                    {
                        AccountStatusText.Text = L.Text("执行：强化培育关卡…");
                        var upgradeResult = await _upgradeStagesService!.ExecuteFromMainAsync(
                            serial,
                            _mainLayout,
                            _stageLayout,
                            _upgradeStagesLayout,
                            ct: ct);
                        if (!upgradeResult.Success)
                        {
                            AccountStatusText.Text = L.Format($"强化培育关卡失败：{upgradeResult.Message}");
                            if (await RecoverTaskAsync(task, AccountStatusText.Text, failedSubtasks) is { } stop) return stop;
                            break;
                        }

                        _logger!.Info(L.Text("强化培育关卡完成"));
                        taskSucceeded = true;
                        break;
                    }

                    case DailyTaskKind.LimitedEvent:
                        {
                            DailyQueueOutcome? recoveryStop = null;
                            taskSucceeded = await RunLimitedDailyTaskAsync(serial, task.LimitedEventSelection!, ct, allowAnnouncement,
                                async reason =>
                                {
                                    recoveryStop = await RecoverTaskAsync(task, reason, failedSubtasks);
                                    return !recoveryStop.HasValue;
                                });
                            if (recoveryStop.HasValue) return recoveryStop.Value;
                        }
                        break;

                    case DailyTaskKind.FierceEnemySkip:
                    {
                        var selection = task.FierceEnemySelection ?? throw new InvalidOperationException(L.Text("强敌任务缺少选择"));
                        AccountStatusText.Text = L.Format($"强敌来袭略过：{selection.Unit.Name} / {selection.Difficulty}…");
                        var result = await new FierceEnemySkipService(_automation!, _logger!, GetTextOcr(),
                            confirm => CreateStageSkipService(false, confirm), GetRecognitionEvidence()).ExecuteAsync(serial, _mainLayout,
                                _stageLayout, selection, ct);
                        if (result.Success || result.IsUnavailable) _logger!.Info(result.Message);
                        if (result.IsUnavailable)
                        {
                            AccountStatusText.Text = result.Message;
                            taskSucceeded = result.Success;
                            if (taskSucceeded) run.Summary.RecordNotice(result.Message);
                            else failedSubtasks.Add(result.Message);
                            break;
                        }
                        if (!result.Success)
                        {
                            AccountStatusText.Text = result.Message;
                            if (await RecoverTaskAsync(task, AccountStatusText.Text, failedSubtasks) is { } stop) return stop;
                            break;
                        }
                        taskSucceeded = true;
                        break;
                    }

                    case DailyTaskKind.ConsumeAp:
                    {
                        var chain = apTaskChain ?? throw new InvalidOperationException(L.Text("AP 消耗任务链未初始化"));
                        ApConsumptionView.ApPlanStatusText.Text = L.Format($"开始执行 AP 消耗略过，共 {chain.Count} 个作品…");
                        AccountStatusText.Text = L.Text("执行：消耗AP略过…");
                        DailyQueueOutcome? recoveryStop = null;
                        var apResult = await chain.RunDailyAsync(token => _apConsumptionService!.ExecuteAsync(serial,
                            chain, _mainLayout, _stageLayout, _stagePositions, _hardStages, token), async (reason, _) =>
                        {
                            recoveryStop = await RecoverTaskAsync(task, reason, failedSubtasks);
                            if (recoveryStop.HasValue) return false;
                            return true;
                        }, ct);
                        if (recoveryStop.HasValue) return recoveryStop.Value;
                        ApConsumptionView.ApPlanStatusText.Text = apResult.Message;
                        AccountStatusText.Text = apResult.Success
                            ? L.Text("AP消耗任务链完成")
                            : L.Text("AP消耗任务链完成，但存在失败作品");
                        taskSucceeded = apResult.Success;
                        if (!taskSucceeded && chain.InterruptionReason is { } reason &&
                            await RecoverTaskAsync(task, reason, failedSubtasks) is { } budgetStop)
                            return budgetStop;
                        break;
                    }

                    default:
                        _logger?.Warn(L.Format($"未实现的每日任务类型: {task.Kind}"));
                        break;
                }
            }
            catch (HomeNavigationTimeoutException ex)
            {
                return StopDailyQueue(task, ex.Message, DailyQueueOutcome.Unsafe);
            }
            catch (ConnectionErrorException ex) when (ex.Message == NetworkRecovery.Transient && !homeExhausted)
            {
                if (await RecoverTaskAsync(task, ex.Message, failedSubtasks, ex.Message) is { } stop) return stop;
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                if (await RecoverTaskAsync(task, ex.Message, failedSubtasks) is { } stop) return stop;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecognitionEvidence.MarkFailure(serial);
                throw;
            }
            if (!taskSucceeded && !checkedFailure && !developmentResourcesInsufficient && await _automation!.GlobalScreens.DiagnoseFailureAsync(serial, ct) is { } failure)
            {
                if (await RecoverTaskAsync(task, failure, failedSubtasks, failure) is { } stop) return stop;
                baseRoute.Invalidate();
            }
            run.Record(task, taskSucceeded, string.Join("、", failedSubtasks));
        }

        return DailyQueueOutcome.Completed;
    }
}
