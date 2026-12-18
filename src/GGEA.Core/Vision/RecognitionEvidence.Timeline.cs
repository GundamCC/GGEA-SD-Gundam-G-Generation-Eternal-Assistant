using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace GGEA.App.Vision;

public sealed partial class RecognitionEvidence
{
    // 仅跟随当前异步任务。设备、任务或诊断目录切换后，旧帧不能进入另一份诊断。
    private static readonly AsyncLocal<Timeline?> Active = new();

    /// <summary>由持有设备执行权的业务作用域创建。按任务隔离，退出时等待本次故障落盘并释放图像引用。</summary>
    internal IAsyncDisposable BeginTask(string serial, string taskKey)
    {
        var task = new Timeline(this, Active.Value, serial, SafeKey(taskKey));
        Active.Value = task;
        return task;
    }

    private static Timeline? Current(string serial) => Active.Value is { } task && task.Serial == serial ? task : null;

    // 日志只收录固定任务键、动作、坐标和时间，不复制异常正文、设备标识、命令行或窗口日志。
    private static string SafeKey(string key) =>
        key.Length is > 0 and <= 48 && char.IsAsciiLetter(key[0]) &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? key : "task";

    /// <summary>借用设备已经归一化的只读 PNG，不另取帧、不解码，也不保存持续录像。</summary>
    internal static void Observe(string serial, byte[] png) => Current(serial)?.Frame(png);
    internal static void Tap(string serial, int x, int y) => Input(serial, "tap", x, y);
    internal static void Input(string serial, string action, int x, int y) => Current(serial)?.Input(action, x, y);
    internal static void BeginRecovery(string serial) => Current(serial)?.BeginRecovery();
    internal static void EndRecovery(string serial, bool recovered) => Current(serial)?.EndRecovery(recovered);
    internal static void MarkFailure(string serial) => Current(serial)?.MarkFailure();

    private sealed record Entry(DateTime Utc, string Event, int? X = null, int? Y = null);

    // 仅在目录写锁下访问。世代号避免迟到的恢复结果覆盖已经轮转给其它任务的 ZIP。
    private sealed class Archive
    {
        internal int? Generation;
        internal int Extra;
    }

    // 失败瞬间的三帧冻结，后续只替换恢复帧、最后一帧和操作列表。
    private sealed record Incident(Archive File, string TaskKey, byte[] First, byte[]? Before, byte[]? After)
    {
        internal byte[]? Recovery { get; set; }
        internal byte[]? Final { get; set; } = First;
        internal Entry[] Actions { get; set; } = [];
    }

    /// <summary>每个任务仅保留一次输入的前后帧和一个尚未收束的故障。目录写锁持有期间不得同步等待写盘。</summary>
    private sealed class Timeline(RecognitionEvidence owner, Timeline? parent, string serial, string taskKey) : IAsyncDisposable
    {
        internal string Serial => serial;
        internal EvidenceState Directory => owner._state;
        private readonly object _sync = new();
        private readonly Queue<Entry> _entries = new();
        private byte[]? _last, _before, _after;
        private bool _awaitingAfter, _recovering, _disposed, _throttled;
        private Incident? _incident;
        private Task _flush = Task.CompletedTask;

        private void Add(string name, int? x = null, int? y = null)
        {
            if (_entries.Count == 32) _entries.Dequeue();
            _entries.Enqueue(new(DateTime.UtcNow, name, x, y));
        }

        internal void Frame(byte[] png)
        {
            lock (_sync)
            {
                if (_disposed) return;
                // 1920×1080 RGBA 即使无压缩也小于上限。不把异常大帧长期挂在任务上。
                _last = png.Length is > 0 and <= 10 * 1024 * 1024 ? png : null;
                if (_awaitingAfter)
                {
                    _after = _last;
                    _awaitingAfter = false;
                }
                if (_recovering && _incident is not null && _last is not null)
                {
                    _incident.Recovery ??= _last;
                    _incident.Final = _last;
                }
            }
        }

