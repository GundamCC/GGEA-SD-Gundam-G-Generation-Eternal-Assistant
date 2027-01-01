using GGEA.App.Config;

namespace GGEA.App.Vision;

/// <summary>作品 Logo 的真实屏幕位置；作品 ID 来自配置，不由文件名排序推断。</summary>
public sealed record WorkLogoMatch(int WorkId, double Confidence, Roi Bounds)
{
    public int X => Bounds.X + Bounds.Width / 2;
    public int Y => Bounds.Y + Bounds.Height / 2;
}

/// <summary>一张截图的识别结果，标题与选择按钮必须在同一帧内同时成立。</summary>
public sealed record WorkLogoObservation(
    bool TargetTitleVisible,
    TemplateMatchResult? SelectButton,
    bool SelectClosed,
    bool MainStageVisible,
    IReadOnlyList<WorkLogoMatch> Works)
{
    /// <summary>本次观察的原始截图，供同帧继续提示识别与失败取证；不跨轮复用。</summary>
    public byte[]? ScreenshotPng { get; init; }
    // 只在本次画布观察内交给导航层，不缓存到下一次扫描。
    internal ScreenImage? Screen { get; init; }
    /// <summary>仅用于本帧诊断的候选分数和素材状态，不参与导航点击授权。</summary>
    public string? Diagnostic { get; init; }
    /// <summary>普通地图左下角切换到挑战的入口；不得当作已进入挑战的凭证。</summary>
    public TemplateMatchResult? ChallengeButton { get; init; }
    /// <summary>挑战地图的反向入口和作品详情页的模式标记分别校验。</summary>
    public bool StoryVisible { get; init; }
    public bool ChallengeOverviewVisible { get; init; }
}

/// <summary>隔离截图和识图，使导航恢复可用确定性的页面序列验证。</summary>
public interface IWorkLogoVision
{
    Task<WorkLogoObservation> ObserveAsync(string serial, HardStageEntry target,
        IReadOnlyList<HardStageEntry> works, CancellationToken ct);

    /// <summary>沿用旧实现时没有模式证据，导航器不会授权操作。新识别器可在挑战地图继续定位作品。</summary>
    Task<WorkLogoObservation> ObserveChallengeAsync(string serial, HardStageEntry target,
        IReadOnlyList<HardStageEntry> works, CancellationToken ct) => ObserveAsync(serial, target, works, ct);
}
