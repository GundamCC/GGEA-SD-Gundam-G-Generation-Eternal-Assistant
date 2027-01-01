using GGEA.App.Automation;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

/// <summary>推图各入口共用一次出击后的接续规则。只负责观察和恢复，不拥有发送出击的权限。</summary>
internal sealed class ProgressSortieRoute(string serial, SortieFlowService flow, AutoProgressFlowTemplates templates,
    AutoFormationService formation, MainScreenNavigator navigator, Func<ScreenImage, CancellationToken, bool> confirmStage,
    string sortieTemplate, bool allowDownload, bool requireSeriesReward)
{
    internal async Task<SortieFlowResult> ObserveAsync(WorkStageKind kind, bool allowEmpty, bool allowTerrain,
        bool watch, ScreenImage? initialPreparation, CancellationToken ct)
    {
        SortieFlowResult result;
        if (kind is WorkStageKind.Hard or WorkStageKind.Expert && !watch)
        {
            var mainExpert = kind == WorkStageKind.Expert && templates.MainExpertAttempt;
            result = await flow.ExecuteAfterSortieAsync(serial, allowDownload, allowEmpty, false, allowTerrain,
                ct: ct, recoverySortieTemplate: sortieTemplate, forAutoProgress: true,
                eventAttemptHint: templates.MainExpertAttempt && !mainExpert ? null : templates.EventAttemptHint,
                challenge: templates.Challenge, challengeHiddenBattle: templates.ChallengeHiddenBattle,
                mainExpertAttempt: mainExpert);
            result = await flow.ConfirmHardProgressReturnAsync(serial, result, templates.SelectStageTitle, ct,
                confirmSelectedNode: confirmStage, confirmPreparation: formation.IsPreparationPageAsync,
                mainExpertAttempt: mainExpert);
        }
        else
        {
            result = await flow.ExecuteForProgressAsync(serial, allowDownload, allowEmpty, allowTerrain, templates,
                confirmHome: token => navigator.IsMainScreenAsync(serial, token), ct: ct,
                requireSeriesCompleteClose: requireSeriesReward && kind == WorkStageKind.Boss,
                confirmPreparation: formation.IsPreparationPageAsync, confirmSelectedNode: confirmStage,
                watchEntry: watch, initialPreparation: initialPreparation);
        }
        if (result != SortieFlowResult.ProgressPreparationStalled) return result;
        return await flow.VerifyDepartureAsync(serial, navigator, confirmStage, ct);
    }
}
