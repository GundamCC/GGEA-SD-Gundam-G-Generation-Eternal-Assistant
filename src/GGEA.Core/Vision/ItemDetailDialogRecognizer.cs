using System.IO;
using GGEA.App.Config;

namespace GGEA.App.Vision;

/// <summary>一次结算或回主页中的道具详情。遮罩还在时拦住背景操作，同一轮只允许关闭一次。</summary>
internal sealed class ItemDetailDialogRecognizer
{
    private const string TitlePath = "resources/templates/dialog/item_detail_title.png";
    private readonly string _closePath = ConfigService.ResolvePath("resources/templates/common/close.png");
    private readonly StageEntryButtonRecognizer _buttons = new();
    private readonly Lazy<TemplateImages?> _title = new(() => File.Exists(ConfigService.ResolvePath(TitlePath))
        ? new TemplateImages(TitlePath, includeLowResolution: true) : null);
    private bool _waitingForClose;
    private bool _closeIssued;

    /// <summary>返回 null 表示没有遮罩。刚入场时标题可能先于关闭出现，只把等待资格带到下一帧，绝不沿用旧坐标。</summary>
    internal sealed record Observation(TemplateMatchResult? Close);

    internal Observation? Observe(ScreenImage screen, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (screen.Width != 1920 || screen.Height != 1080 || _title.Value is not { } title) return null;
        var visible = title.MatchesTitle(screen, new(830, 190, 260, 94), .90, ct);
        if (_closeIssued) return visible ? new(Close: null) : null;
        if (!visible && !_waitingForClose) return null;
        // 标准略过的取消和执行也在这一行。只认中间单按钮的完整外框及「关闭」字形。
        var close = File.Exists(_closePath)
            ? _buttons.Match(screen, _closePath, new(740, 760, 440, 180), .90, ct) : null;
        _waitingForClose = visible && close is null;
        _closeIssued = close is not null;
        return visible || close is not null ? new(close) : null;
    }
}
