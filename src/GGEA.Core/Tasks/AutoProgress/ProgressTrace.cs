namespace GGEA.App.Tasks;

/// <summary>只传递当前队列的阶段事件。随异步上下文流转，不跨窗口订阅，也不参与业务判断。</summary>
internal static class ProgressTrace
{
#if DEBUG
    private static readonly AsyncLocal<Action<string, string?>?> Sink = new();

    internal static IDisposable Listen(Action<string, string?> sink)
    {
        var previous = Sink.Value;
        Sink.Value = sink;
        return new Subscription(previous);
    }

    private sealed class Subscription(Action<string, string?>? previous) : IDisposable
    {
        public void Dispose() => Sink.Value = previous;
    }
#endif

    [System.Diagnostics.Conditional("DEBUG")]
    internal static void Stage(string phase, string? detail = null)
    {
#if DEBUG
        Sink.Value?.Invoke(phase, detail);
#endif
    }
}
