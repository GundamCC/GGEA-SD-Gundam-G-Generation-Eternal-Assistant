namespace GGEA.App.Device;

/// <summary>不能当作截图损坏重试。推图队列保留已核实的进度，但不执行回主页或下一作品。</summary>
internal sealed class GameProcessExitedException(string message) : Exception(message);

/// <summary>仅查询当前推图会话已取得的压力状态，不从识别循环发起额外设备命令。</summary>
internal interface IProgressMemoryStatus
{
    bool IsMemoryTight(string serial);
}
