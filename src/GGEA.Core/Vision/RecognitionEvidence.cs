using System.IO;
using GGEA.App.IO;
using System.IO.Compression;
using System.Text.Json;
using GGEA.App.Logging;

namespace GGEA.App.Vision;

/// <summary>同一帧实际使用的模板与匹配结果；低于阈值的候选仅用于诊断，不用于点击。</summary>
internal sealed record RecognitionCandidate(string Name, byte[] Png, int Width, int Height, Roi Roi, double Threshold, TemplateMatchResult? Best);

/// <summary>纯观察携带的原始帧与候选；由等待流程在真正超时后决定是否保存，不含执行副作用。</summary>
internal sealed record RecognitionFrame(string Serial, byte[] Png, ScreenImage Screen, RecognitionCandidate[] Candidates);

/// <summary>识别流程提供的固定名称附件；只写入本地诊断包，不接受外部路径。</summary>
internal sealed record RecognitionAttachment(string Name, byte[] Bytes);

/// <summary>将识别失败证据保存为本地 ZIP；每类一分钟一次，最多五个固定槽位，不上传画面。</summary>
public sealed partial class RecognitionEvidence
{
    private readonly string _directory;
    private readonly IGgeaLog _log;
    // 同一进程同一目录必须共享锁、限频和轮转状态，导航器重建不能从槽位一覆盖别的流程。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, EvidenceState> States =
        new(FileSystemPaths.Comparer);
    private readonly EvidenceState _state;

    /// <summary>目录拥有轮转状态，实例只负责提交证据。</summary>
    private sealed class EvidenceState
    {
        public readonly object Gate = new();
        public readonly Dictionary<string, DateTime> LastSaved = new();
        public int Slot;
    }

    /// <summary>以规范化目录共享状态，使不同流程与重建实例遵守同一五槽位上限。</summary>
    public RecognitionEvidence(string directory, IGgeaLog log)
    {
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _log = log;
        _state = States.GetOrAdd(_directory, _ => new EvidenceState());
    }

    /// <summary>保存流程最后观察到的帧，不为取证再次截图或复用上一次流程的状态。</summary>
    internal Task SaveAsync(string kind, RecognitionFrame frame, object? context = null)
        => Task.Run(() => Save(kind, frame.Serial, frame.Png, frame.Screen, frame.Candidates, context));

    /// <summary>等待文件写入结束，不另行截图；保存失败不改变业务识别结果。</summary>
    internal Task SaveAsync(string kind, string serial, byte[] png, ScreenImage screen, params RecognitionCandidate[] candidates)
        => Task.Run(() => Save(kind, serial, png, screen, candidates));

    /// <summary>特征识别保留自己的计数与阶段，不把 SIFT 内点数伪装成模板置信度。</summary>
    internal Task SaveContextAsync(string kind, string serial, ScreenImage screen, object context,
        params RecognitionAttachment[] attachments)
        => Task.Run(() => Save(kind, serial, null, screen, [], context, attachments));

