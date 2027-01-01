using GGEA.App.Automation;
using GGEA.App.Localization;
using GGEA.App.Vision;

namespace GGEA.App.Tasks;

public sealed partial class SortieFlowService
{
    /// <summary>
    /// 战中对话自动结束时，MENU 原位会立即换成二倍速。只借用输入必经的设备预检帧否决旧操作，
    /// 不再取图、搜索模板或重定位。取消后交还轮询，不能记成已打开菜单或已切换模式。
    /// </summary>
    private async Task<bool> TryTapProgressControlAsync(string serial, ScreenImage original, Roi area,
        (int X, int Y) point, string label, CancellationToken ct, Func<ScreenImage, bool>? modeUnchanged = null)
    {
        var sent = await _automation.TryTapNavigationAsync(serial, point.X, point.Y,
            Environment.TickCount64 + GameTiming.RecognitionIntervalMs,
            frame => SameControlContent(original, frame, area) && (modeUnchanged?.Invoke(frame) ?? true), ct);
        if (!sent)
            _log.Info(L.Format($"自动推图点击前{label}已变化或操作已过期，已取消本次点击，重新识别当前画面。"));
        return sent;
    }

    // 只比较中央笔画和空隙，允许半透明底色和呼吸光变化。MENU 换成灰色双箭头时底色
    // 仍然接近，须保留笔画差异。用 RGB 均方根色差，避免少量高反差变化被平均亮度抵消。
    private static bool SameControlContent(ScreenImage original, ScreenImage current, Roi area)
    {
        if (original.Width != current.Width || original.Height != current.Height ||
            area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0 ||
            area.X + area.Width > current.Width || area.Y + area.Height > current.Height) return false;
        const double maxRms = 0.15 * 255;
        var remaining = area.Width * area.Height * 3 * maxRms * maxRms;
        for (var y = area.Y; y < area.Y + area.Height; y++)
        for (var x = area.X; x < area.X + area.Width; x++)
        {
            var offset = (y * original.Width + x) * 4;
            for (var i = offset; i < offset + 3; i++)
            {
                var diff = original.Bgra[i] - current.Bgra[i];
                remaining -= diff * diff;
            }
            if (remaining < 0) return false;
        }
        return true;
    }
}
