using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace GGEA.ReleaseManager;

/// <summary>本地构建与打包窗口；固定提交校验和当前工作区构建保持独立。</summary>
public partial class MainWindow : Window
{
    // 显示的相对路径与打开产物的目标共用同一份定义，均以所选源码仓库为基准。
    public const string NormalExecutable = @"artifacts\publish\GGEA.exe";
    public const string NormalPackages = @"artifacts\dist";
    public const string DevExecutable = @"dev\GGEA.exe";
    public const string DevPackages = @"artifacts\dev-dist";

    private readonly ReleaseManagerSettingsStore _settingsStore = new();
    private bool _settingsWritable = true;
    private Process? _runningProcess;
    private string? _version;
    private string? _commit;
    private bool _clean;
    private bool _busy;
    private bool _cancelRequested;
    private bool _loaded;
    private bool _darkMode = true;
    private bool _themeChanged;

    public MainWindow()
    {
        InitializeComponent();
        CopyrightText.Text = $"© {DateTime.Now.Year} GundamC";
        string? source = FindSourceRoot(AppContext.BaseDirectory);
        var settings = new ReleaseManagerSettings();
        try { settings = _settingsStore.Load(); }
        catch
        {
            _settingsWritable = false;
            AppendLog("本机配置读取失败，原文件保持不变。请检查本机设置路径中的 settings.json 后重启。");
        }
        ApplyTheme(settings.IsDarkMode);
        SourcePathBox.Text = ReleaseManagerSettingsStore.InitialSource(settings.SourceRepository, source, AppContext.BaseDirectory, settings.SchemaVersion == 1);
        Closing += (_, e) =>
        {
            if (_busy) { e.Cancel = true; return; }
            SaveSettings();
        };
        _loaded = true;
        RefreshState();
    }

    private string SourceRoot => ReleaseManagerSettingsStore.ResolveSource(SourcePathBox.Text.Trim(), AppContext.BaseDirectory);

