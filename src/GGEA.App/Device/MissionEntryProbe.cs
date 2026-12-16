using GGEA.App.Automation;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Tasks;
using GGEA.App.UI;

namespace GGEA.App.Device;

/// <summary>开发工具允许从关卡菜单返回主页，并在确认使命页后停止。</summary>
internal sealed class MissionEntryProbe(IAdbService adb, AutomationService automation)
{
    internal async Task<string> OpenAsync(string serial, AppConfig config, UiLayout home, UiLayout mission,
        CancellationToken ct)
    {
        var result = await new MissionEntryService(adb, automation).OpenAsync(serial, config, home, mission,
            allowStageReturn: true, ct);
        return result switch
        {
            MissionEntryService.Result.Mission => L.Text("已确认使命页"),
            MissionEntryService.Result.HomeNotConfirmed => L.Text("未确认游戏主页"),
            _ => L.Text("未确认使命页")
        };
    }
}
