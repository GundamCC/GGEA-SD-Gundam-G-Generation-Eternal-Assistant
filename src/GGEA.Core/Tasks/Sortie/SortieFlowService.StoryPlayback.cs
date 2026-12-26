using System.IO;
using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class SortieFlowService
{
    /// <summary>每次挑战出击单独记录已发送的操作。首次提示可以在下载前或下载后出现。</summary>
    private sealed class StoryPlaybackDialog(string title)
    {
        internal readonly TemplateImages Title = new(title, includeLowResolution: true);
        internal long? Deadline;
        internal bool SwitchSent, CheckSent, Submitted, Closed;
        internal string Observation = "已识别弹窗，等待故事播放开关";

        internal static StoryPlaybackDialog? Create(bool challenge)
        {
            if (!challenge) return null;
            var path = ConfigService.ResolvePath("resources/templates/stage/sortie/story_playback_title.png");
            return File.Exists(path) ? new(path) : null;
        }
    }

    /// <summary>只有主线挑战的故事设定可以改动这两个控件。每帧最多一次操作，旧帧不能把开关切回去。</summary>
    private async Task<bool> HandleStoryPlaybackAsync(string serial, ScreenImage screen,
        StoryPlaybackDialog? dialog, int pollIntervalMs, CancellationToken ct)
    {
        if (dialog is null || dialog.Closed || screen.Width != 1920 || screen.Height != 1080) return false;
        // 进入时用标题定位。提交后第一张已离开弹窗的截图交还原流程，不能丢失下载或开场提示。
        if (dialog.Deadline is null || dialog.Submitted)
        {
            if (!dialog.Title.MatchesTitle(screen, new(790, 190, 340, 90), StageSortieTemplateThreshold, ct))
            {
                dialog.Closed = dialog.Submitted;
                return false;
            }
            dialog.Deadline ??= Environment.TickCount64 + GameTiming.RecognitionTimeoutMs;
        }

        if (Environment.TickCount64 >= dialog.Deadline)
        {
            await _automation.RecognitionEvidence.SaveContextAsync("challenge-story-playback", serial, screen,
                new { step = "故事播放设定", dialog.Observation, dialog.SwitchSent, dialog.CheckSent, dialog.Submitted });
            _log.Warn($"主线挑战「故事播放设定」等待超时，最后观察：{dialog.Observation}");
            throw new TimeoutException(L.Text("主线挑战「故事播放设定」超时，未能确认 OFF、勾选状态或弹窗关闭，已停止本关。"));
        }

        if (!dialog.Submitted)
        {
            const string toggle = "resources/templates/stage/event/limited_time_event/medal_settings_animation_";
            const string box = "resources/templates/develop/button/warning_";
            var off = ReadOption(toggle + "off.png", toggle + "on.png", new(1150, 390, 300, 130));
            dialog.Observation = off is null ? "未辨明 ON/OFF" : "仍为 ON，等待 OFF";
            if (off is { Desired: false } && !dialog.SwitchSent && !dialog.CheckSent)
            {
                await Tap(off.Value.Button, "故事播放切换为 OFF");
                dialog.SwitchSent = true;
            }
            else if (off is { Desired: true })
            {
                var check = ReadOption(box + "checked.png", box + "unchecked.png", new(720, 530, 130, 120));
                dialog.Observation = check?.Desired switch
                {
                    true => "已确认 OFF 和勾选，等待可用的确定按钮",
                    false => "已确认 OFF，等待勾选生效",
                    null => "已确认 OFF，未辨明勾选状态"
                };
                if (check is { Desired: false } && !dialog.CheckSent)
                {
                    await Tap(check.Value.Button, "勾选「不要再次显示此内容」");
                    dialog.CheckSent = true;
                }
                else if (check is { Desired: true } && _progressButtons.MatchBlueLabel(screen,
                    "resources/templates/common/button_confirm.png", new(945, 765, 415, 170), StageSortieTemplateThreshold, ct) is { } confirm)
                {
                    await Tap(confirm, "已确认 OFF 和勾选状态，点击确定");
                    dialog.Submitted = true;
                    dialog.Observation = "已点击确定，等待弹窗关闭";
                }
            }
        }
        // 不额外增加外层的轮询间隔，长间隔在处理弹窗期间缩短到确认间隔。
        await Task.Delay(Math.Clamp(pollIntervalMs, 1, GameTiming.ConfirmationIntervalMs), ct);
        return true;

        // 深灰色未选框可能与纯色背景相似，除了像素分数还要校验勾形纹理。
        (bool Desired, TemplateMatchResult Button)? ReadOption(string desired, string other, Roi area)
        {
            TemplateMatchResult? Find(string path) => TemplateFallback.Match(path, file =>
                WorkLogoVision.MatchControlTemplate(_matcher, screen, _templateImages.Load(file),
                    area, StageSortieTemplateThreshold, false, ct), ct);
            var yes = Find(desired);
            var no = Find(other);
            if (yes is not null && no is not null && Math.Abs(yes.Confidence - no.Confidence) < .01) return null;
            if (yes is not null && (no is null || yes.Confidence > no.Confidence)) return (true, yes);
            return no is null ? null : (false, no);
        }

        async Task Tap(TemplateMatchResult button, string action)
        {
            await _automation.TapAsync(serial, button.CenterX, button.CenterY, ct);
            _log.Info($"主线挑战「故事播放设定」：{action} ({button.CenterX},{button.CenterY})");
        }
    }
}