    /// <summary>切换后立即保存发布管理器自己的偏好，写入失败时保留当前显示并在下次保存时重试。</summary>
    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_darkMode);
        _themeChanged = true;
        SaveSettings();
    }

    /// <summary>首次显示前恢复主题，和手动切换共用灯泡、提示及配色更新逻辑。</summary>
    private void ApplyTheme(bool darkMode)
    {
        if (_darkMode == darkMode) return;
        string theme = darkMode ? "Dark" : "Light";
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/GGEA.ReleaseManager;component/Themes/{theme}.xaml", UriKind.Relative)
        };
        _darkMode = darkMode;
        BulbGlass.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, _darkMode ? "Brush.CardAlt" : "Brush.TextDim");
        BulbRays.Visibility = _darkMode ? Visibility.Collapsed : Visibility.Visible;
        ThemeToggleButton.ToolTip = _darkMode ? "切换到日间模式" : "切换到夜间模式";
    }

    private static void SetStatus(TextBlock label, string text, string brush)
    {
        label.Text = text;
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    /// <summary>支持把发布工具放在仓库的 artifacts 目录，也允许从窗口选择其他检出目录。</summary>
    private static string? FindSourceRoot(string start)
    {
        DirectoryInfo? directory = new(start);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "tools", "release.ps1")) &&
                File.Exists(Path.Combine(directory.FullName, "src", "GGEA.App", "GGEA.App.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }

    /// <summary>只读取当前版本和提交，界面绝不猜测未提交的源码已进入发布包。</summary>
    private void RefreshState(bool resetStatus = true)
    {
        if (!_loaded || _busy) return;
        try
        {
            // 展示解析后的仓库，避免根目录运行时只显示“.”。保存仍由 StoreSource 转为可迁移路径。
            string root = SourceRoot;
            SourcePathBox.Text = root;
            string project = Path.Combine(root, "src", "GGEA.App", "GGEA.App.csproj");
            _version = XDocument.Load(project).Descendants("Version").Single().Value.Trim();
            _commit = RunGit(root, "rev-parse", "HEAD").Trim();
            _clean = string.IsNullOrWhiteSpace(RunGit(root, "status", "--porcelain", "--untracked-files=normal"));
            string stem = $"GGEA-v{_version}-win-x64-{_commit[..12]}";
            string dist = Path.Combine(root, NormalPackages);
            string zip = Path.Combine(dist, stem, "main", $"GGEA-v{_version}-win-x64.zip");
            bool artifactExists = File.Exists(zip) && File.Exists(zip + ".sha256");
            VersionText.Text = $"v{_version}";
            CommitText.Text = _commit[..12];
            SetStatus(WorkingTreeText, _clean ? "已全部提交" : "有未提交修改", _clean ? "Brush.Success" : "Brush.Warn");
            BuildHint.Text = !_clean ? "请先提交修改，再刷新状态。"
                : artifactExists ? "当前提交的发布包已就绪。" : "当前提交尚未生成发布包。";
            if (resetStatus)
            {
                if (_settingsWritable) SetStatus(StateText, "就绪", "Brush.TextDim");
                else SetStatus(StateText, "配置读取失败", "Brush.Danger");
            }
        }
        catch (Exception ex)
        {
            _version = null;
            _commit = null;
            _clean = false;
            VersionText.Text = "—";
            CommitText.Text = "—";
            SetStatus(WorkingTreeText, "无法读取源码仓库", "Brush.Danger");
            BuildHint.Text = "请选择有效的 GGEA 源码仓库。";
            if (resetStatus) SetStatus(StateText, "仓库读取失败", "Brush.Danger");
            AppendLog($"状态读取失败：{ex.Message}");
        }
        UpdateButtons();
    }

    private static string RunGit(string root, params string[] args)
    {
        ProcessStartInfo start = new("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(root);
        foreach (string argument in args) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Git。");
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Git {args[0]} 失败：{error.Trim()}");
        return output;
    }

    private void UpdateButtons()
    {
        if (!_loaded) return;
        bool ready = !_busy && _clean && _commit is not null && _version is not null;
        RefreshButton.IsEnabled = SettingsButton.IsEnabled = !_busy;
        SourcePathBox.IsEnabled = BrowseSourceButton.IsEnabled = !_busy;
        BuildButton.IsEnabled = ready;
        // 本地验收包直接使用当前工作区；固定提交构建仍以干净工作区为前提。
        PublishNormalButton.IsEnabled = !_busy && _version is not null;
        PackageNormalButton.IsEnabled = PublishNormalButton.IsEnabled;
        BuildDevButton.IsEnabled = !_busy && _commit is not null && _version is not null;
        PackageDevButton.IsEnabled = BuildDevButton.IsEnabled;
        // 构建期间禁止启动产物，避免占用正在替换的文件；缺失产物由点击处理给出明确提示。
        OpenNormalButton.IsEnabled = OpenPackageButton.IsEnabled = OpenDevButton.IsEnabled = OpenDevPackageButton.IsEnabled = !_busy && _version is not null;
        CancelButton.IsEnabled = _busy;
    }

    private static string PowerShellExecutable()
    {
        string? path = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Select(folder => Path.Combine(folder, "pwsh.exe")).FirstOrDefault(File.Exists);
        return path ?? "powershell.exe";
    }

    /// <summary>异步读取脚本输出，保证长时间构建时窗口可用，失败时保留完整退出码。</summary>
    private async Task RunScriptAsync(string title, string script, params string[] arguments)
    {
        if (_busy || !SaveSettings()) return;
        _busy = true;
        SetStatus(StateText, title + "…", "Brush.Focus");
        UpdateButtons();
        AppendLog($"\n{DateTime.Now:HH:mm:ss}  {title}");
        try
        {
            string shell = PowerShellExecutable();
            ProcessStartInfo start = new(shell)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = SourceRoot,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // Windows PowerShell 回退路径只为本次子进程放开脚本执行，不修改系统策略。
            if (Path.GetFileName(shell).Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add("-ExecutionPolicy");
                start.ArgumentList.Add("Bypass");
            }
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(Path.Combine(SourceRoot, "tools", script));
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            // 本地构建不需要发布令牌，避免把维护者环境中的认证传给构建子进程。
            start.Environment.Remove("GH_TOKEN");
            start.Environment.Remove("GITHUB_TOKEN");
            using Process process = new() { StartInfo = start, EnableRaisingEvents = true };
            _runningProcess = process;
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Dispatcher.BeginInvoke(() => AppendLog(e.Data)); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Dispatcher.BeginInvoke(() => AppendLog(e.Data)); };
            if (!process.Start()) throw new InvalidOperationException("无法启动 PowerShell。");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync();
            process.WaitForExit();
            if (_cancelRequested)
            {
                SetStatus(StateText, title + "已取消", "Brush.Warn");
                AppendLog($"{title}已取消，退出码 {process.ExitCode}。");
                return;
            }
            if (process.ExitCode != 0) throw new InvalidOperationException($"{title}失败，退出码 {process.ExitCode}。");
            SetStatus(StateText, title + "完成", "Brush.Success");
            AppendLog($"{title}完成。");
        }
        catch (Exception ex)
        {
            SetStatus(StateText, title + "失败", "Brush.Danger");
            AppendLog(ex.Message);
        }
        finally
        {
            _runningProcess = null;
            _busy = false;
            _cancelRequested = false;
            // 自动刷新只更新仓库信息，保留本次执行结果。
            RefreshState(resetStatus: false);
        }
    }

    /// <summary>路径与主题共用本机配置。尚未选择仓库时也可以保存主题。</summary>
    private bool SaveSettings()
    {
        if (!_loaded) return true;
        if (!_settingsWritable)
        {
            SetStatus(StateText, "配置读取失败", "Brush.Danger");
            AppendLog("本机配置尚未恢复，未覆盖原文件；请修复 settings.json 后重启发布管理器。");
            return false;
        }
        try
        {
            // 关窗或构建时保留其他窗口刚选的主题，只有本窗口切换时才更新它。
            var latest = _settingsStore.Load();
            string path = SourcePathBox.Text.Trim();
            _settingsStore.Save(new ReleaseManagerSettings
            {
                SourceRepository = path.Length == 0 ? "" : ReleaseManagerSettingsStore.StoreSource(path, AppContext.BaseDirectory),
                IsDarkMode = _themeChanged ? _darkMode : latest.IsDarkMode
            });
            _themeChanged = false;
            return true;
        }
        catch
        {
            SetStatus(StateText, "配置保存失败", "Brush.Danger");
            AppendLog("本机配置保存失败，请检查目录路径和 LocalAppData 写入权限。");
            return false;
        }
    }

    /// <summary>只打开本机配置目录，方便维护者检查路径配置；不在仓库内生成备份。</summary>
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !SaveSettings()) return;
        try { Process.Start(new ProcessStartInfo(ReleaseManagerSettingsStore.DefaultDirectory) { UseShellExecute = true }); }
        catch { AppendLog("无法打开本机配置目录。"); }
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        if (LogBox.Text.Length > 180_000) LogBox.Text = LogBox.Text[^150_000..];
        LogBox.ScrollToEnd();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshState();

    private void BrowseSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string initialDirectory = AppContext.BaseDirectory;
        try { if (Directory.Exists(SourceRoot)) initialDirectory = SourceRoot; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { /* 无效输入仍允许通过目录选择器修复。 */ }
        using System.Windows.Forms.FolderBrowserDialog picker = new() { Description = "选择 GGEA 源码仓库", SelectedPath = initialDirectory };
        if (picker.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        SourcePathBox.Text = ReleaseManagerSettingsStore.StoreSource(picker.SelectedPath, AppContext.BaseDirectory);
        bool saved = SaveSettings();
        RefreshState(resetStatus: saved);
    }

    private async void BuildButton_Click(object sender, RoutedEventArgs e)
    {
        if (_commit is null) return;
        await RunScriptAsync("构建发布包", "release.ps1", "-Commit", _commit);
    }

    private async void PublishNormalButton_Click(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("建立普通版本", "build-normal.ps1");
    }

    private async void PackageNormalButton_Click(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("打包普通版本", "build-normal.ps1", "-Package");
    }

    private async void BuildDevButton_Click(object sender, RoutedEventArgs e)
    {
        await RunScriptAsync("建立开发版本", "build-dev.ps1");
    }

    /// <summary>重新构建开发版并输出独立压缩包，不替换正在使用的 dev 目录。</summary>
    private async void PackageDevButton_Click(object sender, RoutedEventArgs e) =>
        await RunScriptAsync("打包开发版本", "build-dev.ps1", "-Package");

    /// <summary>查看与普通版本隔离存放的开发版压缩包。</summary>
    private void OpenDevPackageButton_Click(object sender, RoutedEventArgs e) =>
        OpenOutput("开发版打包文件路径", DevPackages, true);

    /// <summary>启动所选源码仓库生成的普通版本。</summary>
    private void OpenNormalButton_Click(object sender, RoutedEventArgs e) =>
        OpenOutput("普通版本", NormalExecutable, false);

    /// <summary>在资源管理器中查看普通包与正式候选包所在目录。</summary>
    private void OpenPackageButton_Click(object sender, RoutedEventArgs e) =>
        OpenOutput("打包文件路径", NormalPackages, true);

    /// <summary>启动所选源码仓库生成的开发版本。</summary>
    private void OpenDevButton_Click(object sender, RoutedEventArgs e) =>
        OpenOutput("开发版本", DevExecutable, false);

    /// <summary>只打开已有产物，并以产物目录为工作目录；缺失或启动失败时保留明确反馈。</summary>
    private void OpenOutput(string title, string relativePath, bool directory)
    {
        if (_busy) return;
        try
        {
            string path = Path.GetFullPath(Path.Combine(SourceRoot, relativePath));
            if (!(directory ? Directory.Exists(path) : File.Exists(path)))
                throw new FileNotFoundException($"{title}尚未生成，请先执行对应的建立或打包操作：{path}");
            using Process? process = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = directory ? path : Path.GetDirectoryName(path)!
            });
            SetStatus(StateText, "已打开" + title, "Brush.Success");
            AppendLog($"已打开{title}：{path}");
        }
        catch (Exception ex)
        {
            SetStatus(StateText, "打开" + title + "失败", "Brush.Danger");
            AppendLog($"打开{title}失败：{ex.Message}");
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // 仅在成功请求终止后标为取消。等待进程真正退出再恢复其他操作。
            if (_runningProcess is not { HasExited: false } process) return;
            process.Kill(entireProcessTree: true);
            _cancelRequested = true;
            CancelButton.IsEnabled = false;
            SetStatus(StateText, "正在取消…", "Brush.Warn");
        }
        catch (InvalidOperationException) { /* 进程已经结束，等待退出回调更新界面。 */ }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or AggregateException)
        {
            AppendLog($"取消操作失败：{ex.Message}");
        }
    }
}
