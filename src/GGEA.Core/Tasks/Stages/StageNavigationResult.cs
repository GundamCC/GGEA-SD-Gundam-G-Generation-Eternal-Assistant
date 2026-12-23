namespace GGEA.App.Tasks;

/// <summary>关卡导航失败原因，调用方可据此决定重试或恢复。</summary>
public enum StageNavigationFailure
{
    None,
    UnsupportedMode,
    WorkNotConfigured,
    InitialLocationFailed,
    /// <summary>进入作品时表示“选择”按钮为暗态；选择 HARD 时表示该关有锁或 NEXT 证据，不可略过。</summary>
    WorkStageLocked,
    TitleNotRecognized,
    SkipNotConfirmed,
    InvalidContext,
    /// <summary>从主界面进入关卡菜单后未确认标题，必须停止整段导航。</summary>
    StageMenuNotRecognized,
    /// <summary>已识别到未通关的普通节点，与标题或编号无法辨认分开处理。</summary>
    NormalStageIncomplete,
}

/// <summary>关卡导航结果，避免用一个无条件 true 掩盖失败阶段。</summary>
public sealed record StageNavigationResult(
    bool Success,
    StageNavigationFailure Failure,
    string Message)
{
    public static StageNavigationResult Ok(string message) =>
        new(true, StageNavigationFailure.None, message);

    public static StageNavigationResult Fail(StageNavigationFailure failure, string message) =>
        new(false, failure, message);
}
