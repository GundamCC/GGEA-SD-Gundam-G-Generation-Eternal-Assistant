#if DEBUG
using System.Text.Encodings.Web;
using System.Text.Json;
using GGEA.App.Localization;

namespace GGEA.App.Tasks;

internal sealed class DevelopmentSeriesNotListedException(string message) : Exception(message);

/// <summary>每轮独立保存完整乱序清单，截图先落盘再计通过；停止时仍能区分未运行和已失败。</summary>
internal sealed class DevelopmentPreviewReport
{
    internal sealed class Entry(int number, DevelopmentPreviewCase task)
    {
        public int Number { get; } = number;
        public DevelopmentPreviewCase Task { get; } = task;
        public string Status { get; internal set; } = "pending";
        public string Stage { get; internal set; } = "";
        public string Detail { get; internal set; } = "";
        public string? ObservedSeriesId { get; internal set; }
        public string? ObservedDiagramId { get; internal set; }
        public DevelopmentPreviewPortraits.Hit? Portrait { get; internal set; }
        public string? ConfirmedUnitId => Portrait?.Accepts(Task.Target.UnitId) == true ? Task.Target.UnitId : null;
        public Dictionary<string, string> Screenshots { get; } = [];
        public long ElapsedMs { get; internal set; }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _device;
    private readonly Vision.GameResolution? _resolution;
    internal string DirectoryPath { get; }
    internal int Seed { get; }
    private int RequestCount { get; }
    internal Entry[] Entries { get; }
    internal int Passed => Entries.Count(e => e.Status == "passed");
    internal int Failed => Entries.Count(e => e.Status == "failed");
    internal int NotListed => Entries.Count(e => e.Status == "not-listed");
    private bool _finished;
    internal string? StopReason { get; private set; }
    internal bool AllPassed => _finished && Entries.Length > 0 && Passed == Entries.Length;
    internal string Summary => L.Format($"通过 {Passed}/{Entries.Length}，失败 {Failed}，普通列表无入口 {NotListed}，未完成 {Entries.Length - Passed - Failed - NotListed}。");

    internal DevelopmentPreviewReport(string parent, string device, Vision.GameResolution? resolution, int seed, DevelopmentPreviewCase[] cases)
    {
        (_device, _resolution, Seed) = (device, resolution, seed);
        DirectoryPath = Path.Combine(parent, $"{DateTime.Now:yyyyMMdd-HHmmss}-{seed}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirectoryPath);
        Entries = cases.Select((c, i) => new Entry(i + 1, c)).ToArray();
        RequestCount = cases.Count(c => c.Id.StartsWith("request-", StringComparison.Ordinal));
        Save();
    }

    internal void Screenshot(Entry entry, string stage, byte[] png)
    {
        var unitName = string.Join("_", entry.Task.Target.UnitName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        var name = $"{entry.Number:D3}-{entry.Task.Id}-{unitName}-{stage}.png";
        var path = Path.Combine(DirectoryPath, name);
        File.WriteAllBytes(path + ".tmp", png);
        File.Move(path + ".tmp", path, true);
        entry.Screenshots[stage] = name;
        Save();
    }

    private void Save()
    {
        var path = Path.Combine(DirectoryPath, "results.json");
        var size = _resolution is { } resolution ? new { resolution.Width, resolution.Height } : null;
        var payload = new { Device = _device, Resolution = size, Seed, Total = Entries.Length, RequestCount,
            BaselineCount = Entries.Length - RequestCount, Passed, Failed, NotListed, AllPassed,
            Finished = _finished, StopReason, Incomplete = Entries.Length - Passed - Failed - NotListed, Entries };
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(payload, Json));
        File.Move(path + ".tmp", path, true);
    }

    internal void Stop(string reason)
    {
        StopReason = reason;
        Save();
    }

    internal async Task RunAsync(Func<Entry, CancellationToken, Task> probe, Func<Entry, CancellationToken, Task<bool>> returnToList,
        Action<string> progress, CancellationToken ct, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        foreach (var entry in Entries)
        {
            ct.ThrowIfCancellationRequested();
            entry.Status = "running";
            Save();
            progress($"[{entry.Number}/{Entries.Length}] {entry.Task.Source} · {entry.Task.SeriesName} · {entry.Task.Target.UnitName}");
            var started = clock.GetTimestamp();
            try
            {
                await DevelopmentSearchBudget.RunAsync(async token =>
                {
                    await probe(entry, token);
                    if (entry.ObservedSeriesId != entry.Task.Target.SeriesId || entry.ObservedDiagramId != entry.Task.DiagramId ||
                        entry.ConfirmedUnitId is null || !entry.Screenshots.ContainsKey("preview") ||
                        !entry.Screenshots.Keys.Any(k => k.StartsWith("map-", StringComparison.Ordinal)) ||
                        !entry.Screenshots.Keys.Any(k => k.StartsWith("detail-", StringComparison.Ordinal)))
                        throw new InvalidOperationException(L.Text("缺少目标头像或开发页面截图。"));
                    return true;
                }, ct, clock);
                entry.Status = "passed";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { entry.Status = "cancelled"; throw; }
            catch (DevelopmentSeriesNotListedException ex) { entry.Status = "not-listed"; entry.Detail = ex.Message; }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
            {
                entry.Status = "failed";
                entry.Detail = ex.Message;
            }
            finally { entry.ElapsedMs = (long)clock.GetElapsedTime(started).TotalMilliseconds; Save(); }
            var verdict = entry.Status switch { "passed" => L.Text("通过"), "not-listed" => L.Text("普通列表无入口"), _ => L.Text("失败") };
            progress($"[{entry.Number}/{Entries.Length}] {entry.Task.Target.UnitName} · {verdict} {entry.Detail} {Summary}");
            ct.ThrowIfCancellationRequested();
            if (!await returnToList(entry, ct))
            {
                var reason = L.Text("未能确认返回开发作品列表，剩余项目保留为未运行。");
                Stop(reason);
                throw new InvalidOperationException(reason);
            }
        }
        _finished = true;
        Save();
    }
}
#endif
