using GGEA.App.Config;
using GGEA.App.Tasks;
using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GGEA.App.UI;

namespace GGEA.Tests;

/// <summary>在独立 STA 线程验证实际窗口的主题切换，不显示窗口或触发设备探测。</summary>
[Collection("WpfLanguage")]
public sealed class ThemeTests
{
    /// <summary>切换按钮须更新现有资源并保持输入和任务对象，随后可恢复默认深色。</summary>
    [Fact]
    public void ToggleTheme_UpdatesExistingControls_AndPreservesInput()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new GGEA.App.App();
                app.InitializeComponent();
                VerifyControlGeometry(app);
                var window = new MainWindow();
                // 离屏窗口不触发 Loaded，显式应用真实启动时的游戏语言与列表过滤。
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var profile = (GGEA.App.Config.AppConfig)typeof(MainWindow).GetField("_config", flags)!.GetValue(window)!;
                GGEA.App.Config.GameProfiles.Normalize(profile);
                typeof(MainWindow).GetMethod("UpdateFooterText", flags)!.Invoke(window, null);
                var request = Assert.Single(window.DailyView.DailyTaskList.Items.OfType<GGEA.App.Tasks.DailyTaskItem>(),
                    item => item.Kind == GGEA.App.Tasks.DailyTaskKind.CharacterRequests);
                Assert.True(request.IsChecked);
                Assert.True(window.DailyView.DailySelectAllCheckBox.IsChecked);
                RenderLocalizationPreview(window, 1064, 660, "character-request-daily");
                window.CharacterRequestsTab.IsSelected = true;
#if DEBUG
                RenderLocalizationPreview(window, 1064, 660, "development-preview");
                Assert.Equal(Visibility.Visible, window.DevelopmentPreviewPanel.Visibility);
                Assert.Equal(DevelopmentPreviewScope.Requests, window.SelectedPreviewScope);
                Assert.True(window.DevelopmentPreviewScopeBox.ActualWidth > 0);
                window.DevelopmentPreviewBaselines.IsSelected = true;
                Assert.Equal(DevelopmentPreviewScope.Baselines, window.SelectedPreviewScope);
                window.DevelopmentPreviewCombined.IsSelected = true;
                Assert.Equal(DevelopmentPreviewScope.Combined, window.SelectedPreviewScope);
                window.DevelopmentPreviewScopeBox.SelectedIndex = 0;
                Assert.True(window.DevelopmentPreviewStart.ActualWidth > 0);
                Assert.False(window.DevelopmentPreviewFiles.IsEnabled);
                Assert.True(int.TryParse(window.DevelopmentPreviewSeed.Text, out _));
                window.DevelopmentPreviewSeed.Text = "abc";
                window.DevelopmentPreviewStart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(GGEA.App.Localization.L.Text("请输入整数作为乱序种子。"), window.DevelopmentPreviewStatus.Text);
#else
                Assert.Equal(Visibility.Collapsed, window.DevelopmentPreviewPanel.Visibility);
#endif
                var apRow = (DockPanel)window.CaptureApLimitBox.Parent;
                window.DeliveryOptions.IsEnabled = false;
                RenderLocalizationPreview(window, 1280, 780, "character-request-busy");
                Assert.False(window.CaptureApLimitBox.IsEnabled);
                Assert.Equal(0.4, apRow.Opacity);
                window.DeliveryOptions.IsEnabled = true;
                Assert.True(window.CaptureApLimitBox.IsEnabled);
                Assert.Equal(1.0, apRow.Opacity);
                request.IsChecked = false;
                Assert.False(window.DailyView.DailySelectAllCheckBox.IsChecked);
                Assert.Empty(GGEA.App.Tasks.DailyTaskPlanner.BuildExecutionPlan(new[] { request }));
                request.IsChecked = true;
                window.LimitedEventTab.IsSelected = true;
                Assert.Equal("EXPERT", ((ComboBoxItem)window.LimitedDifficulty.SelectedItem).Content);
                RenderLocalizationPreview(window, 1064, 660, "limited-event-offscreen");
                Assert.True(window.LimitedStart.ActualWidth > 0);
                Assert.True(window.MedalStart.ActualWidth > 0);
                window.ApConsumptionTab.IsSelected = true;
                window.UpdateLayout();
                VerifyHeaderHoverDelay(window);
                var eventWindow = new MainWindow();
                // 此窗口同样没有 Loaded 事件，先载入活动目录后才能添加每日项。
                typeof(MainWindow).GetMethod("ReloadLimitedActivities", flags)!.Invoke(eventWindow, null);
                eventWindow.IncludeBoss.IsChecked = false;
                eventWindow.AddLimitedDaily.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                eventWindow.IncludeMedals.IsChecked = false;
                eventWindow.AddLimitedDaily.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var limited = Assert.Single(eventWindow.DailyView.DailyTaskList.Items.OfType<GGEA.App.Tasks.DailyTaskItem>(),
                    item => item.Kind == GGEA.App.Tasks.DailyTaskKind.LimitedEvent);
                Assert.True(limited.LimitedEventSelection is { Stages: true, Boss: false, Medals: false });
                var other = eventWindow.LimitedActivity.Items.OfType<LimitedEventDefinition>()
                    .Single(activity => activity.Phase == "first");
                eventWindow.LimitedActivity.SelectedItem = other;
                eventWindow.IncludeBoss.IsChecked = true;
                eventWindow.AddLimitedDaily.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var halves = eventWindow.DailyView.DailyTaskList.Items.OfType<DailyTaskItem>()
                    .Where(item => item.LimitedEventSelection is not null).ToArray();
                Assert.Equal(2, halves.Length);
                Assert.Contains(halves, item => item.Name.Contains("前半") && item.LimitedEventSelection!.Boss);
                Assert.Contains(halves, item => item.Name.Contains("后半") && !item.LimitedEventSelection!.Boss);
                VerifySettingsRestart();
                VerifyFierceEnemyTasks(window);
                VerifyAutoProgressSelector(window);
                VerifyChallengeQueue();
                VerifyBallFactoryTab(window);
                VerifyMasterLeagueTab(window);
                VerifyHardColumnAlignment(window);
                VerifyRefreshSelectsSingleInstance();
                VerifyDeviceSelectionState(window);
                VerifyOfflineDeviceRecovery(window);
                VerifyJapanFierceEnemyVisibility();
                var toggle = (Button)window.FindName("ThemeToggleButton");
                var input = window.AutoFarmView.AutoFarmCountBox;
                var tasks = window.DailyView.DailyTaskList;
                var firstTask = tasks.Items[0];
                input.Text = "27";
                Assert.True(app.IsDarkMode);
                var darkBackground = ((SolidColorBrush)window.Background).Color;
                var darkInput = ((SolidColorBrush)input.Background).Color;
                var darkKeys = app.Resources.MergedDictionaries[0].Keys.Cast<string>().OrderBy(k => k).ToArray();

                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(app.IsDarkMode);
                VerifyAutoProgressSelector(window);
                VerifyBallFactoryTab(window);
                VerifyMasterLeagueTab(window);
                Assert.Equal(Visibility.Visible, ((System.Windows.Shapes.Path)window.FindName("BulbRays")).Visibility);
                Assert.NotEqual(darkBackground, ((SolidColorBrush)window.Background).Color);
                Assert.NotEqual(darkInput, ((SolidColorBrush)input.Background).Color);
                Assert.Equal(darkKeys, app.Resources.MergedDictionaries[0].Keys.Cast<string>().OrderBy(k => k).ToArray());
                Assert.Equal("27", input.Text);
                Assert.Same(firstTask, tasks.Items[0]);

                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(app.IsDarkMode);
                Assert.Equal(Visibility.Collapsed, ((System.Windows.Shapes.Path)window.FindName("BulbRays")).Visibility);
                Assert.Equal(darkBackground, ((SolidColorBrush)window.Background).Color);
                Assert.Equal(darkInput, ((SolidColorBrush)input.Background).Color);
                Assert.Equal("27", input.Text);
                app.SetTheme(false);
                app.SetTheme(false);
                Assert.False(app.IsDarkMode);
                Assert.NotEqual(darkBackground, ((SolidColorBrush)window.Background).Color);
                app.SetTheme(true);
                VerifyExecutionIsolation();
                VerifyBallFactoryEntrySafety();
                VerifyMissingTargetBlocksDefaultLaunch();
                VerifyTaskShutdown();
                VerifyGameRegionSettings(app);
                VerifyPluginSettings(app);
                VerifyExternalPluginPreview(app);
                VerifyJapaneseLocalization(app);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                // 在 STA 退出前释放 WPF 的消息窗口，避免原生回调落到已经结束的测试线程。
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>使用实际模板与动画时钟，验证延迟悬停、离开取消和重新进入后的重置。</summary>
    private static void VerifyHeaderHoverDelay(MainWindow window)
    {
        var button = (Button)window.FindName("DocumentationButton");
        button.ApplyTemplate();
        var highlight = (ContentPresenter)button.Template.FindName("IconContent", button);
        var border = (Border)button.Template.FindName("ButtonBorder", button);
        var normalBorder = border.BorderBrush;
        void Enter() => button.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
            { RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent });
        void Leave() => button.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
            { RoutedEvent = System.Windows.Input.Mouse.MouseLeaveEvent });
        void Advance(int milliseconds = 180)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        // 先排空首次模板初始化，避免布局耗时挤占用于验证 150ms 阈值的计时窗口。
        Advance(400);
        Assert.Equal(150, ToolTipService.GetInitialShowDelay(button));
        Assert.Equal(0, ToolTipService.GetBetweenShowDelay(button));
        Enter();
        Assert.Equal(0.65, highlight.Opacity);
        Advance(60);
        Assert.False(HoverFeedback.GetIsActive(button));
        Assert.Equal(0.65, highlight.Opacity);
        Advance(180);
        Assert.True(HoverFeedback.GetIsActive(button));
        Assert.InRange(highlight.Opacity, 0.65, 1);
        Advance(180);
        Assert.Equal(1, highlight.Opacity);
        Assert.Equal(System.Windows.Media.Colors.Transparent, ((SolidColorBrush)border.Background).Color);
        // 按渲染帧观察淡出，避免调度器繁忙时一次定时采样跨过整个动画。
        bool observedFade = false;
        void ObserveFade(object? sender, EventArgs args) =>
            observedFade |= highlight.Opacity is >= 0.66 and <= 0.99;
        CompositionTarget.Rendering += ObserveFade;
        try
        {
            Leave();
            Assert.False(HoverFeedback.GetIsActive(button));
            Advance(220);
        }
        finally { CompositionTarget.Rendering -= ObserveFade; }
        Assert.True(observedFade);
        Assert.Equal(0.65, highlight.Opacity);
        Assert.Same(normalBorder, border.BorderBrush);
        Enter();
        Leave();
        Advance(400);
        Assert.False(HoverFeedback.GetIsActive(button));
        Assert.Equal(0.65, highlight.Opacity);
        // 共用状态覆盖按钮、下拉项、滚动条、选择框和帮助标记；禁用/卸载不得留下迟到高亮。
        FrameworkElement[] targets = { new Button(), new ComboBoxItem(), new System.Windows.Controls.Primitives.Thumb(),
            new CheckBox(), new TextBlock(), new System.Windows.Shapes.Path() };
        foreach (var target in targets)
            target.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                { RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent });
        Advance(60);
        Assert.All(targets, target => Assert.False(HoverFeedback.GetIsActive(target)));
        Advance(180);
        Assert.All(targets, target => Assert.True(HoverFeedback.GetIsActive(target)));
        foreach (var target in targets) target.IsEnabled = false;
        Assert.All(targets, target => Assert.False(HoverFeedback.GetIsActive(target)));
        Enter();
        button.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Advance(400);
        Assert.False(HoverFeedback.GetIsActive(button));
        Assert.NotNull(button.FocusVisualStyle);
    }

    /// <summary>真实插件视图验证编辑隔离、保存与两种主题；只渲染窗口，不启动设备探测。</summary>
    private static void VerifyPluginSettings(GGEA.App.App app)
    {
        using var files = new PluginManagerTests.Package();
        files.Enable();
        var manager = new GGEA.App.Plugins.PluginManager(files.Root, new TestLog());
        try
        {
            manager.InitializeAsync(new Version(1, 3, 2, 0), "zh-CN", default).GetAwaiter().GetResult();
            var config = new GGEA.App.Config.AppConfig();
            var window = new SettingsWindow(config, new TestLog(), plugins: manager);
            var panel = (PluginSettingsPanel)window.FindName("PluginSettings");
            var input = panel.Children.OfType<TextBox>().Single();
            input.Text = "edited locally";
            var path = System.IO.Path.Combine(files.Root, "config/plugins/ggea.sample/settings.json");
            Assert.False(System.IO.File.Exists(path));
            panel.Save();
            Assert.Equal("edited locally", System.Text.Json.JsonSerializer.Deserialize<string>(System.IO.File.ReadAllText(path)));
            RenderLocalizationPreview(window, 584, 660, "plugins-top-offscreen");
            Descendants((FrameworkElement)window.Content).OfType<ScrollViewer>().First().ScrollToVerticalOffset(330);
            RenderLocalizationPreview(window, 584, 660, "plugins-dark-offscreen");
            Assert.True(input.ActualWidth > 200);
            app.SetTheme(false);
            RenderLocalizationPreview(window, 584, 660, "plugins-light-offscreen");
            app.SetTheme(true);
            var empty = new SettingsWindow(config, new TestLog());
            Assert.Contains(((PluginSettingsPanel)empty.FindName("PluginSettings")).Children.OfType<TextBlock>(),
                text => text.Text.Contains("尚未发现插件"));
            RenderLocalizationPreview(empty, 584, 660, "plugins-empty-offscreen");
        }
        finally { manager.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    /// <summary>可选本地插件验收入口：在临时安装目录加载真实 DLL，不让主仓库依赖私有工程。</summary>
    private static void VerifyExternalPluginPreview(GGEA.App.App app)
    {
        var source = Environment.GetEnvironmentVariable("GGEA_PLUGIN_PREVIEW_PACKAGE");
        if (string.IsNullOrEmpty(source)) return;
        var version = typeof(GGEA.App.App).Assembly.GetName().Version!;
        var manifest = GGEA.App.Plugins.PluginManifest.Read(source, version);
        using var files = new PluginManagerTests.Package();
        var target = System.IO.Path.Combine(files.Root, "plugins", manifest.Id);
        foreach (var file in System.IO.Directory.EnumerateFiles(source, "*", System.IO.SearchOption.AllDirectories))
        {
            var relative = System.IO.Path.GetRelativePath(source, file).Replace('\\', '/');
            var destination = GGEA.Updater.UpdateFiles.SafePath(target, relative);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
            System.IO.File.Copy(file, destination);
        }
        GGEA.Updater.UpdateFiles.WriteJson(System.IO.Path.Combine(files.Root, "config/plugins/enabled.json"), new[] { manifest.Id });
        var manager = new GGEA.App.Plugins.PluginManager(files.Root, new TestLog());
        try
        {
            manager.InitializeAsync(version, "zh-CN", default).GetAwaiter().GetResult();
            Assert.NotNull(manager.Entries.Single(entry => entry.Manifest?.Id == manifest.Id).Instance);
            var window = new SettingsWindow(new GGEA.App.Config.AppConfig(), new TestLog(), plugins: manager);
            var panel = (PluginSettingsPanel)window.FindName("PluginSettings");
            Assert.True(panel.Children.Count > 2);
            RenderLocalizationPreview(window, 584, 660, "external-plugin-top-offscreen");
            Descendants((FrameworkElement)window.Content).OfType<ScrollViewer>().First().ScrollToVerticalOffset(330);
            RenderLocalizationPreview(window, 584, 660, "external-plugin-dark-offscreen");
            app.SetTheme(false);
            RenderLocalizationPreview(window, 584, 660, "external-plugin-light-offscreen");
            app.SetTheme(true);
            // 默认配置必须能够接收并释放设备；测试通道禁止任何未声明的真实 I/O。
            var device = new GGEA.App.Plugins.PluginDevice("fixture", "game.package", "ja", Guid.Empty,
                (_, _) => throw new InvalidOperationException("预览插件不得默认操作设备。"));
            manager.SetDeviceAsync(device, default).GetAwaiter().GetResult();
            manager.SetDeviceAsync(null, default).GetAwaiter().GetResult();
        }
        finally { manager.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    /// <summary>实际控件验证日文静态文案、运行状态、独立语言选项及重启恢复；不触发设备 Loaded。</summary>
    private static void VerifyJapaneseLocalization(GGEA.App.App app)
    {
        var previousLanguage = GGEA.App.Localization.L.Language;
        try
        {
            GGEA.App.Localization.L.Initialize("ja");
            var window = new MainWindow();
            // 图标按钮以提示和辅助功能名称承载文案，避免去掉文字后丢失可访问性。
            var settingsButton = (Button)window.FindName("SettingsButton");
            Assert.IsType<Viewbox>(settingsButton.Content);
            Assert.Equal("設定", settingsButton.ToolTip);
            Assert.Equal("設定", System.Windows.Automation.AutomationProperties.GetName(settingsButton));
            Assert.Equal(((Button)window.FindName("DocumentationButton")).Width, settingsButton.Width);
            Assert.Equal("Yu Gothic UI", window.FontFamily.Source);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var start = (Task)typeof(MainWindow).GetMethod("StartBallFactoryAsync", flags)!.Invoke(window, null)!;
            Assert.True(start.IsCompletedSuccessfully);
            Assert.Equal("先にエミュレーターを接続・選択してください。", window.BallFactoryView.BallFactoryStatusText.Text);
            var tabs = (TabControl)window.FindName("MainTabControl");
            tabs.SelectedItem = window.FindName("AutoProgressTab");
            RenderLocalizationPreview(window, 1280, 780, "main-ja-offscreen");
            RenderLocalizationPreview(window, 1064, 660, "main-ja-min-offscreen");
            var progress = window.AutoProgressView;
            typeof(MainWindow).GetField("_hardStages", flags)!.SetValue(window,
                new HardStagesService(new TestLog()).Load(ConfigService.ResolvePath("resources/hard_stages.json")).HardStages);
            progress.AutoProgressTypeCombo.SelectedItem = progress.AutoProgressChallengeTypeItem;
            Assert.Equal("シークレットバトルに挑戦", progress.AutoProgressHiddenBattleCheck.Content);
            Assert.Contains("自動で参加", progress.AutoProgressStatusText.Text);
            Assert.Equal("シリーズ部隊1・シリーズ部隊2", progress.AutoProgressTeamsSummary.Text);
            Assert.Equal("シリーズ部隊2", progress.AutoProgressFreeLabel.Content);
            RenderLocalizationPreview(window, 1064, 660, "challenge-teams-ja");
            progress.AutoProgressTypeCombo.SelectedItem = progress.AutoProgressMainTypeItem;
            Assert.Equal("シリーズ部隊・フリー部隊", progress.AutoProgressTeamsSummary.Text);
            typeof(MainWindow).GetMethod("LoadApWorkItems", flags)!.Invoke(window, null);
            window.ApConsumptionTab.IsSelected = true;
            var ap = window.ApConsumptionView;
            RenderLocalizationPreview(window, 1064, 660, "ap-default-empty-ja");
            Assert.True(ap.ApOrderMode.IsChecked);
            Assert.Equal(Visibility.Visible, ap.ApOrderPanel.Visibility);
            Assert.Empty(ap.ApQueueList.Items);
            Assert.Equal(Visibility.Visible, ap.ApEmptyQueue.Visibility);
            ap.ApSelectMode.IsChecked = true;
            Assert.Equal("ヒストリー", ap.ApHistoryScope.Content);
            ap.ApHistoryScope.IsChecked = true;
            Assert.Equal("解除", ap.ApClearLabel.Text);
            Assert.Equal("ヒストリーを解除", ap.ApClearButton.ToolTip);
            Assert.All(ap.ApWorkList.Items.Cast<ApConsumptionWorkItem>(), item => Assert.True(item.IsHistory));
            RenderLocalizationPreview(window, 1064, 660, "ap-edit-ja-min");
            Assert.True(ap.ApWorkList.ActualHeight >= 74, $"日文 AP 作品列表高度 {ap.ApWorkList.ActualHeight}");
            Assert.Contains(Descendants(ap.ApWorkList).OfType<TextBlock>(), label => label.Text == "ヒストリー");
            tabs.SelectedItem = window.FindName("AutoProgressTab");
            var config = new GGEA.App.Config.AppConfig { UiLanguage = "ja", GameLanguage = "zh-CN", AdbPath = "adb" };
            var settings = new SettingsWindow(config, new TestLog());
            Assert.Equal("GGEA 設定", settings.Title);
            Assert.Equal("日本語", ((ComboBox)settings.FindName("UiLanguageCombo")).SelectedItem.ToString());
            Assert.Equal("zh-CN", ((GGEA.App.Config.GameProfiles.Option)((ComboBox)settings.FindName("GameLanguageCombo")).SelectedItem).Id);
            RenderLocalizationPreview(settings, 584, 660, "settings-ja-offscreen");
            var settingsContent = (FrameworkElement)settings.Content;
            var scroll = Descendants(settingsContent).OfType<ScrollViewer>().First();
            scroll.ScrollToEnd();
            settingsContent.UpdateLayout();
            RenderLocalizationPreview(settings, 584, 660, "settings-ja-bottom-offscreen");
            // 选择不同语言但未保存，不得修改运行配置；当前界面保持启动时语言。
            ((ComboBox)settings.FindName("UiLanguageCombo")).SelectedIndex = 0;
            Assert.Equal("ja", config.UiLanguage);
            Assert.Equal("ja", GGEA.App.Localization.L.Language);
            app.SetTheme(false);
            RenderLocalizationPreview(window, 1280, 780, "main-ja-light-offscreen");
            app.SetTheme(true);
            GGEA.App.Localization.L.Initialize("zh-CN");
            var restarted = new MainWindow();
            var restartedSettingsButton = (Button)restarted.FindName("SettingsButton");
            Assert.IsType<Viewbox>(restartedSettingsButton.Content);
            Assert.Equal("设置", restartedSettingsButton.ToolTip);
            Assert.Equal("设置", System.Windows.Automation.AutomationProperties.GetName(restartedSettingsButton));
            Assert.Equal("Microsoft YaHei UI", restarted.FontFamily.Source);
            RenderLocalizationPreview(restarted, 1280, 780, "main-zh-offscreen");

        }
        finally { GGEA.App.Localization.L.Initialize(previousLanguage); }
    }

    /// <summary>仅在提供预览目录时渲染真实 WPF 内容；文件名明确标识离屏证据。</summary>
    private static void RenderLocalizationPreview(Window window, int width, int height, string name, ContextMenu? menu = null)
    {
        var output = Environment.GetEnvironmentVariable("GGEA_UI_PREVIEW_DIR");
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        if (string.IsNullOrEmpty(output)) return;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        // 内容根本身透明，先绘制窗口的真实背景色，避免离屏 PNG 在浅色主题中显示黑底。
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen()) drawing.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(content);
        // 独立弹层不属于窗口的可视树。以实际按钮和菜单偏移量绘制同一控件，避免弹出系统窗口。
        if (menu is { PlacementTarget: FrameworkElement target })
        {
            var origin = target.TranslatePoint(new Point(menu.HorizontalOffset, target.ActualHeight + menu.VerticalOffset), content);
            origin += VisualTreeHelper.GetOffset(content);
            var popup = new DrawingVisual();
            using (var drawing = popup.RenderOpen()) drawing.DrawRectangle(new VisualBrush(menu), null, new Rect(origin, menu.RenderSize));
            bitmap.Render(popup);
        }
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        System.IO.Directory.CreateDirectory(output);
        using var stream = System.IO.File.Create(System.IO.Path.Combine(output, name + ".png"));
        encoder.Save(stream);
    }

    /// <summary>日服隐藏强敌入口与旧队列但不删数据；切回国际服恢复，隐藏任务不进入执行快照。</summary>
    private static void VerifyJapanFierceEnemyVisibility()
    {
        var window = new MainWindow();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
        object? Invoke(string name) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, null);
        var config = (GGEA.App.Config.AppConfig)Get("_config");
        var daily = (System.Collections.ObjectModel.ObservableCollection<GGEA.App.Tasks.DailyTaskItem>)Get("_dailyTasks");
        var queue = (System.Collections.ObjectModel.ObservableCollection<GGEA.App.Tasks.AutoProgressTarget>)Get("_autoProgressQueue");
        var enemy = new GGEA.App.Tasks.AutoProgressTarget(null, GGEA.App.Tasks.FierceEnemyUnit.Latest);
        var main = new GGEA.App.Tasks.AutoProgressTarget(new GGEA.App.Config.HardStageEntry { Id = 2, Work = "主线测试目标" }, null);
        queue.Add(enemy);
        queue.Add(main);
        var dailyEnemy = new GGEA.App.Tasks.DailyTaskItem { Kind = GGEA.App.Tasks.DailyTaskKind.FierceEnemySkip,
            Name = "强敌来袭略过", IsChecked = true };
        daily.Add(dailyEnemy);
        var tabs = (TabControl)window.FindName("MainTabControl");
        var enemyTab = (TabItem)window.FindName("FierceEnemyAssaultTab");
        var type = window.AutoProgressView.AutoProgressTypeCombo;
        var enemyType = window.AutoProgressView.AutoProgressFierceEnemyTypeItem;
        tabs.SelectedItem = enemyTab;
        type.SelectedItem = enemyType;
        config.GameServer = "japan";
        config.GameLanguage = "ja";
        Invoke("UpdateFooterText");
        Assert.Equal(Visibility.Collapsed, enemyTab.Visibility);
        Assert.Equal(Visibility.Collapsed, enemyType.Visibility);
        Assert.False(enemyType.IsEnabled);
        Assert.Equal(0, type.SelectedIndex);
        Assert.Same(window.FindName("AutoProgressTab"), tabs.SelectedItem);
        var shownQueue = window.AutoProgressView.AutoProgressQueueList;
        var shownDaily = window.DailyView.DailyTaskList;
        Assert.Same(main, Assert.Single(shownQueue.Items.Cast<object>()));
        Assert.DoesNotContain(dailyEnemy, shownDaily.Items.Cast<object>());
        Assert.Same(main, Assert.Single((GGEA.App.Tasks.AutoProgressTarget[])Invoke("AvailableAutoProgressTargets")!));
        Assert.False((bool)typeof(MainWindow).GetMethod("IsDailyTaskAvailable", flags)!.Invoke(window, [dailyEnemy])!);
        Assert.DoesNotContain("强敌", window.AutoProgressView.AutoProgressStatusText.Text);
        var selectAll = window.DailyView.DailySelectAllCheckBox;
        selectAll.IsChecked = false;
        selectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.True(dailyEnemy.IsChecked); // 隐藏项不参与日服全选，也不能被取消勾选后写回配置。
        var count = daily.Count;
        window.FierceEnemyAssaultView.FierceEnemyAddButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(count, daily.Count);
        Assert.Same(dailyEnemy, daily.Last());
        RenderServerFeaturePreview(window, "japan");
        config.GameServer = "worldwide";
        config.GameLanguage = "zh-CN";
        Invoke("UpdateFooterText");
        Assert.Equal(Visibility.Visible, enemyTab.Visibility);
        Assert.Equal(Visibility.Visible, enemyType.Visibility);
        Assert.True(enemyType.IsEnabled);
        Assert.Equal(new[] { enemy, main }, shownQueue.Items.Cast<GGEA.App.Tasks.AutoProgressTarget>());
        Assert.Contains(dailyEnemy, shownDaily.Items.Cast<object>());
        Assert.True(dailyEnemy.IsChecked);
        Assert.Equal(2, ((GGEA.App.Tasks.AutoProgressTarget[])Invoke("AvailableAutoProgressTargets")!).Length);
        RenderServerFeaturePreview(window, "worldwide");
    }

    /// <summary>离屏渲染真实主窗口控件，避免触发 Loaded 的设备探测；只在指定预览目录时写图。</summary>
    private static void RenderServerFeaturePreview(MainWindow window, string server)
    {
        var output = Environment.GetEnvironmentVariable("GGEA_UI_PREVIEW_DIR");
        if (string.IsNullOrEmpty(output)) return;
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(1280, 900));
        content.Arrange(new Rect(0, 0, 1280, 900));
        content.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1280, 900, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        System.IO.Directory.CreateDirectory(output);
        using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"server-features-{server}-offscreen.png"));
        encoder.Save(stream);
    }

    /// <summary>验证真实设置控件的区服联动、语言保持与未保存隔离，并可输出实际控件离屏预览。</summary>
    private static void VerifyGameRegionSettings(GGEA.App.App app)
    {
        var config = new GGEA.App.Config.AppConfig
        {
            GameServer = "worldwide", GameLanguage = "zh-HK", GamePackage = GGEA.App.Config.GameProfiles.WorldwidePackage,
            UiLanguage = "ja"
        };
        var settings = new SettingsWindow(config, new TestLog());
        var uiLanguage = (ComboBox)settings.FindName("UiLanguageCombo");
        Assert.Equal("ja", ((GGEA.App.Localization.UiLanguages.Option)uiLanguage.SelectedItem).Id);
        Assert.Equal(new[] { "简体中文", "日本語" }, uiLanguage.Items.Cast<GGEA.App.Localization.UiLanguages.Option>().Select(item => item.ToString()));
        uiLanguage.SelectedIndex = 0;
        Assert.Equal("ja", config.UiLanguage); // 尚未保存的编辑不得改变运行语言或配置。
        var server = (ComboBox)settings.FindName("GameServerCombo");
        var language = (ComboBox)settings.FindName("GameLanguageCombo");
        Assert.Null(settings.FindName("GamePackageBox"));
        Assert.Equal(2, server.Items.Count);
        Assert.Single(language.Items);
        Assert.DoesNotContain(language.Items.Cast<GGEA.App.Config.GameProfiles.Option>(), item => item.Id == "ja");
        Assert.Equal("zh-CN", ((GGEA.App.Config.GameProfiles.Option)language.SelectedItem).Id);
        server.SelectedItem = GGEA.App.Config.GameProfiles.Servers.Single(s => s.Id == "japan");
        Assert.Single(language.Items.Cast<GGEA.App.Config.GameProfiles.Option>());
        Assert.Equal("ja", ((GGEA.App.Config.GameProfiles.Option)language.SelectedItem).Id);
        Assert.Equal("worldwide", config.GameServer);
        Assert.Equal("zh-HK", config.GameLanguage);
        var card = (Border)settings.FindName("GameRegionCard");
        var panel = (StackPanel)card.Parent;
        panel.Children.Remove(card);
        // 只挂载设置卡片，确保控件模板完成布局，不触发主窗口的 ADB Loaded 流程。
        var host = new Window { Content = card, Width = 520, Height = 450, ShowInTaskbar = false };
        host.Show();
        host.UpdateLayout();
        foreach (var dark in new[] { true, false })
        {
            app.SetTheme(dark);
            card.Measure(new Size(480, double.PositiveInfinity));
            card.Arrange(new Rect(0, 0, 480, card.DesiredSize.Height));
            card.UpdateLayout();
            Assert.InRange(language.ActualWidth, 200, 480);
            Assert.Contains(Descendants(server).OfType<TextBlock>(), t => t.Text == "日服");
            Assert.Contains(Descendants(language).OfType<TextBlock>(), t => t.Text == "日本語");
            var output = Environment.GetEnvironmentVariable("GGEA_UI_PREVIEW_DIR");
            if (string.IsNullOrEmpty(output)) continue;
            System.IO.Directory.CreateDirectory(output);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(480,
                (int)Math.Ceiling(card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(card);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"game-region-{(dark ? "dark" : "light")}-offscreen.png"));
            encoder.Save(stream);
        }
        app.SetTheme(true);
        server.SelectedItem = GGEA.App.Config.GameProfiles.Servers.Single(s => s.Id == "worldwide");
        Assert.Single(language.Items);
        Assert.DoesNotContain(language.Items.Cast<GGEA.App.Config.GameProfiles.Option>(), item => item.Id == "ja");
        Assert.Equal("zh-CN", ((GGEA.App.Config.GameProfiles.Option)language.SelectedItem).Id);
        host.Content = null;
        host.Close();
        settings.Close();
    }

    /// <summary>回归类型名显示与下拉选择：验证真实模板、弹出状态及选择后加入队列的作品。</summary>
    private static void VerifyAutoProgressSelector(MainWindow window)
    {
        var tabs = (TabControl)window.FindName("MainTabControl");
        var previous = tabs.SelectedItem;
        tabs.SelectedItem = window.FindName("AutoProgressTab");
        var combo = window.AutoProgressView.AutoProgressWorkCombo;
        var works = new[]
        {
            new GGEA.App.Tasks.AutoProgressTarget(new GGEA.App.Config.HardStageEntry { Id = 20, Work = "Victory Gundam", NormalCount = 20, HardCount = 3 }, null),
            new GGEA.App.Tasks.AutoProgressTarget(new GGEA.App.Config.HardStageEntry { Id = 1, Work = "Mobile Suit Gundam", NormalCount = 14, HardCount = 3 }, null)
        };
        combo.ItemsSource = works;
        combo.SelectedItem = works.MaxBy(work => work.MainWork!.Id);
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(1280, 780));
        content.Arrange(new Rect(0, 0, 1280, 780));
        content.UpdateLayout();
        Assert.Contains(Descendants(combo).OfType<TextBlock>(), text => text.Text == works[0].Work);
        // ComboBox 在未 Loaded 时会强制关闭弹窗；仅挂载当前页，避免主窗口 Loaded 触发 ADB。
        var tab = (TabItem)window.FindName("AutoProgressTab");
        var page = (FrameworkElement)tab.Content;
        tab.Content = null;
        var host = new Window { Content = page, Width = 900, Height = 550, ShowInTaskbar = false };
        host.Show();
        host.UpdateLayout();
        VerifyAutoProgressOptions(window);
        // 实际展开类型菜单，核对模板呈现的顺序和选项可见性。
        var types = window.AutoProgressView.AutoProgressTypeCombo;
        types.IsDropDownOpen = true;
        var menu = (System.Windows.Controls.Primitives.Popup)types.Template.FindName("PART_Popup", types);
        Assert.True(menu.IsOpen);
        var list = (FrameworkElement)menu.Child;
        list.UpdateLayout();
        Assert.Equal(new[] { "主线关卡", "主线挑战", "历史关卡", "强敌来袭", "限时活动" },
            types.Items.Cast<ComboBoxItem>().Select(item => item.Content?.ToString()));
        Assert.All(types.Items.Cast<ComboBoxItem>(), item => Assert.True(item.IsVisible && item.ActualHeight > 0));
        if (((GGEA.App.App)Application.Current).IsDarkMode &&
            Environment.GetEnvironmentVariable("GGEA_UI_PREVIEW_DIR") is { Length: > 0 } directory)
        {
            System.IO.Directory.CreateDirectory(directory);
            var preview = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(list.ActualWidth),
                (int)Math.Ceiling(list.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            preview.Render(list);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(preview));
            using var file = System.IO.File.Create(System.IO.Path.Combine(directory, "progress-types.png"));
            encoder.Save(file);
        }
        types.IsDropDownOpen = false;
        var toggle = (System.Windows.Controls.Primitives.ToggleButton)combo.Template.FindName("ToggleButton", combo);
        toggle.IsChecked = true;
        Assert.True(combo.IsDropDownOpen);
        var popup = (System.Windows.Controls.Primitives.Popup)combo.Template.FindName("PART_Popup", combo);
        Assert.True(popup.IsOpen);
        Assert.Equal(combo.MaxDropDownHeight, ((FrameworkElement)popup.Child).MaxHeight);
        combo.UpdateLayout();
        var second = (ComboBoxItem)combo.ItemContainerGenerator.ContainerFromIndex(1);
        Assert.NotNull(second);
        second.IsSelected = true;
        combo.IsDropDownOpen = false;
        host.UpdateLayout();
        Assert.Same(works[1], combo.SelectedItem);
        Assert.Contains(Descendants(combo).OfType<TextBlock>(), text => text.Text == works[1].Work);
        var add = window.AutoProgressView.AutoProgressAddButton;
        add.IsEnabled = true;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var queue = window.AutoProgressView.AutoProgressQueueList;
        Assert.Same(works[1], Assert.Single(queue.Items.Cast<object>()));
        host.UpdateLayout();
        Assert.Contains(Descendants(queue).OfType<TextBlock>(), text => text.Text == "主线 · 普通（含 BOSS）14 关 · 支线 0 关 · HARD 3 关");
        // 离屏渲染只用于布局检查，不冒充真实运行窗口截图。
        var output = Environment.GetEnvironmentVariable("GGEA_UI_PREVIEW_DIR");
        if (!string.IsNullOrEmpty(output))
        {
            System.IO.Directory.CreateDirectory(output);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)page.ActualWidth, (int)page.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle((Brush)window.FindResource("Brush.Card"), null, new Rect(0, 0, page.ActualWidth, page.ActualHeight));
                drawing.DrawRectangle(new VisualBrush(page), null, new Rect(0, 0, page.ActualWidth, page.ActualHeight));
            }
            bitmap.Render(visual);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var theme = ((GGEA.App.App)Application.Current).IsDarkMode ? "dark" : "light";
            using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"auto-progress-{theme}-offscreen.png"));
            encoder.Save(stream);
        }
        Assert.Single(Descendants(queue).OfType<Button>()).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(queue.Items);
        combo.ItemsSource = null;
        add.IsEnabled = false;
        host.Content = null;
        host.Close();
        tab.Content = page;
        tabs.SelectedItem = previous;
    }

    /// <summary>使用随包作品目录切换模式，确认同一作品可在主线与挑战各入队一次。</summary>
    private static void VerifyChallengeQueue()
    {
        var window = new MainWindow();
        window.AutoProgressTab.IsSelected = true;
        var view = window.AutoProgressView;
        var catalog = new HardStagesService(new TestLog()).Load(
            System.IO.Path.Combine(AppContext.BaseDirectory, "resources", "common", "hard_stages.json"));
        // 离屏窗口不触发 Loaded，直接注入作品目录，避免启动模拟器探测。
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(MainWindow).GetField("_hardStages", flags)!.SetValue(window, catalog.HardStages);
        var hidden = view.AutoProgressHiddenBattleCheck;
        Assert.Equal(Visibility.Collapsed, hidden.Visibility);
        Assert.Equal(Visibility.Collapsed, view.AutoProgressChallengeTeamsHint.Visibility);
        view.AutoProgressTypeCombo.SelectedItem = view.AutoProgressHistoryTypeItem;
        var history = view.AutoProgressWorkCombo.Items.Cast<AutoProgressTarget>().ToArray();
        view.AutoProgressWorkCombo.SelectedItem = history.First(item => item.HistoryWork!.AnotherCount > 0);
        Assert.Equal(Visibility.Collapsed, view.AutoProgressHistoryBossCheck.Visibility);
        view.AutoProgressWorkCombo.SelectedItem = history.First(item => item.HistoryWork!.AnotherCount == 0);
        Assert.Equal(Visibility.Visible, view.AutoProgressHistoryBossCheck.Visibility);
        Assert.Equal(Visibility.Collapsed, hidden.Visibility);
        view.AutoProgressTypeCombo.SelectedItem = view.AutoProgressChallengeTypeItem;
        Assert.Equal(Visibility.Visible, hidden.Visibility);
        Assert.True(hidden.IsChecked);
        Assert.Contains("自动参战", view.AutoProgressStatusText.Text);
        hidden.IsChecked = false;
        Assert.Contains("放弃本次隐藏奖励", view.AutoProgressStatusText.Text);
        Assert.Equal(Visibility.Collapsed, view.AutoProgressHistoryBossCheck.Visibility);
        Assert.Equal(Visibility.Visible, view.AutoProgressChallengeTeamsHint.Visibility);
        Assert.Equal("系列部队一", view.AutoProgressSeriesLabel.Content);
        Assert.Equal("系列部队二", view.AutoProgressFreeLabel.Content);
        Assert.Equal("系列部队一、系列部队二", view.AutoProgressTeamsSummary.Text);
        Assert.Equal("允许调整系列部队二", System.Windows.Automation.AutomationProperties.GetName(view.AutoProgressFreeCheck));
        Assert.DoesNotContain("自由部队", view.AutoProgressChallengeTeamsHint.Text);
        view.AutoProgressSeriesCheck.IsChecked = false;
        Assert.Equal("系列部队二", view.AutoProgressTeamsSummary.Text);
        view.AutoProgressFreeCheck.IsChecked = false;
        Assert.Equal("未选择部队", view.AutoProgressTeamsSummary.Text);
        RenderLocalizationPreview(window, 1064, 660, "challenge-teams-none");
        view.AutoProgressSeriesCheck.IsChecked = true;
        Assert.Equal("系列部队一", view.AutoProgressTeamsSummary.Text);
        var targets = view.AutoProgressWorkCombo.Items.Cast<AutoProgressTarget>().ToArray();
        Assert.Equal(new[] { 1, 2, 13, 10, 3, 16, 4 }, targets.Select(t => t.MainWork!.Id));
        Assert.All(targets, t => Assert.True(t.IsChallenge));
        Assert.Same(targets[0], view.AutoProgressWorkCombo.SelectedItem);
        var zeta = targets[1];
        Assert.Equal("主线挑战 · 推进至 HARD 3", zeta.Summary);
        Assert.Equal(13, targets[0].MainWork!.NormalCount);
        view.AutoProgressWorkCombo.SelectedItem = zeta;
        var add = view.AutoProgressAddButton;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(zeta, Assert.Single(view.AutoProgressQueueList.Items.Cast<AutoProgressTarget>()));
        view.AutoProgressTypeCombo.SelectedIndex = 0;
        Assert.Equal(Visibility.Collapsed, hidden.Visibility);
        Assert.Equal(Visibility.Visible, view.AutoProgressChallengeTeamsHint.Visibility);
        Assert.Equal("系列部队", view.AutoProgressTeamsSummary.Text);
        Assert.Equal("自由部队", view.AutoProgressFreeLabel.Content);
        Assert.Equal("允许调整自由部队", System.Windows.Automation.AutomationProperties.GetName(view.AutoProgressFreeCheck));
        Assert.False(view.AutoProgressFreeCheck.IsChecked);
        var main = view.AutoProgressWorkCombo.Items.Cast<AutoProgressTarget>().Single(t => t.MainWork?.Id == zeta.MainWork!.Id);
        Assert.False(main.IsChallenge);
        view.AutoProgressWorkCombo.SelectedItem = main;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(new[] { zeta, main }, view.AutoProgressQueueList.Items.Cast<AutoProgressTarget>());
        view.AutoProgressTypeCombo.SelectedItem = view.AutoProgressChallengeTypeItem;
        Assert.False(hidden.IsChecked);
        Assert.Contains("放弃本次隐藏奖励", view.AutoProgressStatusText.Text);
        hidden.IsChecked = true;
        Assert.Contains("自动参战", view.AutoProgressStatusText.Text);
        Assert.Equal("系列部队一", view.AutoProgressTeamsSummary.Text);
        Assert.False(view.AutoProgressFreeCheck.IsChecked);
        view.AutoProgressFreeCheck.IsChecked = true;
        Assert.Equal("系列部队一、系列部队二", view.AutoProgressTeamsSummary.Text);
        view.AutoProgressWorkCombo.SelectedIndex = 1;
        RenderLocalizationPreview(window, 1280, 1024, "challenge-queue-offscreen");
        view.AutoProgressTypeCombo.SelectedIndex = 0;
        var queue = (System.Collections.ObjectModel.ObservableCollection<AutoProgressTarget>)view.AutoProgressQueueList.ItemsSource;
        queue.Remove(zeta);
        Assert.Equal(Visibility.Collapsed, view.AutoProgressChallengeTeamsHint.Visibility);
        var g = view.AutoProgressWorkCombo.Items.Cast<AutoProgressTarget>().Single(t => t.MainWork?.Id == 21);
        view.AutoProgressWorkCombo.SelectedItem = g;
        Assert.Equal(Visibility.Visible, view.AutoProgressExpertCheck.Visibility);
        Assert.False(view.AutoProgressExpertCheck.IsChecked);
        view.AutoProgressExpertCheck.IsChecked = true;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(queue.Last().MainWork!.IncludeExpert);
        Assert.Contains("EXPERT 1", queue.Last().Summary);
        RenderLocalizationPreview(window, 1280, 820, "progress-expert");
        view.AutoProgressWorkCombo.SelectedItem = main;
        Assert.Equal(Visibility.Collapsed, view.AutoProgressExpertCheck.Visibility);
        Assert.True(queue.Last().MainWork!.IncludeExpert);
        Assert.False(g.MainWork!.IncludeExpert);
    }

    /// <summary>在真实控件上操作多选权限，确认两种策略即时回退且重选后不会恢复旧的自动授权。</summary>
    private static void VerifyAutoProgressOptions(MainWindow window)
    {
        var series = window.AutoProgressView.AutoProgressSeriesCheck;
        var free = window.AutoProgressView.AutoProgressFreeCheck;
        var empty = window.AutoProgressView.AutoProgressEmptyActionCombo;
        var terrain = window.AutoProgressView.AutoProgressTerrainActionCombo;
        var teams = window.AutoProgressView.AutoProgressTeamsButton;
        Assert.True(series.IsChecked);
        Assert.True(free.IsChecked);
        Assert.Equal(1, empty.SelectedIndex);
        Assert.Equal(1, terrain.SelectedIndex);
        teams.IsChecked = true;
        Assert.True(series.IsVisible);
        empty.SelectedIndex = 1;
        terrain.SelectedIndex = 1;
        series.IsChecked = false;
        Assert.Equal(1, empty.SelectedIndex);
        free.IsChecked = false;
        Assert.Equal(0, empty.SelectedIndex);
        Assert.Equal(0, terrain.SelectedIndex);
        Assert.False(((ComboBoxItem)empty.Items[1]).IsEnabled);
        Assert.False(((ComboBoxItem)terrain.Items[1]).IsEnabled);
        series.IsChecked = true;
        free.IsChecked = true;
        Assert.True(((ComboBoxItem)empty.Items[1]).IsEnabled);
        Assert.Equal(0, empty.SelectedIndex);
        Assert.Equal(0, terrain.SelectedIndex);
        teams.IsChecked = false;
        // 明确重新授权，下一次主题切换继续验证自动编制选项的呈现。
        empty.SelectedIndex = 1;
        terrain.SelectedIndex = 1;
    }

    /// <summary>在独立目录重新创建窗口，验证旧配置、每日任务混排和主线挑战设置。</summary>
    private static void VerifySettingsRestart()
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("ggea-daily-");
        var originalUser = ConfigService.UserDirectory;
        var content = ConfigService.ContentDirectory;
        var path = System.IO.Path.Combine(directory.FullName, "config", "ggea.config.json");
        var service = new ConfigService(new TestLog());
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var logger = new GGEA.App.Logging.GgeaLogger(directory.FullName);
        var windows = new List<MainWindow>();
        MainWindow Open()
        {
            var window = new MainWindow();
            windows.Add(window);
            typeof(MainWindow).GetField("_config", flags)!.SetValue(window, service.Load(path));
            typeof(MainWindow).GetField("_logger", flags)!.SetValue(window, logger);
            typeof(MainWindow).GetMethod("RestoreDailyTasks", flags)!.Invoke(window, null);
            return window;
        }

        try
        {
            ConfigService.SelectDirectories(directory.FullName, content, null);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, """{"limitedEventDaily":{"stages":true,"index":2,"isChecked":false},"autoProgress":{"adjustFreeTeam":false}}""");
            var window = Open();
            // 旧配置有编制设置但无隐藏战字段，切换其他选项后重新打开仍恢复最后一次选择。
            AutoProgressView OpenChallenge(MainWindow instance)
            {
                typeof(MainWindow).GetMethod("LoadStageWorks", flags)!.Invoke(instance, null);
                var progress = instance.AutoProgressView;
                progress.AutoProgressTypeCombo.SelectedItem = progress.AutoProgressChallengeTypeItem;
                return progress;
            }
            var challenge = OpenChallenge(window);
            Assert.True(challenge.AutoProgressHiddenBattleCheck.IsChecked);
            Assert.False(challenge.AutoProgressFreeCheck.IsChecked);
            challenge.AutoProgressHiddenBattleCheck.IsChecked = false;
            challenge.AutoProgressSeriesCheck.IsChecked = false;
            var reopened = OpenChallenge(Open());
            Assert.False(reopened.AutoProgressHiddenBattleCheck.IsChecked);
            Assert.Contains("放弃本次隐藏奖励", reopened.AutoProgressStatusText.Text);
            reopened.AutoProgressHiddenBattleCheck.IsChecked = true;
            Assert.True(OpenChallenge(Open()).AutoProgressHiddenBattleCheck.IsChecked);

            var rows = (System.Collections.ObjectModel.ObservableCollection<DailyTaskItem>)window.DailyView.DailyTaskList.ItemsSource;
            Assert.Equal(DailyTaskKind.LimitedEvent, rows[2].Kind);
            Assert.False(rows[2].IsChecked);
            Assert.All(rows.Where(task => !task.CanRemove), task => Assert.True(task.IsChecked));

            rows.Move(rows.Count - 1, 0);
            rows[0].IsChecked = false;
            var expected = rows.Select(task => (task.Kind, task.IsChecked)).ToArray();
            var restored = Open();
            Assert.Equal(expected, restored.DailyView.DailyTaskList.Items.Cast<DailyTaskItem>()
                .Select(task => (task.Kind, task.IsChecked)));
            var selectAll = restored.DailyView.DailySelectAllCheckBox;
            foreach (var check in new[] { true, false })
            {
                selectAll.IsChecked = check;
                selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.All(Open().DailyView.DailyTaskList.Items.Cast<DailyTaskItem>(),
                    task => Assert.Equal(check, task.IsChecked));
            }
            VerifyApHistoryProfiles(Open, directory.FullName);
        }
        finally
        {
            foreach (var window in windows) window.Close();
            logger.Dispose();
            ConfigService.SelectDirectories(originalUser, content, null);
            directory.Delete(recursive: true);
        }
    }

    /// <summary>从旧主线方案加入同编号历史作品，验证筛选、批量编辑、排序、保存与目录缺失保护。</summary>
    private static void VerifyApHistoryProfiles(Func<MainWindow> open, string directory)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        MainWindow OpenAp()
        {
            var instance = open();
            typeof(MainWindow).GetField("_apProfileService", flags)!.SetValue(instance, new ApConsumptionProfileService(new TestLog()));
            typeof(MainWindow).GetMethod("LoadStageWorks", flags)!.Invoke(instance, null);
            typeof(MainWindow).GetMethod("LoadApProfiles", flags)!.Invoke(instance, null);
            instance.ApConsumptionTab.IsSelected = true;
            return instance;
        }

        var path = System.IO.Path.Combine(directory, "config", "ap_consumption_profiles.json");
        System.IO.File.WriteAllText(path,
            """{"lastSelectedProfile":"旧方案","profiles":[{"name":"旧方案","works":[{"workId":1,"hardStages":[1]}]}]}""");
        var testWindow = OpenAp();
        var controls = testWindow.ApConsumptionView;
        var preset = controls.ApProfileCombo.Items.OfType<ApConsumptionProfile>().Single(p => p.Name == "历史关卡");
        Assert.Equal("旧方案", ((ApConsumptionProfile)controls.ApProfileCombo.SelectedItem).Name);
        Assert.True(controls.ApOrderMode.IsChecked);
        controls.ApSelectMode.IsChecked = true;
        Click(controls.ApSelectAllButton);
        controls.ApOrderMode.IsChecked = true;
        Click(controls.ApExpandButton);
        ApPlanDragTests.VerifyLongQueue(controls, name => RenderLocalizationPreview(testWindow, 1280, 820, name));
        Click(controls.ApUndoButton);
        Assert.False(controls.IsDirty);
        var original = System.IO.File.ReadAllText(path);
        controls.ApProfileCombo.SelectedItem = preset;
        var expected = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json")).Works
            .Where(work => work.HardCount > 0);
        Assert.Equal(expected.Select(work => work.Id), controls.ApQueueList.Items.Cast<ApConsumptionWorkItem>().Select(row => row.WorkId));
        Assert.All(controls.ApQueueList.Items.Cast<ApConsumptionWorkItem>(), work =>
        {
            Assert.True(work.IsHistory);
            Assert.Equal(Enumerable.Range(1, work.HardCount), work.SelectedHardStages);
        });
        Assert.Equal("历史关卡", controls.ApProfileNameBox.Text);
        RenderLocalizationPreview(testWindow, 1280, 820, "ap-history-preset");
        var beforeNew = System.IO.File.ReadAllText(path);
        Assert.Same(ApConsumptionView.NewProfileAction, controls.ApProfileCombo.Items[0]);
        controls.ApHistoryScope.IsChecked = true;
        controls.ApSearchBox.Text = "SEED";
        controls.ApProfileCombo.SelectedIndex = 0;
        Assert.True(controls.ApSelectMode.IsChecked);
        Assert.True(controls.ApAllScope.IsChecked);
        Assert.Empty(controls.ApSearchBox.Text);
        Assert.Empty(controls.ApProfileNameBox.Text);
        Assert.Null(controls.ApProfileCombo.SelectedItem);
        Assert.Empty(controls.ApQueueList.Items);
        Assert.False(controls.IsDirty);
        Assert.False(controls.ApUndoButton.IsEnabled);
        controls.ApMainScope.IsChecked = true;
        Click(controls.ApSelectAllButton);
        controls.ApProfileNameBox.Text = "草稿";
        var draft = controls.ApQueueList.Items.Cast<ApConsumptionWorkItem>().ToArray();
        Assert.NotEmpty(draft);
        controls.ApProfileCombo.SelectedIndex = 0;
        Assert.Equal(Visibility.Visible, controls.PendingBar.Visibility);
        Click(controls.ApContinueButton);
        Assert.Equal("草稿", controls.ApProfileNameBox.Text);
        Assert.Equal(draft, controls.ApQueueList.Items.Cast<ApConsumptionWorkItem>());
        controls.ApProfileCombo.SelectedIndex = 0;
        Click(controls.ApDiscardButton);
        Assert.Empty(controls.ApQueueList.Items);
        Assert.False(controls.ApUndoButton.IsEnabled);
        Assert.Equal(beforeNew, System.IO.File.ReadAllText(path));

        // 同名的真实方案仍可保存并重新选中。
        Click((Button)controls.ApColumnButtons.Children[0]);
        controls.ApProfileNameBox.Text = "新增方案";
        Click(controls.SaveApProfileButton);
        Assert.Same(ApConsumptionView.NewProfileAction, controls.ApProfileCombo.Items[0]);
        Assert.Equal("新增方案", Assert.IsType<ApConsumptionProfile>(controls.ApProfileCombo.SelectedItem).Name);
        controls.ApProfileCombo.SelectedIndex = 0;
        Assert.Empty(controls.ApQueueList.Items);
        controls.ApProfileCombo.SelectedItem = controls.ApProfileCombo.Items.OfType<ApConsumptionProfile>().Single(p => p.Name == "新增方案");
        Assert.Contains(controls.ApQueueList.Items.Cast<ApConsumptionWorkItem>(), row => row.IsHistory);
        Assert.Contains(controls.ApQueueList.Items.Cast<ApConsumptionWorkItem>(), row => !row.IsHistory);
        // 后续用例从只有旧方案的原始配置开始。
        System.IO.File.WriteAllText(path, original);

        var window = OpenAp();
        var view = window.ApConsumptionView;
        static void Click(Button button)
        {
            Assert.True(button.IsEnabled, $"按钮不可用 {button.Name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        var rows = view.ApWorkList.Items.Cast<ApConsumptionWorkItem>().ToArray();
        var catalog = HistoryStageCatalog.Load(ConfigService.ResolvePath("resources/history_stages.json"));
        Assert.Equal(catalog.Works.Where(work => work.HardCount > 0).Select(work => work.Id),
            rows.Where(item => item.IsHistory).Select(item => item.WorkId));
        var main = Assert.Single(rows, item => item.HasSelectedStage);
        var history = rows.First(item => item.IsHistory);
        Assert.False(main.IsHistory);
        Assert.True(main.Hard1);
        Assert.Equal(main.WorkId, history.WorkId);
        Assert.False(view.IsDirty);
        view.ApSelectMode.IsChecked = true;
        Assert.Equal(Visibility.Visible, view.ApSelectionPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, view.ApOrderPanel.Visibility);
        Assert.Equal(Visibility.Visible, view.ApHistoryScope.Visibility);
        view.ApSearchBox.Text = "Reconguista";
        var g = Assert.Single(view.ApWorkList.Items.Cast<ApConsumptionWorkItem>());
        Click(view.ApSelectAllButton);
        Assert.Equal(4, g.SelectedStages.Count);
        Assert.False(g.Expert);
        RenderLocalizationPreview(window, 1280, 820, "ap-hard-only");
        Click((Button)view.ApColumnButtons.Children[5]);
        Assert.True(g.Expert);
        RenderLocalizationPreview(window, 1280, 820, "ap-expert");
        var expertRow = (ListBoxItem)view.ApWorkList.ItemContainerGenerator.ContainerFromItem(g);
        var gCells = Descendants(expertRow).OfType<CheckBox>().ToArray();
        Assert.Equal(6, gCells.Length);
        Assert.Contains("特殊射击", Assert.IsType<string>(gCells[0].ToolTip));
        Assert.Contains("光束射击", Assert.IsType<string>(gCells[1].ToolTip));
        Assert.Contains("EXPERT 1", Assert.IsType<string>(gCells[5].ToolTip));
        Assert.False(gCells[4].IsEnabled);
        Assert.True(gCells[5].IsChecked);
        Click(view.ApUndoButton);
        Click(view.ApUndoButton);
        Assert.False(g.HasSelectedStage);
        view.ApSearchBox.Clear();
        view.ApHistoryScope.IsChecked = true;
        view.ApSearchBox.Text = "sEEd   astray";
        var matches = view.ApWorkList.Items.Cast<ApConsumptionWorkItem>().ToArray();
        Assert.Equal(2, matches.Length);
        var column = (Button)view.ApColumnButtons.Children[0];
        Click(column);
        Assert.All(matches, item => Assert.Equal(new[] { 1 }, item.SelectedHardStages));
        Click(column);
        Assert.Equal(new[] { main }, view.ApQueueList.Items.Cast<ApConsumptionWorkItem>());
        Click(view.ApSelectAllButton);
        Assert.All(matches, item => Assert.Equal(item.HardCount, item.SelectedHardStages.Count));
        Assert.Equal("清空结果", view.ApClearLabel.Text);
        Assert.Equal(Visibility.Collapsed, view.ApClearIcon.Visibility);
        RenderLocalizationPreview(window, 1280, 820, "ap-search");
        Click(view.ApClearButton);
        Assert.Same(main, Assert.Single(view.ApQueueList.Items.Cast<ApConsumptionWorkItem>()));
        Click(view.ApUndoButton);
        Assert.Equal(3, view.ApQueueList.Items.Count);
        view.ApSearchBox.Text = "no such work";
        Assert.Empty(view.ApWorkList.Items);
        Assert.False(view.ApSelectAllButton.IsEnabled);
        Assert.False(view.ApClearButton.IsEnabled);
        Assert.False(column.IsEnabled);
        Click(view.ApResetSearch);
        void VerifyCategoryClear(string expected)
        {
            Assert.Equal("清空", view.ApClearLabel.Text);
            Assert.Equal(Visibility.Visible, view.ApClearIcon.Visibility);
            Assert.Equal(expected, view.ApClearButton.ToolTip);
            Assert.Equal(expected, System.Windows.Automation.AutomationProperties.GetName(view.ApClearButton));
        }
        VerifyCategoryClear("清空历史");
        RenderLocalizationPreview(window, 1280, 920, "ap-clear-history");
        Click(view.ApClearButton);
        Assert.True(main.Hard1);
        RenderLocalizationPreview(window, 1280, 920, "ap-history-offscreen");
        var row = (ListBoxItem)view.ApWorkList.ItemContainerGenerator.ContainerFromItem(history);
        var rowTop = row.TranslatePoint(new Point(), view.ApWorkList).Y;
        Assert.InRange(rowTop, 0, view.ApWorkList.ActualHeight - row.ActualHeight);
        var title = Assert.Single(Descendants(row).OfType<Button>());
        Click(title);
        Assert.Equal(history.HardCount, history.SelectedHardStages.Count);
        Click(title);
        Assert.False(history.HasSelectedStage);
        var boxes = Descendants(row).OfType<CheckBox>().ToArray();
        Assert.Equal(6, boxes.Length);
        Assert.False(boxes[5].IsEnabled);
        Assert.False(boxes[3].IsEnabled);
        Assert.False(boxes[1].IsChecked);
        Assert.True(boxes[1].ActualWidth >= 45 && boxes[1].ActualHeight >= 28);
        // OnClick 先触发原生切换，再由页面更新方案，验证单向绑定不会重复反转。
        typeof(CheckBox).GetMethod("OnClick", flags)!.Invoke(boxes[1], null);
        Assert.True(boxes[1].IsChecked);
        Assert.True(history.Hard2);
        Assert.False(main.Hard2);
        view.ApMainScope.IsChecked = true;
        VerifyCategoryClear("清空主线");
        RenderLocalizationPreview(window, 1064, 660, "ap-clear-main-min");
        var afterResize = (ListBoxItem)view.ApWorkList.ItemContainerGenerator.ContainerFromIndex(0);
        var cell = Descendants(afterResize).OfType<CheckBox>().First();
        var labelCenter = column.TranslatePoint(new Point(column.ActualWidth / 2, 0), view).X;
        var cellCenter = cell.TranslatePoint(new Point(cell.ActualWidth / 2, 0), view).X;
        Assert.InRange(Math.Abs(labelCenter - cellCenter), 0, 1);
        RenderLocalizationPreview(window, 1280, 920, "ap-clear-main");
        Click(view.ApClearButton);
        Assert.False(main.Hard1);
        Assert.True(history.Hard2);
        Click(view.ApUndoButton);
        view.ApAllScope.IsChecked = true;
        Assert.Equal("清空全部", view.ApClearLabel.Text);
        Assert.Equal(Visibility.Collapsed, view.ApClearIcon.Visibility);
        Click(view.ApClearButton);
        Assert.Empty(view.ApQueueList.Items);
        Assert.Equal(Visibility.Visible, view.ApEmptyQueue.Visibility);
        Click(view.ApUndoButton);
        Assert.Equal(new[] { main, history }, view.ApQueueList.Items.Cast<ApConsumptionWorkItem>());
        view.ApSearchBox.Text = "SEED";
        Click(view.ApSelectAllButton);
        RenderLocalizationPreview(window, 1280, 920, "ap-select");
        view.ApOrderMode.IsChecked = true;
        Click(view.ApExpandButton);
        Assert.Equal(Visibility.Collapsed, window.LogCard.Visibility);
        RenderLocalizationPreview(window, 1280, 820, "ap-order");
        VerifyApOrderMenu(window, view);
        Click(view.ApUndoButton);
        RenderLocalizationPreview(window, 1280, 820, "ap-order-pair");
        ApPlanDragTests.VerifyVisibleQueue(view);
        // 等待队列移动和撤销后的索引绑定，随后校验首尾移动按钮。
        view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
        RenderLocalizationPreview(window, 1280, 820, "ap-order-undone");
        var first = (ListBoxItem)view.ApQueueList.ItemContainerGenerator.ContainerFromIndex(0);
        var second = (ListBoxItem)view.ApQueueList.ItemContainerGenerator.ContainerFromIndex(1);
        Assert.False(Descendants(first).OfType<Button>().Single(b => b.Tag is "-1").IsEnabled);
        Assert.False(Descendants(second).OfType<Button>().Single(b => b.Tag is "1").IsEnabled);
        Assert.Contains(Descendants(first).OfType<TextBlock>(), label => label.Text == "1");
        Assert.Contains(Descendants(second).OfType<TextBlock>(), label => label.Text == "2");
        Click(Descendants(second).OfType<Button>().Single(b => b.Tag is "-1"));
        Assert.Same(history, view.ApQueueList.Items[0]);
        Click(view.ApRestoreOrder);
        Assert.Same(main, view.ApQueueList.Items[0]);
        Click(view.ApUndoButton);
        Assert.Same(history, view.ApQueueList.Items[0]);
        view.ApProfileNameBox.Text = "混合方案";
        Click(view.SaveApProfileButton);
        Assert.False(view.IsDirty);
        Assert.False(view.ApUndoButton.IsEnabled);
        Click(view.ApExpandButton);
        Assert.Equal(Visibility.Visible, window.LogCard.Visibility);

        var restored = OpenAp();
        var editor = restored.ApConsumptionView;
        RenderLocalizationPreview(restored, 1064, 660, "ap-default-order");
        Assert.True(editor.ApOrderMode.IsChecked);
        Assert.False(editor.ApSelectMode.IsChecked);
        Assert.True(editor.ApOrderMode.TranslatePoint(new Point(editor.ApOrderMode.ActualWidth, 0), editor).X <=
            editor.ApSelectMode.TranslatePoint(new Point(), editor).X);
        Assert.Equal(Visibility.Visible, editor.ApOrderPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, editor.ApSelectionPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, editor.ApEmptyQueue.Visibility);
        Assert.True(editor.ApQueueList.ActualHeight >= 74);
        var restoredItems = editor.ApQueueList.Items.Cast<ApConsumptionWorkItem>();
        Assert.Equal(new[] { (true, false, true), (false, true, false) },
            restoredItems.Select(item => (item.IsHistory, item.Hard1, item.Hard2)));
        Assert.False(((ApConsumptionWorkItem)editor.ApWorkList.Items[0]).IsHistory);
        editor.ApSelectMode.IsChecked = true;
        RenderLocalizationPreview(restored, 1064, 660, "ap-edit-min");
        Assert.True(editor.ApWorkList.ActualHeight >= 74, $"中文 AP 作品列表高度 {editor.ApWorkList.ActualHeight}");
        Click(editor.ApClearButton);
        void SwitchTo(string name) => editor.ApProfileCombo.SelectedItem =
            editor.ApProfileCombo.Items.OfType<ApConsumptionProfile>().Single(p => p.Name == name);
        SwitchTo("旧方案");
        Assert.Equal(Visibility.Visible, editor.PendingBar.Visibility);
        Assert.Equal("混合方案", ((ApConsumptionProfile)editor.ApProfileCombo.SelectedItem).Name);
        Click(editor.ApContinueButton);
        Assert.Empty(editor.ApQueueList.Items);
        SwitchTo("旧方案");
        Click(editor.ApDiscardButton);
        Assert.True(Assert.Single(restoredItems).Hard1);
        SwitchTo("混合方案");
        Assert.Equal(2, editor.ApQueueList.Items.Count);
        Click(editor.ApExpandButton);
        var app = (GGEA.App.App)Application.Current;
        app.SetTheme(false);
        RenderLocalizationPreview(restored, 1064, 660, "ap-expanded-light");
        app.SetTheme(true);
        typeof(MainWindow).GetField("_dailyRunning", flags)!.SetValue(restored, true);
        typeof(MainWindow).GetMethod("UpdateBusyState", flags)!.Invoke(restored, null);
        Assert.Equal(Visibility.Visible, restored.LogCard.Visibility);
        Assert.False(editor.ApClearButton.IsEnabled);
        Assert.False(editor.ApQueueList.IsEnabled);
        Assert.False(editor.ApProfileCombo.IsEnabled);
        Assert.True(Assert.Single(restoredItems, item => item.IsHistory).Hard2);

        // 仅在隔离的用户目录覆盖历史资源，模拟配置损坏。仍可切换到旧主线方案。
        var saved = System.IO.File.ReadAllText(path);
        var localized = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(directory, "resources", ConfigService.Resources.Language));
        System.IO.File.WriteAllText(System.IO.Path.Combine(localized.FullName, "history_stages.json"), "{}");
        var unavailable = OpenAp();
        var missing = typeof(MainWindow).GetProperty("HasUnavailableApHistory", flags)!;
        var fallback = unavailable.ApConsumptionView;
        Assert.Equal(Visibility.Collapsed, fallback.ApHistoryScope.Visibility);
        Assert.True((bool)missing.GetValue(unavailable)!);
        fallback.SaveApProfileButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(saved, System.IO.File.ReadAllText(path));
        fallback.ApProfileCombo.SelectedItem = fallback.ApProfileCombo.Items.OfType<ApConsumptionProfile>().Single(p => p.Name == "旧方案");
        Assert.False((bool)missing.GetValue(unavailable)!);
        Assert.True(Assert.Single(fallback.ApWorkList.Items.Cast<ApConsumptionWorkItem>(), item => item.HasSelectedStage).Hard1);
        // 删除方案需要单独确认，清空和撤销均不会删除硬盘上的方案。
        var current = fallback.ApProfileCombo.SelectedItem;
        void RequestDelete() => typeof(MainWindow).GetMethod("DeleteApProfileButton_Click", flags)!.Invoke(
            unavailable, [new Button { Tag = current }, new RoutedEventArgs(Button.ClickEvent)]);
        RequestDelete();
        Click(fallback.ApContinueButton);
        Assert.Same(current, fallback.ApProfileCombo.SelectedItem);
        RequestDelete();
        Click(fallback.ApDiscardButton);
        Assert.Null(fallback.ApProfileCombo.SelectedItem);
        Assert.Same(ApConsumptionView.NewProfileAction, fallback.ApProfileCombo.Items[0]);
        Assert.True(fallback.IsDirty);
        Assert.True(Assert.Single(fallback.ApQueueList.Items.Cast<ApConsumptionWorkItem>()).Hard1);
        Assert.Equal("混合方案", Assert.Single(new ApConsumptionProfileService(new TestLog()).Load(path).Profiles).Name);
    }

    private static void VerifyApOrderMenu(MainWindow window, ApConsumptionView view)
    {
        var list = view.ApQueueList;
        var initial = list.Items.Cast<ApConsumptionWorkItem>().ToArray();
        Assert.Contains(Descendants(list).OfType<TextBlock>(), label => label.Text == "HARD1 HARD2 HARD3");
        ContextMenu OpenFor(int index)
        {
            list.UpdateLayout();
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
            var button = Descendants(row).OfType<Button>().Single(b => b.ContextMenu is not null);
            var menu = button.ContextMenu!;
            menu.PlacementTarget = button;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            menu.Arrange(new Rect(menu.DesiredSize));
            menu.UpdateLayout();
            Assert.Same(view.FindResource("Brush.Card"), Descendants(menu).OfType<Border>().First().Background);
            Assert.Same(view.FindResource("Brush.Text"), ((MenuItem)menu.Items[0]).Foreground);
            Assert.Equal(new[] { "置顶", "置底" }, menu.Items.Cast<MenuItem>().Select(item => item.Header));
            Assert.All(menu.Items.Cast<MenuItem>(), item => Assert.Empty(item.Items));
            Assert.Equal(index != 0, ((MenuItem)menu.Items[0]).IsEnabled);
            Assert.Equal(index != list.Items.Count - 1, ((MenuItem)menu.Items[1]).IsEnabled);
            return menu;
        }

        var middle = OpenFor(2);
        RenderLocalizationPreview(window, 1280, 820, "ap-menu-dark", middle);
        var app = (GGEA.App.App)Application.Current;
        app.SetTheme(false);
        RenderLocalizationPreview(window, 1280, 820, "ap-menu-light", OpenFor(2));
        app.SetTheme(true);
        OpenFor(2);
        ((MenuItem)middle.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Same(initial[2], list.Items[0]);
        var top = OpenFor(0);
        ((MenuItem)top.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Same(initial[2], list.Items[list.Items.Count - 1]);
        OpenFor(list.Items.Count - 1);
        view.ApUndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.ApUndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(initial, list.Items.Cast<ApConsumptionWorkItem>());
    }

    /// <summary>实际按钮更新的配置经磁盘往返后，在新窗口恢复；验证添加、替换、取消勾选及删除。</summary>
    private static void VerifyFierceEnemyRestart(MainWindow window, GGEA.App.Tasks.DailyTaskItem? expected, int index)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var field = typeof(MainWindow).GetField("_config", flags)!;
        var config = (GGEA.App.Config.AppConfig)field.GetValue(window)!;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ggea-fierce-{Guid.NewGuid():N}.json");
        var service = new GGEA.App.Config.ConfigService(new TestLog());
        MainWindow? restarted = null;
        try
        {
            service.Save(config, path);
            restarted = new MainWindow();
            field.SetValue(restarted, service.Load(path));
            typeof(MainWindow).GetMethod("RestoreFierceEnemyDailyTask", flags)!.Invoke(restarted, null);
            var list = restarted.DailyView.DailyTaskList;
            var tasks = list.Items.Cast<GGEA.App.Tasks.DailyTaskItem>().Where(task => task.CanRemove);
            if (expected is null)
            {
                Assert.Null(service.Load(path).FierceEnemyDaily);
                Assert.Empty(tasks);
            }
            else
            {
                var restored = Assert.Single(tasks);
                Assert.Equal(expected.FierceEnemySelection, restored.FierceEnemySelection);
                Assert.Equal(expected.IsChecked, restored.IsChecked);
                Assert.Equal(index, list.Items.IndexOf(restored));
            }
        }
        finally
        {
            restarted?.Close();
            System.IO.File.Delete(path);
        }
    }
    /// <summary>实际按钮验证强敌任务唯一替换、默认勾选、队列位置和删除，不调用 ADB。</summary>
    private static void VerifyFierceEnemyTasks(MainWindow window)
    {
        var list = window.DailyView.DailyTaskList;
        var units = window.FierceEnemyAssaultView.FierceEnemyUnitBox;
        var difficulty = window.FierceEnemyAssaultView.FierceEnemyDifficultyBox;
        Assert.Equal(GGEA.App.Tasks.FierceEnemyUnit.Latest, units.Items[0]);
        Assert.Equal(GGEA.App.Tasks.FierceEnemyUnit.Load().Max(u => u.Id), ((GGEA.App.Tasks.FierceEnemyUnit)units.SelectedItem).Id);
        var add = window.FierceEnemyAssaultView.FierceEnemyAddButton;
        var status = window.FierceEnemyAssaultView.FierceEnemyAssaultStatusText;
        Assert.Equal("执行单次略过", window.FierceEnemyAssaultView.FierceEnemyAssaultStartButton.Content);
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var first = Assert.Single(list.Items.Cast<GGEA.App.Tasks.DailyTaskItem>(), t => t.CanRemove);
        var index = list.Items.IndexOf(first);
        Assert.Equal(GGEA.App.Tasks.DailyTaskKind.ConsumeAp, ((GGEA.App.Tasks.DailyTaskItem)list.Items[index + 1]).Kind);
        VerifyFierceEnemyRestart(window, first, index);
        first.IsChecked = false;
        VerifyFierceEnemyRestart(window, first, index);
        units.SelectedIndex = 0;
        difficulty.SelectedIndex = 2;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var replacement = Assert.Single(list.Items.Cast<GGEA.App.Tasks.DailyTaskItem>(), t => t.CanRemove);
        Assert.NotSame(first, replacement);
        Assert.Equal(index, list.Items.IndexOf(replacement));
        Assert.True(replacement.IsChecked);
        Assert.Equal(units.SelectedItem, replacement.FierceEnemySelection!.Unit);
        Assert.Equal(GGEA.App.Tasks.FierceEnemyDifficulty.NORMAL, replacement.FierceEnemySelection.Difficulty);
        Assert.StartsWith("已替换", status.Text);
        VerifyFierceEnemyRestart(window, replacement, index);
        list.Measure(new Size(320, 700));
        list.Arrange(new Rect(0, 0, 320, 700));
        list.UpdateLayout();
        // 名称和行空白均跳转强敌页；删除图标仍独立，不变成齿轮。
        var tabs = (TabControl)window.FindName("MainTabControl");
        var originalTab = tabs.SelectedItem ?? tabs.Items[0];
        var fierceTab = (TabItem)window.FindName("FierceEnemyAssaultTab");
        var name = Assert.Single(Descendants(list).OfType<TextBlock>(), t => t.Text == "强敌来袭略过");
        name.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
            System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Assert.True(fierceTab.IsSelected);
        tabs.SelectedItem = originalTab;
        var row = Assert.Single(Descendants(list).OfType<Border>(), b => ReferenceEquals(b.DataContext, replacement) && b.Child is Grid);
        row.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
            System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Assert.True(fierceTab.IsSelected);
        Assert.False(replacement.HasSettings);
        tabs.SelectedItem = originalTab;
        var remove = Assert.Single(Descendants(list).OfType<Button>(), b => System.Windows.Automation.AutomationProperties.GetName(b) == "删除强敌来袭任务" && b.Visibility == Visibility.Visible);
        remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.DoesNotContain(list.Items.Cast<GGEA.App.Tasks.DailyTaskItem>(), t => t.CanRemove);
        Assert.Contains("已删除", status.Text);
        VerifyFierceEnemyRestart(window, null, 0);
        Assert.True(window.DailyView.DailySelectAllCheckBox.IsChecked);
    }

    /// <summary>用实际 WPF 控件验证工厂页签顺序、切换和窄窗口布局；可选导出离屏渲染供视觉检查。</summary>
    private static void VerifyBallFactoryTab(MainWindow window)
    {
        var tabs = (TabControl)window.FindName("MainTabControl");
        var scout = (TabItem)window.FindName("AutoScoutTab");
        var factory = (TabItem)window.FindName("BallFactoryTab");
        // 离屏窗口尚未执行首次布局，默认首项可能尚未被选中；恢复时明确回到首项。
        var previous = tabs.SelectedItem ?? tabs.Items[0];
        var progress = (TabItem)window.FindName("AutoProgressTab");
        Assert.Equal(tabs.Items.IndexOf(scout) + 1, tabs.Items.IndexOf(progress));
        var fierce = (TabItem)window.FindName("FierceEnemyAssaultTab");
        var requests = window.CharacterRequestsTab;
        Assert.Equal(tabs.Items.IndexOf(progress) + 1, tabs.Items.IndexOf(requests));
        Assert.Equal(tabs.Items.IndexOf(requests) + 1, tabs.Items.IndexOf(fierce));
        Assert.True(window.ProtectLimitBreak.IsChecked);
        Assert.True(window.ProtectHighLevel.IsChecked);
        var league = (TabItem)window.FindName("MasterLeagueTab");
        Assert.Equal(tabs.Items.IndexOf(fierce) + 1, tabs.Items.IndexOf(window.LimitedEventTab));
        Assert.Equal(tabs.Items.IndexOf(window.LimitedEventTab) + 1, tabs.Items.IndexOf(league));
        Assert.Equal(tabs.Items.IndexOf(league) + 1, tabs.Items.IndexOf(factory));
        Assert.Equal(Visibility.Visible, factory.Visibility);
        tabs.SelectedItem = factory;
        VerifyBallFactoryGpInput(window);
        var content = (FrameworkElement)window.Content;
        foreach (var width in new[] { 1080, 1280 })
        {
            content.Measure(new Size(width, 780));
            content.Arrange(new Rect(0, 0, width, 780));
            content.UpdateLayout();
            var progressPosition = progress.TranslatePoint(new Point(), tabs);
            var requestsPosition = requests.TranslatePoint(new Point(), tabs);
            Assert.Equal(progressPosition.Y, requestsPosition.Y);
            Assert.True(requestsPosition.X > progressPosition.X);
            Assert.Same(factory.Content, tabs.SelectedContent);
            var panel = (StackPanel)factory.Content;
            Assert.Equal("开始制造", Assert.Single(Descendants(panel).OfType<Button>()).Content);
            Assert.Equal("请在非战斗界面使用。", ((TextBlock)panel.Children[0]).Text);
            Assert.Contains(Descendants(panel).OfType<TextBlock>(), t => t.Text == "尚未开始。");
            foreach (var text in Descendants(panel).OfType<TextBlock>().Where(t => t.Visibility == Visibility.Visible))
            {
                Assert.True(text.ActualHeight > 0);
                Assert.InRange(text.ActualWidth, 1, panel.ActualWidth);
            }
            // 仅显式要求时输出真实控件离屏渲染，不将其冒充桌面截图。
            var output = Environment.GetEnvironmentVariable("GGEA_VISUAL_OUTPUT_DIRECTORY");
            if (!string.IsNullOrEmpty(output))
            {
                System.IO.Directory.CreateDirectory(output);
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, 780, 96, 96, PixelFormats.Pbgra32);
                // 窗口背景不属于 Content；按实际主题一并渲染，避免透明预览显示成黑底。
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(window.Background, null, new Rect(0, 0, width, 780));
                    drawing.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, width, 780));
                }
                bitmap.Render(visual);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                var theme = ((GGEA.App.App)Application.Current).IsDarkMode ? "dark" : "light";
                using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"ball-factory-{theme}-{width}.png"));
                encoder.Save(stream);
            }
        }
        tabs.SelectedItem = previous;
    }

    /// <summary>验证真实输入控件的默认值、上下限、非法输入反馈及提交恢复，不启动游戏操作。</summary>
    private static void VerifyBallFactoryGpInput(MainWindow window)
    {
        var input = window.BallFactoryView.BallFactoryGpBox;
        var hint = window.BallFactoryView.BallFactoryGpHint;
        Assert.Equal("30000", input.Text);
        foreach (var (text, expected) in new[]
        {
            ("20", "20"), ("100000", "100000"), ("21", "20"), ("29", "20"),
            ("30", "40"), ("31", "40"), ("30009", "30000"), ("30010", "30020"),
            ("30011", "30020"), ("99989", "99980"), ("99990", "100000"),
            ("99999", "100000"), ("30000", "30000"),
        })
        {
            input.Text = text;
            input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Equal(expected, input.Text);
            // 再次提交保持稳定，不在失焦与 Enter 重复触发时继续改变目标。
            input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Equal(expected, input.Text);
            Assert.DoesNotContain("恢复", hint.Text);
            Assert.Equal(Visibility.Collapsed, hint.Visibility);
        }
        foreach (var text in new[] { "", "19", "100001", "999999999999999999", "-20", "20.5", "abc", " 20" })
        {
            input.Text = text;
            Assert.Contains("恢复", hint.Text);
            Assert.Equal(Visibility.Visible, hint.Visibility);
            input.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Equal("30000", input.Text);
        }
        foreach (var text in new[] { "abc", "20.5", "-20", "20 GP", "100000" })
        {
            var paste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, text), false, DataFormats.UnicodeText)
            { RoutedEvent = DataObject.PastingEvent };
            input.RaiseEvent(paste);
            Assert.Equal(text != "100000", paste.CommandCancelled);
        }
    }

    /// <summary>验证大师联盟真实控件的初始值、任务互斥与取消，并按需导出明暗主题离屏预览。</summary>
    private static void VerifyMasterLeagueTab(MainWindow window)
    {
        var tabs = (TabControl)window.FindName("MainTabControl");
        var previous = tabs.SelectedItem ?? tabs.Items[0];
        var league = (TabItem)window.FindName("MasterLeagueTab");
        var check = window.MasterLeagueView.MasterLeagueAutoFormationCheck;
        var retry = window.MasterLeagueView.MasterLeagueRetryDefeatedCheck;
        Assert.False(retry.IsChecked);
        retry.IsChecked = true;
        Assert.True(retry.IsChecked);
        retry.IsChecked = false;
        var button = window.MasterLeagueView.MasterLeagueStartButton;
        var panel = (StackPanel)league.Content;
        Assert.False(check.IsChecked);
        Assert.Equal("请在非战斗界面使用", ((TextBlock)panel.Children[0]).Text);
        var optionRow = (StackPanel)panel.Children[1];
        Assert.Same(check, optionRow.Children[0]);
        Assert.Equal("进行自动编制", ((Label)optionRow.Children[1]).Content);
        Assert.Equal("刷新挑战失败的对手", ((Label)((StackPanel)panel.Children[2]).Children[1]).Content);
        check.IsChecked = true;
        Assert.True(check.IsChecked);
        check.IsChecked = false;
        tabs.SelectedItem = league;
        var content = (FrameworkElement)window.Content;
        foreach (var width in new[] { 1080, 1280 })
        {
            content.Measure(new Size(width, 780));
            content.Arrange(new Rect(0, 0, width, 780));
            content.UpdateLayout();
            Assert.Same(league.Content, tabs.SelectedContent);
            Assert.True(check.ActualHeight > 0);
            Assert.InRange(check.ActualWidth, 1, panel.ActualWidth);
            var output = Environment.GetEnvironmentVariable("GGEA_VISUAL_OUTPUT_DIRECTORY");
            if (!string.IsNullOrEmpty(output))
            {
                System.IO.Directory.CreateDirectory(output);
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(window.Background, null, new Rect(0, 0, width, 780));
                    drawing.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, width, 780));
                }
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, 780, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                var theme = ((GGEA.App.App)Application.Current).IsDarkMode ? "dark" : "light";
                using var stream = System.IO.File.Create(System.IO.Path.Combine(output, $"master-league-{theme}-{width}.png"));
                encoder.Save(stream);
            }
        }
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Invoke(string name) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, null);
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        // 未连接设备时只更新提示；其他任务持有租约时禁止新的联盟操作。
        Assert.True(((Task)Invoke("StartMasterLeagueAsync")!).IsCompletedSuccessfully);
        Assert.Contains("连接", window.MasterLeagueView.MasterLeagueStatusText.Text);
        using (var lease = TryBeginExecution(window)!)
        {
            Assert.False(check.IsEnabled);
            Assert.False(retry.IsEnabled);
            Assert.False(button.IsEnabled);
            using var cancel = new CancellationTokenSource();
            Set("_masterLeagueCts", cancel);
            Invoke("UpdateBusyState");
            Assert.True(button.IsEnabled);
            Assert.False(window.FierceEnemyAssaultView.FierceEnemyAssaultStartButton.IsEnabled);
            Assert.True(((Task)Invoke("StartMasterLeagueAsync")!).IsCompletedSuccessfully);
            Assert.True(cancel.IsCancellationRequested);
            Assert.False(button.IsEnabled);
            Set("_masterLeagueCts", null);
        }
        button.Content = "开始大师联盟";
        window.MasterLeagueView.MasterLeagueStatusText.Text = "尚未开始。";
        Assert.True(check.IsEnabled);
        Assert.True(button.IsEnabled);
        tabs.SelectedItem = previous;
    }

    // 反射调用须显式传入可选参数，沿用窗口默认的设备诊断行为。
    private static IDisposable? TryBeginExecution(MainWindow window) =>
        (IDisposable?)typeof(MainWindow).GetMethod("TryBeginExecution",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, [true]);

    /// <summary>真实入口验证缺少设备、任务互斥及中止；不接触游戏或启动额外执行。</summary>
    private static void VerifyBallFactoryEntrySafety()
    {
        var window = new MainWindow();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Invoke(string name) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, null);
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        var input = window.BallFactoryView.BallFactoryGpBox;
        var button = window.BallFactoryView.BallFactoryStartButton;
        var status = window.BallFactoryView.BallFactoryStatusText;
        input.Text = "30010";
        Assert.True(((Task)Invoke("StartBallFactoryAsync")!).IsCompletedSuccessfully);
        Assert.Equal("30020", input.Text);
        Assert.Contains("连接", status.Text);
        Assert.True(button.IsEnabled);
        using (var lease = TryBeginExecution(window)!)
        {
            Assert.False(input.IsEnabled);
            Assert.False(button.IsEnabled);
            status.Text = "existing-operation";
            Assert.True(((Task)Invoke("StartBallFactoryAsync")!).IsCompletedSuccessfully);
            Assert.Equal("existing-operation", status.Text);
            using var cancel = new CancellationTokenSource();
            Set("_ballFactoryRunning", true);
            Set("_ballFactoryCts", cancel);
            Invoke("UpdateBusyState");
            Assert.True(button.IsEnabled);
            Assert.False(window.DailyView.DailyStartButton.IsEnabled);
            Assert.False(window.ScoutView.ScoutStartButton.IsEnabled);
            Assert.True(((Task)Invoke("StartBallFactoryAsync")!).IsCompletedSuccessfully);
            Assert.True(cancel.IsCancellationRequested);
            Assert.Equal("正在停止…", button.Content);
            Assert.False(button.IsEnabled);
            Set("_ballFactoryRunning", false);
            Set("_ballFactoryCts", null);
        }
        Assert.True(input.IsEnabled);
        Assert.True(button.IsEnabled);
    }

    /// <summary>绕过禁用控件直接调用入口，验证设备、配置和执行租约仍不改变。</summary>
    private static void VerifyExecutionIsolation()
    {
        var window = new MainWindow();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Invoke(string name, params object[] args) =>
            typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, args);
        object? Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window);
        var combo = (ComboBox)window.FindName("DeviceCombo");
        var devices = new[]
        {
            new GGEA.App.Device.AdbDevice("device-a", "device", "") { Brand = "MuMu" },
            new GGEA.App.Device.AdbDevice("device-b", "device", "") { Brand = "雷电" },
        };
        combo.ItemsSource = devices;
        combo.SelectedItem = devices[0];
        var originalConfig = (GGEA.App.Config.AppConfig)Get("_config")!;
        using (var lease = TryBeginExecution(window)!)
        {
            var snapshot = (GGEA.App.Config.AppConfig)Get("_config")!;
            Assert.NotSame(originalConfig, snapshot);
            originalConfig.AdbPath = "changed-outside-session";
            Assert.NotEqual(originalConfig.AdbPath, snapshot.AdbPath);
            Assert.False(combo.IsEnabled);
            Assert.False(((Button)window.FindName("SettingsButton")).IsEnabled);
            Assert.False(window.AutoProgressView.AutoProgressStartButton.IsEnabled);
            Assert.False(window.AutoProgressView.AutoProgressOptionsPanel.IsEnabled);
            Assert.True(((Task)Invoke("StartAutoProgressAsync")!).IsCompletedSuccessfully);
            Assert.True(((Button)window.FindName("ThemeToggleButton")).IsEnabled);
            combo.SelectedItem = devices[1];
            Assert.Same(devices[0], combo.SelectedItem);
            Assert.Equal("device-a", Get("_preferredDeviceSerial"));
            var daily = (Task)Invoke("StartDailyQueueAsync")!;
            Assert.True(daily.IsCompletedSuccessfully);
#if DEBUG
            Assert.False(window.DevelopmentPreviewStart.IsEnabled);
            Assert.True(((Task)Invoke("RunDevelopmentPreviewAsync")!).IsCompletedSuccessfully);
#endif
            Assert.Same(snapshot, Get("_config"));
            foreach (var name in new[] { "SettingsButton_Click", "RefreshButton_Click",
                         "AutoFarmStartButton_Click", "StartGameButton_Click", "ScreenshotButton_Click",
                         "TapButton_Click", "SwipeButton_Click", "TestTemplateButton_Click" })
            {
                var task = (Task)Invoke(name + "CoreAsync", window, new RoutedEventArgs())!;
                Assert.True(task.IsCompletedSuccessfully);
                Assert.Same(snapshot, Get("_config"));
            }
            // 内部刷新/收尾更新 UI 不拥有租约，不能提前开放自动化入口。
            Invoke("UpdateBusyState");
            Assert.Null(TryBeginExecution(window));
            Assert.False(window.DailyView.DailyStartButton.IsEnabled);
            ((Button)window.FindName("ThemeToggleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(snapshot, Get("_config"));
        }
        Assert.True(combo.IsEnabled);
        Assert.True(((Button)window.FindName("SettingsButton")).IsEnabled);
        using var next = TryBeginExecution(window);
        Assert.NotNull(next);
    }

    private static GGEA.App.Device.AutomationDevice CreateOfflineDevice() =>
        new(new GGEA.App.Device.AdbService("must-not-run.exe", new TestLog()));

    /// <summary>原目标消失后，真实按钮入口必须保留目标意图并拒绝默认启动，不能接触其他实例。</summary>
    private static void VerifyMissingTargetBlocksDefaultLaunch()
    {
        var window = new MainWindow();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        void Set(string name, object value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        var adb = new FakeAdbService([]);
        var launched = false;
        Set("_adb", CreateOfflineDevice());
        Set("_emulator", new GGEA.App.Device.EmulatorService(adb, new TestLog(), (_, _) => launched = true));
        Set("_preferredDeviceSerial", "missing-target");
        var task = (Task)typeof(MainWindow).GetMethod("StartGameButton_ClickCoreAsync", flags)!
            .Invoke(window, [window, new RoutedEventArgs()])!;
        Assert.True(task.IsCompletedSuccessfully);
        Assert.False(launched);
        Assert.Empty(adb.LaunchedApps);
        Assert.Null(((ComboBox)window.FindName("DeviceCombo")).SelectedItem);
        Assert.Contains("明确选择", ((TextBlock)window.FindName("ConnectionStateText")).Text);
        Assert.Equal("missing-target", typeof(MainWindow).GetField("_preferredDeviceSerial", flags)!.GetValue(window));
    }

    /// <summary>在真实 WPF 控件上验证停止按钮、重启门禁及关闭等待期间的状态。</summary>
    private static void VerifyTaskShutdown()
    {
        using var context = new TestUiContext();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        Exception? failure = null;
        var window = new MainWindow();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        void Set(string name, object value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        object Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
        async Task Verify()
        {
            try
            {
                using var daily = new CancellationTokenSource();
                using var farm = new CancellationTokenSource();
                using var start = new CancellationTokenSource();
                Set("_dailyCts", daily);
                Set("_autoFarmCts", farm);
                Set("_startCts", start);
                Set("_dailyRunning", true);
                var button = window.DailyView.DailyStartButton;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(daily.IsCancellationRequested);
                Assert.Equal("正在停止…", button.Content);
                typeof(MainWindow).GetMethod("UpdateBusyState", flags)!.Invoke(window, null);
                Assert.False(button.IsEnabled);
                Assert.False(((Button)window.FindName("StartGameButton")).IsEnabled);
                Assert.False(((Button)window.FindName("SettingsButton")).IsEnabled);

                var lifetime = (WindowTaskLifetime)Get("_windowTasks");
                var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var task = lifetime.RunAsync(async () =>
                {
                    try { await Task.Delay(Timeout.Infinite, lifetime.Token); }
                    catch (OperationCanceledException) { }
                    finally { await cleanup.Task; }
                });
                var closing = new System.ComponentModel.CancelEventArgs();
                typeof(MainWindow).GetMethod("Window_Closing", flags)!.Invoke(window, [window, closing]);
                Assert.True(closing.Cancel);
                Assert.True(lifetime.IsStopping);
                Assert.True(farm.IsCancellationRequested);
                Assert.True(start.IsCancellationRequested);
                Assert.False(window.IsEnabled);
                Assert.False((bool)Get("_windowClosed"));
                Assert.False(task.IsCompleted);
                cleanup.SetResult();
                await task;
                // async void 关闭事件可能经过多层续体；一次 Yield 不代表事件已完成。
                await context.WaitForOperationsAsync();
                Assert.True((bool)Get("_windowClosed"));
            }
            catch (Exception ex) { failure = ex; }

        }
        try
        {
            var verification = Verify();
            while (!verification.IsCompleted) context.RunNext();
            verification.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>仅调度受测任务续体，避免触发 Application 的全局启动和真实设备探测。</summary>
    private sealed class TestUiContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
        private int _operations;
        private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>跟踪 async void 事件生命周期，防止事件尚未结束就销毁测试上下文。</summary>
        public override void OperationStarted()
        {
            if (_operations++ == 0)
                _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public override void OperationCompleted()
        {
            if (--_operations == 0) _idle.SetResult();
        }
        public Task WaitForOperationsAsync() => _operations == 0
            ? Task.CompletedTask
            : _idle.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));
        public void RunNext()
        {
            if (!_queue.TryTake(out var action, TimeSpan.FromSeconds(10)))
                throw new TimeoutException("窗口收尾续体未返回");
            action();
        }
        public void Dispose() => _queue.Dispose();
    }

    // 模拟 MuMu 的两个 ADB 地址，验证窗口刷新后直接选中去重结果并显示连接状态。
    private static void VerifyRefreshSelectsSingleInstance()
    {
        var window = new MainWindow();
        var adb = new FakeAdbService([], ["emulator-5556", "127.0.0.1:16416"]);
        var id = Guid.NewGuid().ToString();
        adb.BootIds["emulator-5556"] = adb.BootIds["127.0.0.1:16416"] = id;
        var adapter = new GGEA.App.Device.GenericEmulatorAdapter(
            GGEA.App.Device.EmulatorTypes.GetProfile("custom"), adb, new TestLog(), (_, _) => { });
        adapter.ReadShadowedAdbPorts = _ => [];
        adapter.ReadMuMuListeningPorts = () => [];
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(MainWindow).GetField("_adb", flags)!.SetValue(window, CreateOfflineDevice());
        typeof(MainWindow).GetField("_emulatorAdapter", flags)!.SetValue(window, adapter);
        var refresh = (Task<bool>)typeof(MainWindow).GetMethod("RefreshDevicesAsync", flags)!
            .Invoke(window, [CancellationToken.None, true, false])!;
        Assert.True(refresh.GetAwaiter().GetResult());
        var selected = Assert.IsType<GGEA.App.Device.AdbDevice>(window.DeviceCombo.SelectedItem);
        Assert.Single(window.DeviceCombo.Items);
        Assert.Equal("emulator-5556", selected.Serial);
        Assert.Equal("已连接", window.ConnectionStateText.Text);
        Assert.Empty(adb.LaunchedApps);
    }

    /// <summary>实际下拉切换须同步任务兼容性与简短状态，并保留默认和手动勾选意愿。</summary>
    private static void VerifyDeviceSelectionState(MainWindow window)
    {
        var combo = (ComboBox)window.FindName("DeviceCombo");
        var task = window.DailyView.DailyTaskList.Items.Cast<GGEA.App.Tasks.DailyTaskItem>()
            .Single(item => item.Kind == GGEA.App.Tasks.DailyTaskKind.DevelopOnce);
        Assert.True(task.IsChecked);
        Assert.True(task.IsSupported);
        var devices = new[]
        {
            new GGEA.App.Device.AdbDevice("ld", "device", "") { Brand = "雷电" },
            new GGEA.App.Device.AdbDevice("mumu", "device", "") { Brand = "MuMu" },
        };
        combo.ItemsSource = devices;
        combo.SelectedItem = devices[0];
        Assert.True(task.IsSupported);
        combo.SelectedItem = devices[1];
        Assert.True(task.IsSupported);
        Assert.True(task.IsChecked);
        Assert.Equal("已连接", ((TextBlock)window.FindName("ConnectionStateText")).Text);
        Assert.Equal("设备已连接", ((TextBlock)window.FindName("AccountStatusText")).Text);
        task.IsChecked = false;
        combo.SelectedItem = devices[0];
        combo.SelectedItem = devices[1];
        Assert.False(task.IsChecked);
        combo.ItemsSource = null;
        task.IsChecked = true;
    }

    /// <summary>真实控件显示离线原因，启动入口拒绝离线目标，重连按钮受设备执行锁约束。</summary>
    private static void VerifyOfflineDeviceRecovery(MainWindow window)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Invoke(string name, params object[] args) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, args);
        var combo = (ComboBox)window.FindName("DeviceCombo");
        var reconnect = (Button)window.FindName("ReconnectButton");
        var offline = new GGEA.App.Device.AdbDevice("127.0.0.1:16384", "offline", "SM_S9210");
        combo.ItemsSource = new[] { offline };
        combo.SelectedItem = offline;
        Assert.Contains("设备离线", ((TextBlock)window.FindName("ConnectionStateText")).Text);
        Assert.Contains("重连", ((TextBlock)window.FindName("DeviceStatusText")).Text);
        Assert.True(reconnect.IsEnabled);
        using (TryBeginExecution(window)!)
        {
            Assert.False(reconnect.IsEnabled);
            Assert.True(((Task)Invoke("ReconnectButton_ClickCoreAsync", window, new RoutedEventArgs())!).IsCompletedSuccessfully);
            Assert.Same(offline, combo.SelectedItem);
        }
        Assert.True(reconnect.IsEnabled);
        typeof(MainWindow).GetField("_adb", flags)!.SetValue(window, CreateOfflineDevice());
        Assert.True(((Task)Invoke("StartGameButton_ClickCoreAsync", window, new RoutedEventArgs())!).IsCompletedSuccessfully);
        // 列表记录是离线状态；开始时 ADB 不可用，窗口应显示本次核验失败及具体目标。
        Assert.StartsWith($"无法核验设备 {offline.Serial}，请检查 ADB 连接后重试。", window.ConnectionStateText.Text);
        Assert.Same(offline, combo.SelectedItem);
        Assert.True(reconnect.IsEnabled);
        typeof(MainWindow).GetField("_adb", flags)!.SetValue(window, null);

        // 导出真实 WPF 设备卡片，检查按钮加入后的宽度与错误提示；不访问模拟器。
        var output = Environment.GetEnvironmentVariable("GGEA_VISUAL_OUTPUT_DIRECTORY");
        if (!string.IsNullOrEmpty(output))
        {
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(1080, 780));
            content.Arrange(new Rect(0, 0, 1080, 780));
            content.UpdateLayout();
            var card = (FrameworkElement)((FrameworkElement)((FrameworkElement)combo.Parent).Parent).Parent;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth),
                (int)Math.Ceiling(card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(card);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = System.IO.File.Create(System.IO.Path.Combine(output, "device-offline.png"));
            encoder.Save(stream);
        }
        combo.SelectedItem = null;
        Assert.False(reconnect.IsEnabled);
        combo.ItemsSource = null;
    }

    /// <summary>按下状态不得移动内容或降低整个内容的透明度；选中标记与外框必须同心。</summary>
    private static void VerifyControlGeometry(Application app)
    {
        foreach (var content in new object[] { "设置", new Border { Width = 20, Height = 22 } })
        {
            var button = new PressProbeButton { Style = (Style)app.FindResource("ButtonSecondary"), Content = content };
            button.Measure(new Size(100, 40));
            button.Arrange(new Rect(0, 0, 100, 40));
            button.UpdateLayout();
            var border = (Border)button.Template.FindName("ButtonBorder", button);
            var presenter = (ContentPresenter)border.Child;
            var before = presenter.TransformToAncestor(button).TransformBounds(new Rect(presenter.RenderSize));
            button.Press(true);
            button.UpdateLayout();
            var after = presenter.TransformToAncestor(button).TransformBounds(new Rect(presenter.RenderSize));
            Assert.Equal(before, after);
            Assert.Equal(1.0, border.Opacity);
            button.Press(false);
        }

        var checkBox = new CheckBox { Style = (Style)app.FindResource("TaskCheckBox"), IsChecked = true };
        checkBox.Measure(new Size(30, 30));
        checkBox.Arrange(new Rect(0, 0, 30, 30));
        checkBox.UpdateLayout();
        var box = (Border)checkBox.Template.FindName("BoxBorder", checkBox);
        var mark = (System.Windows.Shapes.Path)checkBox.Template.FindName("CheckMark", checkBox);
        var boxRect = box.TransformToAncestor(checkBox).TransformBounds(new Rect(box.RenderSize));
        var markRect = mark.TransformToAncestor(checkBox).TransformBounds(mark.Data.Bounds);
        Assert.Equal(boxRect.Left + boxRect.Width / 2, markRect.Left + markRect.Width / 2);
        Assert.Equal(boxRect.Top + boxRect.Height / 2, markRect.Top + markRect.Height / 2);
    }

    /// <summary>长短列表及不同窗口宽度下，表头与每一列的实际勾选框中心应保持一致。</summary>
    private static void VerifyHardColumnAlignment(MainWindow window)
    {
        window.ApConsumptionView.ApSelectMode.IsChecked = true;
        var list = window.ApConsumptionView.ApWorkList;
        var originalItems = list.ItemsSource;
        var content = (FrameworkElement)window.Content;
        foreach (var width in new[] { 1080, 1280 })
        foreach (var count in new[] { 1, 12 })
        {
            list.ItemsSource = Enumerable.Range(1, count).Select(i => new GGEA.App.Tasks.ApConsumptionWorkItem
                { WorkId = i, Work = "测试作品", HardCount = 5 }).ToArray();
            content.Measure(new Size(width, 780));
            content.Arrange(new Rect(0, 0, width, 780));
            content.UpdateLayout();
            var boxes = Descendants(list).OfType<CheckBox>().Take(6).ToArray();
            Assert.Equal(6, boxes.Length);
            for (var i = 0; i < boxes.Length; i++)
            {
                var label = i == 5 ? "EX" : $"Hard{i + 1}";
                var header = Descendants(window.ApConsumptionView.ApColumnButtons).OfType<TextBlock>().Single(t => t.Text == label);
                var labelBounds = header.TransformToAncestor(content).TransformBounds(new Rect(header.RenderSize));
                var boxBounds = boxes[i].TransformToAncestor(content).TransformBounds(new Rect(boxes[i].RenderSize));
                // 奇数宽文字居中时会有半像素舍入，容差限定为 1 DIP。
                Assert.InRange(Math.Abs(labelBounds.Left + labelBounds.Width / 2 - boxBounds.Left - boxBounds.Width / 2), 0, 1);
            }
        }
        list.ItemsSource = originalItems;
    }

    /// <summary>遍历实际生成的控件树，避免通过写死位置推断列是否对齐。</summary>
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    /// <summary>离屏设置 ButtonBase 的真实按下状态，验证模板触发器而不模拟外部输入。</summary>
    private sealed class PressProbeButton : Button
    {
        public void Press(bool pressed) => IsPressed = pressed;
    }

}
