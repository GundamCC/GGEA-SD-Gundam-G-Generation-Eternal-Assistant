using System.IO;
using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class SortieFlowService
{
    // 标准截图中 AUTO 中央字形围绕实际点击点定位，避免旁边地图的相似图案授权固定坐标点击。
    private static Roi AutoToggleRoi => new(AutoButtonCenter.X - 60, AutoButtonCenter.Y - 35, 120, 70);
    private int _autoEvidenceSlot;
    private static int _speedEvidenceSlot;
    private AutoButtonRecognizer? _battleAutoRecognizer;

    /// <summary>所有刷本入口共用字形与颜色判定，不把未识别到颜色解释成关闭。</summary>
    private AutoButtonRecognizer BattleAutoRecognizer()
    {
        var paths = AutoProgressFlowTemplates.FromDefaults();
        return _battleAutoRecognizer ??= new(_matcher, paths.AutoAll, paths.AutoEnemy, paths.AutoClose);
    }

    /// <summary>配置结果只承认新截图中的蓝色 AUTO；发送点击不代表配置成功。</summary>
    private sealed record AutoConfiguration(ScreenImage Screen, bool Confirmed, bool Acted,
        SortieFlowResult? Terminal = null);

    /// <summary>逐帧纠正 AUTO，最多三次点击；每次操作后先复查，未知、结算或终止画面均不继续切换。</summary>
    private async Task<AutoConfiguration> EnsureAllAutoAsync(string serial, ScreenImage screen,
        AutoButtonRecognizer recognizer, int intervalMs, CancellationToken ct,
        FarmRecoverySession recovery, bool inspection = false)
    {
        var acted = false;
        AutoButtonState? previous = null;
        bool sawEnemy = false;
        int extraFrames = 0;
        int clicks = 0;
        int conflictFrames = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await HandleTerminalStateAsync(serial, screen, ct, recovery) is { } terminal)
                return new(screen, false, acted, terminal);
            if (IsSettlementPage(screen)) return new(screen, false, acted);
            if (!inspection && !recovery.SpeedConfirmed && RecognizeSpeed(screen, ct)?.State == SpeedButtonState.On)
                recovery.SpeedConfirmed = true;
            var auto = recognizer.Recognize(screen, AutoToggleRoi, ct);
            if (auto?.State == AutoButtonState.All)
            {
                recovery.AutoMode.SetConfirmed(true);
                _log.Info("已确认蓝色 AUTO（全部自动），无需继续切换。");
                return new(screen, true, acted);
            }
            // 刷本开场与恢复均不凭首张红色画面点击。恢复首帧可能是动画，允许本次再看两帧。
            var enemy = auto?.State == AutoButtonState.Enemy;
            var unknown = auto is null || auto.State == AutoButtonState.Unknown;
            if (recovery.AutoMode.Confirmed)
            {
                // 低频巡查间隔不能计入持续关闭的时间。只在本次复核中观察同一模式，
                // 期间结算、遮挡或换色都不能用最初的判断点击。
                if (unknown || conflictFrames >= 1 + GameTiming.RecognitionIntervalMs / GameTiming.ConfirmationIntervalMs)
                    return new(screen, false, acted);
                if (!recovery.AutoMode.CanCorrect(auto!.State, ++conflictFrames))
                {
                    await Task.Delay(GameTiming.ConfirmationIntervalMs, ct);
                    screen = await _automation.CaptureSortieScreenAsync(serial, ct);
                    continue;
                }
            }
            else if (enemy && !sawEnemy || inspection && unknown)
            {
                if (extraFrames >= 2) return new(screen, false, acted);
                sawEnemy = enemy;
                extraFrames++;
                await Task.Delay(Math.Clamp(intervalMs, 1, GGEA.App.Automation.GameTiming.ConfirmationIntervalMs), ct);
                screen = await _automation.CaptureSortieScreenAsync(serial, ct);
                continue;
            }
            if (auto is null || auto.State == AutoButtonState.Unknown)
            {
                _log.Info("AUTO 未显示或状态证据不足，不点击；保留等待并在停滞检查时复查。");
                return new(screen, false, acted);
            }
            if (auto.State == previous)
            {
                // 回执成功不等于状态已切换；同态重试交给两分钟恢复，避免延迟生效的点击叠加。
                _log.Warn($"AUTO 点击后仍为 {auto.State}，尚未确认全部自动，不追加盲点。");
                return new(screen, false, acted);
            }
            if (clicks >= 3)
            {
                _log.Warn("AUTO 有限切换后仍未确认蓝色全部自动，保留当前画面，等待停滞检查，不继续连点。");
                return new(screen, false, acted);
            }
            if (!await TryTapAutoAsync(serial, screen, auto, recovery.ForAutoProgress, ct))
                return new(screen, false, acted);
            clicks++;
            sawEnemy = false;
            extraFrames = 0;
            previous = auto.State;
            recovery.AutoMode.SetConfirmed(false);
            acted = true;
            _log.Info($"确认 AUTO 为 {auto.State}，切换一次，等待新截图复查全部自动。");
            await Task.Delay(Math.Max(1, intervalMs), ct);
            screen = await _automation.CaptureSortieScreenAsync(serial, ct);
        }
    }

    private async Task<bool> TryTapAutoAsync(string serial, ScreenImage screen, AutoButtonMatch auto,
        bool forAutoProgress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SaveToggleEvidence(screen, AutoToggleRoi, auto.Match, auto.State.ToString(), "auto", "AUTO", ref _autoEvidenceSlot);
        if (forAutoProgress)
            return await TryTapProgressControlAsync(serial, screen, auto.Match.Region, AutoButtonCenter, "AUTO", ct,
                frame => AutoButtonRecognizer.Classify(frame, auto.Match, auto.State == AutoButtonState.Close) == auto.State);
        await _automation.TapAsync(serial, AutoButtonCenter.X, AutoButtonCenter.Y, ct);
        return true;
    }

    // 推图和刷本只在实际要切换时保存。复用判色原帧，整个速度识别区同时包含双箭头和点击点。
    private async Task<bool> TryTapSpeedAsync(string serial, ScreenImage screen, SpeedButtonMatch speed,
        bool forAutoProgress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SaveToggleEvidence(screen, SpeedButtonRoi(screen), speed.Match, speed.State.ToString(),
            "speed", L.Text("二倍速"), ref _speedEvidenceSlot);
        if (forAutoProgress)
            return await TryTapProgressControlAsync(serial, screen, speed.Match.Region, SpeedButtonCenter, L.Text("二倍速"), ct,
                frame => SpeedButtonRecognizer.Classify(frame, speed.Match) == SpeedButtonState.Off);
        await _automation.TapAsync(serial, SpeedButtonCenter.X, SpeedButtonCenter.Y, ct);
        return true;
    }

    /// <summary>仅保存按钮的原始局部像素；两类证据各轮转六个槽位，磁盘失败不改变操作。</summary>
    private void SaveToggleEvidence(ScreenImage screen, Roi roi, TemplateMatchResult match, string state,
        string folder, string label, ref int slot)
    {
        try
        {
            var pixels = new byte[roi.Width * roi.Height * 4];
            for (var y = 0; y < roi.Height; y++)
                Buffer.BlockCopy(screen.Bgra, ((roi.Y + y) * screen.Width + roi.X) * 4,
                    pixels, y * roi.Width * 4, roi.Width * 4);
            var directory = Path.Combine(GGEA.App.Config.ConfigService.UserDirectory, "logs", folder);
            Directory.CreateDirectory(directory);
            var index = (uint)(Interlocked.Increment(ref slot) - 1) % 6 + 1;
            var path = Path.Combine(directory, $"{folder}-{Environment.ProcessId}-{index}.png");
            File.WriteAllBytes(path, ImageCodec.EncodePng(pixels, roi.Width, roi.Height));
            _log.Info(L.Format($"{label} 切换前局部画面已保存：{path}，状态 {state}，区域 {match.Region}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn(L.Format($"{label} 局部画面保存失败（{ex.GetType().Name}），继续按本帧识别结果处理。"));
        }
    }
}
