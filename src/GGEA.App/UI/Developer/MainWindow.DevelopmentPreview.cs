#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using GGEA.App.Localization;
using GGEA.App.Tasks;

namespace GGEA.App.UI;

public partial class MainWindow
{
    private CancellationTokenSource? _previewCts;
    private string? _previewDirectory;
    internal DevelopmentPreviewScope SelectedPreviewScope => DevelopmentPreviewBaselines.IsSelected ? DevelopmentPreviewScope.Baselines :
        DevelopmentPreviewCombined.IsSelected ? DevelopmentPreviewScope.Combined : DevelopmentPreviewScope.Requests;

    private void ConnectDevelopmentPreview()
    {
        DevelopmentPreviewPanel.Visibility = Visibility.Visible;
        DevelopmentPreviewSeed.Text = DateTime.Today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        DevelopmentPreviewStart.Click += async (_, _) => await RunWindowTaskAsync(RunDevelopmentPreviewAsync);
        DevelopmentPreviewFiles.Click += (_, _) =>
        {
            if (Directory.Exists(_previewDirectory))
                Process.Start(new ProcessStartInfo(_previewDirectory) { UseShellExecute = true });
        };
    }

    private async Task RunDevelopmentPreviewAsync()
    {
        if (_previewCts is not null) { _previewCts.Cancel(); UpdateBusyState(); return; }
        if (!int.TryParse(DevelopmentPreviewSeed.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
        {
            DevelopmentPreviewStatus.Text = L.Text("请输入整数作为乱序种子。");
            return;
        }
        var scope = SelectedPreviewScope;
        using var lease = TryBeginExecution();
        if (lease is null) return;
        if (_automation is null || _logger is null) { DevelopmentPreviewStatus.Text = L.Text("请先连接并选择模拟器。"); return; }
        var serial = await GetOnlineTaskSerialAsync(lease, DevelopmentPreviewStatus, _windowTasks.Token);
        if (serial is null) return;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_windowTasks.Token);
        _previewCts = owner;
        DevelopmentPreviewStart.Content = L.Text("中止验证");
        UpdateBusyState();
        DevelopmentPreviewReport? report = null;
        void Progress(string message)
        {
            _logger.Info(message);
            Dispatcher.Invoke(() => DevelopmentPreviewStatus.Text = message);
        }
        try
        {
            var device = await CheckDeviceCompatibilityAsync(serial, owner.Token);
            if (device is not { IsCompatible: true }) { DevelopmentPreviewStatus.Text = L.Text("设备画面不兼容，已停止，请检查设备状态。"); return; }
            var cases = DevelopmentRequestIndex.PreviewCases(seed, scope);
            report = new(Path.Combine(Updates.UpdateLauncher.UserRoot, "logs", "development-preview"), serial,
                new Vision.GameResolution(device.Width, device.Height), seed, cases);
            _previewDirectory = report.DirectoryPath;
            DevelopmentPreviewFiles.IsEnabled = true;
            // 验证范围只决定执行队列。预览仍须与完整基准头像库比对，防止缩小队列后相似机体误过。
            using var portraits = new DevelopmentPreviewPortraits(DevelopmentRequestIndex.BaselineUnitIds);
            var runner = new DevelopmentPreviewRunner(_automation, _logger, serial, CreateDevelopRequest(), report, portraits);
            Progress(L.Format($"开始开发预览验证，共 {cases.Length} 项，种子 {seed}。"));
            await runner.StartAtListAsync(token => EnsureMainScreenAsync(serial, token), owner.Token);
            await Task.Run(() => report.RunAsync(runner.ProbeAsync, runner.ReturnToListAsync, Progress, owner.Token), owner.Token);
            Progress(report.Summary + (report.AllPassed ? L.Text("本轮达到 100%。") : L.Text("本轮未达到 100%。")));
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
        {
            report?.Stop(L.Text("开发预览验证已中止。"));
            Progress(L.Text("开发预览验证已中止。") + report?.Summary);
        }
        catch (Exception ex)
        {
            DevelopmentPreviewStatus.Text = L.Format($"开发预览验证已停止：{ex.Message}") + report?.Summary;
            _logger.Error(DevelopmentPreviewStatus.Text);
            if (ex is not (IOException or UnauthorizedAccessException) && report?.StopReason is null)
                report?.Stop(ex.Message);
        }
        finally
        {
            _previewCts = null;
            DevelopmentPreviewStart.Content = L.Text("开始预览验证");
            UpdateBusyState();
        }
    }
}
#endif