    /// <summary>首次失败立即落盘。后续故障保留独立子目录，恢复结束只补充本包时间线，不占用新槽位。</summary>
    private void Save(string kind, string serial, byte[]? png, ScreenImage? screen, RecognitionCandidate[] candidates,
        object? context = null, RecognitionAttachment[]? attachments = null, Incident? closing = null)
    {
        lock (_state.Gate)
        {
            var timeline = closing is null ? Current(serial) : null;
            if (timeline?.Directory != _state) timeline = null;
            var key = kind + "|" + serial;
            var now = DateTime.UtcNow;
            if (closing?.File.Generation is null)
            {
                if (_state.LastSaved.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(1))
                {
                    timeline?.MarkThrottled();
                    return;
                }
                _state.LastSaved[key] = now; // 写入失败同样限频，避免磁盘异常时反复阻塞识图。
            }
            string? temporary = null;
            try
            {
                png ??= ImageCodec.EncodePng(screen!.Bgra, screen.Width, screen.Height);
                var incident = closing ?? timeline?.Failure(kind, png);
                var file = incident?.File;
                bool append = file?.Generation is not null;
                int generation = file?.Generation ?? _state.Slot;
                if (_state.Slot - generation > 5) return; // 此槽位已属于另一次故障。

                Directory.CreateDirectory(_directory);
                var path = Path.Combine(_directory, $"recognition-{Environment.ProcessId}-{generation % 5 + 1}.zip");
                temporary = path + ".tmp";
                if (append)
                {
                    if (!File.Exists(path) || closing is null && file!.Extra >= 4) return;
                    File.Copy(path, temporary, overwrite: true);
                }
                // 业务可能直到恢复中才第一次提交专项证据。保留恢复前的原图作为主图。
                bool prepend = !append && incident is not null && !ReferenceEquals(incident.First, png);
                using (var stream = new FileStream(temporary, append ? FileMode.Open : FileMode.Create, FileAccess.ReadWrite))
                using (var zip = new ZipArchive(stream, append ? ZipArchiveMode.Update : ZipArchiveMode.Create))
                {
                    if (prepend)
                    {
                        var first = incident!.First;
                        WriteObservation(zip, "", "recovery-" + incident.TaskKey, serial, now, first,
                            ImageCodec.DecodePng(first), [], null, null);
                    }
                    if (!append || closing is null)
                    {
                        // 没有业务专属诊断时，仅在恢复结束后解码一次已缓存的真实帧，补出原格式的尺寸信息。
                        screen ??= ImageCodec.DecodePng(png);
                        var prefix = append || prepend ? $"followup-{file!.Extra + 1}/" : "";
                        WriteObservation(zip, prefix, kind, serial, now, png, screen, candidates, context, attachments);
                    }
                    if (incident is not null) WriteTimeline(zip, incident, append);
                }
                File.Move(temporary, path, overwrite: true);
                if (!append)
                {
                    if (file is not null) file.Generation = generation;
                    if (prepend) file!.Extra++;
                    _state.Slot++;
                }
                else if (closing is not null) return;
                else file!.Extra++;
                _log.Warn($"识图失败证据已保存: {path}（{kind}，包含实际游戏画面与模板，仅本地保存；反馈前请检查隐私内容）");
            }
            catch (Exception ex)
            {
                // 不把包含路径或截图内容的异常正文写入普通日志。
                _log.Warn($"识图失败证据保存失败: {ex.GetType().Name}；原识别结果保持不变");
            }
            finally
            {
                try { if (temporary is not null && File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void WriteObservation(ZipArchive zip, string prefix, string kind, string serial, DateTime now,
        byte[] png, ScreenImage screen, RecognitionCandidate[] candidates, object? context,
        RecognitionAttachment[]? attachments)
    {
        Write(zip, prefix + "frame.png", png);
        for (var index = 0; index < candidates.Length; index++)
            Write(zip, prefix + $"template-{index}.png", candidates[index].Png);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "frame.png", "diagnostic.json",
            "before-click.png", "after-click.png", "first-failure.png", "recovery.png", "final.png", "actions.json", "task.log" };
        for (var index = 0; index < candidates.Length; index++) names.Add($"template-{index}.png");
        foreach (var attachment in attachments ?? [])
        {
            if (Path.GetFileName(attachment.Name) != attachment.Name ||
                attachment.Name.Contains('\\') || attachment.Name.Contains('/') ||
                !names.Add(attachment.Name))
                throw new InvalidDataException("Invalid evidence attachment name");
            Write(zip, prefix + attachment.Name, attachment.Bytes);
        }
        // 核心程序集有独立身份；诊断记录启动宿主的产品版本，不能误报为核心库版本。
        var metadata = new
        {
            utc = now, kind, serial, version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(),
            width = screen.Width, height = screen.Height,
            note = context is null
                ? "流程超时前的原始观察帧；小区域精确搜索，大区域未达阈值时执行原图复查。低分候选仅为已评估位置中的最佳结果，不保证全局最优，不用于点击；空候选表示无有效搜索结果。"
                : "失败阶段最后一次实际观察帧；context 记录本流程的判定信息。诊断内容不授权点击。",
            context,
            candidates = candidates.Select((c, i) => new { c.Name, templateFile = $"template-{i}.png", c.Width, c.Height, configuredRoi = c.Roi, c.Threshold, best = c.Best,
                accepted = c.Best is not null && c.Best.Confidence >= c.Threshold })
        };
        Write(zip, prefix + "diagnostic.json", JsonSerializer.SerializeToUtf8Bytes(metadata, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>写入指定 ZIP 条目，所有文件名均由程序固定生成。</summary>
    private static void Write(ZipArchive zip, string name, byte[] bytes)
    {
        // PNG 已压缩，关键帧直接入包。失败恢复结束后更新 ZIP 时不再重复压缩整幅截图。
        using var output = zip.CreateEntry(name, name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            ? CompressionLevel.NoCompression : CompressionLevel.Fastest).Open();
        output.Write(bytes);
    }
}