        internal void Input(string action, int x, int y)
        {
            lock (_sync)
            {
                if (_disposed) return;
                // 未知输入仅记录坐标，避免以后扩展动作时把参数或按键内容带入日志。
                Add(action is "tap" or "guardedTap" or "swipe" or "drag" or "pinch" or "key" or "back"
                    ? action : "input", x, y);
                _before = _incident is null ? _last : null;
                _last = _after = null;
                _awaitingAfter = _incident is null;
            }
        }

        internal Incident? Failure(string kind, byte[] frame)
        {
            lock (_sync)
            {
                if (_disposed) return null;
                Add("failure." + SafeKey(kind));
                _incident ??= new(new Archive(), taskKey, frame, _before, _after);
                _incident.Final = frame;
                return _incident with { Actions = _entries.ToArray() };
            }
        }

        internal void MarkThrottled()
        {
            // 同类故障已经限频时，恢复流程不能再借用另一个类别重复写入。
            lock (_sync) _throttled = true;
        }

        // 独立任务异常退出时可能没有专门的识别器取证。不能把点击前的旧帧冒充动作失败现场。
        internal void MarkFailure()
        {
            lock (_sync)
            {
                if (_disposed || _throttled || _last is null) return;
                _incident ??= new(new Archive(), taskKey, _last, _before, _after);
                Add("task.failed");
            }
        }

        internal void BeginRecovery()
        {
            lock (_sync)
            {
                if (_disposed || _recovering) return;
                // 优先使用业务已保存的失败帧。无专项证据时只能使用发起恢复前真正取得的最后一帧。
                if (!_throttled && _last is not null) _incident ??= new(new Archive(), taskKey, _last, _before, _after);
                Add("recovery.start");
                _recovering = true;
            }
        }

        internal void EndRecovery(bool? recovered)
        {
            lock (_sync)
            {
                if (_disposed || !_recovering) return;
                _recovering = false;
                _throttled = false;
                Add(recovered switch { true => "recovery.success", false => "recovery.failed", _ => "recovery.interrupted" });
                Finish();
            }
        }

        private void Finish()
        {
            if (_incident is not { } incident) return;
            _incident = null;
            incident.Actions = _entries.ToArray();
            _entries.Clear();
            _before = _after = null;
            _awaitingAfter = false;
            // 在此处冻结结果。即便随后继续处理其它栏目，也不会把正常画面当成这次恢复的最终现场。
            var write = Task.Run(() => owner.Save("recovery-" + taskKey, serial, incident.First, null, [], closing: incident));
            _flush = _flush.IsCompletedSuccessfully ? write : Task.WhenAll(_flush, write);
        }

        public ValueTask DisposeAsync()
        {
            // 同步恢复父级 AsyncLocal，防止返回调用方时继续沿用本任务。
            if (ReferenceEquals(Active.Value, this)) Active.Value = parent;
            lock (_sync)
            {
                if (_disposed) return new(_flush);
                if (_recovering) EndRecovery(null);
                else if (_incident is not null)
                {
                    Add("task.end");
                    Finish();
                }
                _disposed = true;
                _last = _before = _after = null;
                return new(_flush);
            }
        }
    }

    private static void WriteTimeline(ZipArchive zip, Incident incident, bool append)
    {
        void Replace(string name, byte[]? content)
        {
            if (append) zip.GetEntry(name)?.Delete();
            if (content is not null) Write(zip, name, content);
        }

        if (!append)
        {
            if (incident.Before is not null) Write(zip, "before-click.png", incident.Before);
            if (incident.After is not null) Write(zip, "after-click.png", incident.After);
            Write(zip, "first-failure.png", incident.First);
        }
        Replace("recovery.png", incident.Recovery);
        Replace("final.png", incident.Final);
        Replace("actions.json", JsonSerializer.SerializeToUtf8Bytes(incident.Actions));
        var lines = incident.Actions.Select(e => $"{e.Utc:O} {incident.TaskKey} {e.Event}" +
            (e.X is null ? "" : $" ({e.X},{e.Y})"));
        Replace("task.log", Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, lines)));
    }
}
