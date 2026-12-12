using System.Reflection;
using System.Text.Json;
using BiliDownloader.WinUI.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliDownloader.WinUI.Services;

public static class NativeAcceptance
{
    public static async Task CaptureAsync(Window window, FrameworkElement root, TitleBar title, NavigationView navigation, Frame frame)
    {
        string output = Environment.GetEnvironmentVariable("BILI_ACCEPTANCE_OUTPUT") ?? Path.Combine(Path.GetTempPath(), "bili-winui-acceptance");
        Directory.CreateDirectory(output);
        string[] stateChecks = [];
        var snapshots = new List<object>();
        var uiChecks = new List<string>();
        var controls = new List<object>();
        var layoutCoverage = new List<object>();
        IEnumerable<FrameworkElement> Elements(DependencyObject node)
        {
            if (node is FrameworkElement element) yield return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var child in Elements(VisualTreeHelper.GetChild(node, i))) yield return child;
        }
        bool Visible(FrameworkElement element)
        {
            // Minimal navigation keeps its off-canvas item containers in the
            // visual tree while the pane is closed (including its animation).
            if (element is NavigationViewItem && navigation.DisplayMode == NavigationViewDisplayMode.Minimal && !navigation.IsPaneOpen) return false;
            for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is UIElement ui && ui.Visibility == Visibility.Collapsed) return false;
            return element.ActualWidth > 0 && element.ActualHeight > 0;
        }
        void Check(bool ok, string name)
        {
            if (!ok)
            {
                File.WriteAllText(Path.Combine(output, "native-failure.json"), JsonSerializer.Serialize(new { check = name,
                    viewport_width = (frame.Content as FrameworkElement)?.ActualWidth,
                    root_width = root.ActualWidth,
                    window_width = window.AppWindow.Size.Width,
                    navigation_mode = navigation.DisplayMode.ToString(),
                    wide_layout = App.Session.Download.WideLayout,
                    selected_parts = App.Session.Download.SelectedParts.ToArray(),
                    applying = App.Session.Download.ApplyingConfiguration,
                    enabled = App.Session.Download.CanEditSpecification,
                    part_lists = Elements(frame).OfType<ListView>().Where(l => l.Name == "PartsList").Select(l => new {
                        items = l.Items.Count, selected = l.SelectedItems.Count, l.IsEnabled, l.IsLoaded }) }));
                throw new InvalidOperationException("Native UI acceptance: " + name);
            }
            uiChecks.Add(name);
        }
        async Task Snapshot(string name, bool fixture)
        {
            root.UpdateLayout();
            await Task.Delay(250);
            var items = new List<object>();
            foreach (var element in Elements(root))
            {
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(element);
                var origin = element.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
                string id = AutomationProperties.GetAutomationId(element);
                if (Visible(element) && !string.IsNullOrEmpty(id) && id != "GlobalStatus")
                    Check(origin.X >= -1 && origin.X + element.ActualWidth <= root.ActualWidth + 1, name + "/" + id + "_fits_horizontally");
                if (peer is not null)
                    items.Add(new { type = element.GetType().FullName, element_name = element.Name, automation_id = id,
                        name = peer.GetName(), control_type = peer.GetAutomationControlType().ToString(),
                        x = origin.X, y = origin.Y, width = element.ActualWidth, height = element.ActualHeight, visible = Visible(element) });
            }
            int windows = NativeWindowCapture.VisibleWindowCount();
            Check(windows == 1, name + "/single_native_window");
            await NativeWindowCapture.CaptureAsync(window, Path.Combine(output, name + ".png"));
            await NativeWindowCapture.CaptureContentAsync(root, Path.Combine(output, name + "-content.png"));
            snapshots.Add(new { name, fixture, theme = root.ActualTheme.ToString(), width = root.ActualWidth, height = root.ActualHeight, visible_window_count = windows, controls = items });
            controls.AddRange(items);
        }
        async Task InvokeButton(string content)
        {
            var button = Elements(frame).OfType<Button>().First(b => b.Content as string == content && Visible(b));
            button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 });
            root.UpdateLayout();
            await Task.Delay(150);
            var peer = new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Task.Delay(50);
        }
        void ScrollTop()
        {
            Elements(frame).OfType<ScrollViewer>().First(s => s.Name == "EditorScroll").ChangeView(null, 0, null, true);
        }

        if (Environment.GetCommandLineArgs().Contains("--ui-regression"))
            stateChecks = await FrontendStateAcceptance.RunAsync(root.DispatcherQueue, async (fixtureModel, name) =>
            {
                var page = (Page)frame.Content;
                object originalContext = page.DataContext;
                try { page.DataContext = fixtureModel; ScrollTop(); await Snapshot(name, true); }
                finally { page.DataContext = originalContext; }
            });

        var session = App.Session;
        var model = session.Download;
        ElementTheme originalTheme = root.RequestedTheme;
        var initialSize = window.AppWindow.Size;
        var themes = new List<string>();
        await Task.Delay(250);
        root.RequestedTheme = ElementTheme.Light;
        var inputBox = Elements(frame).OfType<TextBox>().First(e => AutomationProperties.GetAutomationId(e) == "VideoInput");
        const string shareText = "【华强卖瓜-大厂版】\nhttps://www.bilibili.com/video/BV1kkbC6eEgm/?share_source=copy_web";
        inputBox.Text = shareText;
        await Task.Delay(50);
        Check(inputBox.AcceptsReturn && model.Input.Replace("\r\n", "\n").Replace('\r', '\n') == shareText && model.CanParse,
            "multiline_share_text_reaches_parse_input");
        await Snapshot("share-text-light", true);
        root.RequestedTheme = ElementTheme.Dark;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(640 * root.XamlRoot.RasterizationScale), (int)(480 * root.XamlRoot.RasterizationScale)));
        await Task.Delay(250);
        await Snapshot("share-text-narrow-dark", true);
        window.AppWindow.Resize(initialSize);
        root.RequestedTheme = originalTheme;
        model.Input = "";
        await Task.Delay(250);
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            root.RequestedTheme = theme;
            themes.Add(root.ActualTheme.ToString());
            await Snapshot("download-" + theme.ToString().ToLowerInvariant(), false);
        }
        root.RequestedTheme = ElementTheme.Light;
        model.Input = "invalid";
        await session.ExecuteAsync(model.ParseAsync);
        bool invalidInputHandled = session.Shell.Severity == InfoBarSeverity.Error && !model.CanDownload;
        await Snapshot("input-error", false);
        model.Input = "";
        session.Shell.Notify("原生验收：跨页状态保留");
        var editPreferences = Elements(frame).OfType<HyperlinkButton>().Single(b => AutomationProperties.GetAutomationId(b) == "EditPreferences");
        var settingsPeer = new HyperlinkButtonAutomationPeer(editPreferences);
        ((IInvokeProvider)settingsPeer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(250);
        Check(frame.Content is Views.SettingsPage, "native_preferences_link_opens_settings");
        string? settingsPage = frame.Content?.GetType().FullName;
        session.Settings.DownloadDirectory = Path.Combine(output, "draft-downloads");
        session.Settings.ThemeIndex = 2;
        navigation.SelectedItem = navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "account");
        await Task.Delay(250);
        string? accountPage = frame.Content?.GetType().FullName;
        bool statusPreserved = session.Shell.Message == "原生验收：跨页状态保留";
        session.Shell.IsOpen = false;
        await Snapshot("account-dark", false);
        if (Environment.GetCommandLineArgs().Contains("--ui-regression"))
        {
            var accountView = (Page)frame.Content!;
            object? accountContext = accountView.DataContext;
            var feedbackAccount = new ViewModels.AccountViewModel(session);
            feedbackAccount.ApplyStatus(new LoginStatus("verified", "测试夹具：登录凭据已验证", "native-feedback-fixture"));
            accountView.DataContext = feedbackAccount;
            foreach (var (severity, text) in new[] {
                (InfoBarSeverity.Success, "验证成功，当前登录状态有效。"),
                (InfoBarSeverity.Warning, "部分项目未处理，请查看结果。"),
                (InfoBarSeverity.Error, "操作失败，请检查网络后重试。") })
            {
                session.Shell.Notify(text, severity); root.UpdateLayout();
                var banner = Elements(root).OfType<InfoBar>().Single(b => AutomationProperties.GetAutomationId(b) == "GlobalStatus");
                Check(banner.IsOpen && banner.Severity == severity && Visible(banner), "native_banner_" + severity + "_visible");
                await Snapshot("account-feedback-" + severity.ToString().ToLowerInvariant(), true);
            }
            accountView.DataContext = accountContext;
            session.Shell.IsOpen = false;
        }
        navigation.SelectedItem = navigation.SettingsItem;
        await Task.Delay(250);
        Check(session.Settings.HasChanges && session.Settings.DownloadDirectory.EndsWith("draft-downloads"), "settings_draft_survives_real_navigation");
        await Snapshot("settings-draft-dark", false);
        session.ApplySettings(Protocol.Read<AppSettings>(await session.Client.RequestAsync("settings.get")), discardDraft: true);
        root.RequestedTheme = ElementTheme.Light;
        await Snapshot("settings-light", false);
        var originalPreferences = Protocol.Read<AppSettings>(await session.Client.RequestAsync("settings.get"));
        var preferences = Elements(frame).OfType<Expander>().Single(e => AutomationProperties.GetAutomationId(e) == "DownloadPreferences");
        preferences.IsExpanded = true;
        await Task.Delay(150);
        var remember = Elements(frame).OfType<ToggleSwitch>().Single(e => AutomationProperties.GetAutomationId(e) == "RememberDownloadPreferences");
        var defaultMode = Elements(frame).OfType<ComboBox>().Single(e => AutomationProperties.GetAutomationId(e) == "PreferredDownloadMode");
        var defaultQuality = Elements(frame).OfType<ComboBox>().Single(e => AutomationProperties.GetAutomationId(e) == "PreferredQuality");
        Check(new ToggleSwitchAutomationPeer(remember).GetPattern(PatternInterface.Toggle) is IToggleProvider, "remember_preference_has_native_toggle_semantics");
        Check(new ComboBoxAutomationPeer(defaultQuality).GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider, "quality_preference_has_native_combobox_semantics");
        if (remember.IsOn) ((IToggleProvider)new ToggleSwitchAutomationPeer(remember).GetPattern(PatternInterface.Toggle)).Toggle();
        defaultMode.SelectedIndex = 1;
        defaultQuality.SelectedItem = session.Settings.QualityOptions.Single(q => q.Height == 1080);
        Check(session.Settings is { HasChanges: true, RememberDownloadPreferences: false, DownloadModeIndex: 1 } && session.Settings.PreferredQuality?.Height == 1080,
            "native_preference_controls_update_settings_draft");
        preferences.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
        await Snapshot("preferences-light", false);
        await InvokeButton("保存设置");
        for (int i = 0; i < 100 && session.Settings.HasChanges; i++) await Task.Delay(20);
        var savedPreferences = Protocol.Read<AppSettings>(await session.Client.RequestAsync("settings.get"));
        Check(!session.Settings.HasChanges && savedPreferences is { RememberDownloadPreferences: false, DownloadMode: "audio_mp3", PreferredQuality: 1080 } && model.ModeIndex == 1,
            "native_save_button_persists_preferences_to_real_backend");
        root.RequestedTheme = ElementTheme.Dark;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(640 * root.XamlRoot.RasterizationScale), (int)(480 * root.XamlRoot.RasterizationScale)));
        await Task.Delay(200);
        defaultQuality.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        Check(defaultQuality.Focus(FocusState.Keyboard), "quality_preference_accepts_keyboard_focus");
        await Snapshot("preferences-narrow-dark", false);
        window.AppWindow.Resize(initialSize);
        await session.UpdateSettingsAsync(new { remember_download_preferences = originalPreferences.RememberDownloadPreferences,
            download_mode = originalPreferences.DownloadMode, preferred_quality = originalPreferences.PreferredQuality }, discardDraft: true);
        preferences.IsExpanded = false;
        root.RequestedTheme = ElementTheme.Light;
        navigation.SelectedItem = navigation.MenuItems[0];
        await Task.Delay(250);
        model.Input = "BV1nativeFixture";
        var video = new VideoInfo("native-fixture", 1, "原生界面验收示例：长标题与多分 P 的下载流程", "示例 UP 主", 3723, "BV1nativeFixture", 1, false,
            [new(1, "第一部分：准备与开始", 123, "p1"), new(2, "第二部分：较长的中文分 P 标题也应该完整显示并可选择", 3600, "p2")],
            [new("0", "最佳可用画质", null, "per_part"), new("1", "1080p", 1080, "per_part")]);
        var batchA = new ViewModels.BatchInputRow(new("fixture-a", "解析成功", video));
        var batchB = new ViewModels.BatchInputRow(new("fixture-b", "解析成功", video with { ParseId = "native-batch-b", Title = "第二项：仅下载 MP3" }));
        foreach (var row in new[] { batchA, batchB })
        {
            row.UseDefaults(new(0, null, output, [1])); model.BatchItems.Add(row);
        }
        model.ConfigureBatch(batchA); model.ModeIndex = 0;
        model.SelectedFormat = model.Formats.Single(f => f.Height == 1080);
        model.SelectedParts.UnionWith([1, 2]); model.SaveBatchDraft();
        model.ConfigureBatch(batchB); model.ModeIndex = 1;
        model.DownloadDirectory = Path.Combine(output, "第二项音频目录");
        model.ConfigureBatch(batchA);
        await model.WaitForPreferenceSaveAsync();
        Check(model.SelectedParts.SetEquals([1, 2]) && model.SelectedFormat?.Height == 1080 &&
            model.ModeIndex == 0 && batchB.ConfigurationSummary.Contains("MP3"), "native_batch_switch_preserves_independent_drafts");
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1024 * root.XamlRoot.RasterizationScale), (int)(800 * root.XamlRoot.RasterizationScale)));
        root.RequestedTheme = ElementTheme.Light;
        await Task.Delay(300);
        session.Shell.IsOpen = false;
        model.EditingBatch = false;
        await Snapshot("batch-drafts-light", true);
        Check(Elements(frame).OfType<TextBlock>().Any(t => t.Text == batchA.ConfigurationSummary), "native_batch_summary_is_rendered");
        root.RequestedTheme = ElementTheme.Dark;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(640 * root.XamlRoot.RasterizationScale), (int)(480 * root.XamlRoot.RasterizationScale)));
        await Task.Delay(300);
        await Snapshot("batch-drafts-narrow-dark", true);
        model.ConfigureBatch(batchB);
        Elements(frame).First(e => AutomationProperties.GetAutomationId(e) == "DownloadMode").StartBringIntoView(
            new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
        await Snapshot("batch-editor-narrow-dark", true);
        Check(model.ModeIndex == 1 && model.SelectedParts.SetEquals([1]), "native_batch_editor_restores_selected_part");
        model.EditingBatch = false;
        root.UpdateLayout();
        var configureButton = Elements(frame).OfType<Button>().First(b => b.Content as string == "配置" && b.DataContext == batchB);
        ((IInvokeProvider)new ButtonAutomationPeer(configureButton).GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(150);
        var modeControl = Elements(frame).OfType<ComboBox>().Single(c => AutomationProperties.GetAutomationId(c) == "DownloadMode");
        Check(model.EditorVisibility == Visibility.Visible && model.BatchListVisibility == Visibility.Collapsed && modeControl.FocusState != FocusState.Unfocused,
            "native_configure_opens_editor_and_moves_keyboard_focus");
        await Snapshot("batch-editor-focus-narrow-dark", true);
        await InvokeButton("完成配置");
        Check(model.BatchListVisibility == Visibility.Visible && model.EditorVisibility == Visibility.Collapsed, "native_done_returns_to_batch_list");
        var batchSubmit = Elements(frame).First(e => AutomationProperties.GetAutomationId(e) == "AddBatch");
        var batchSubmitPoint = batchSubmit.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        Check(batchSubmitPoint.Y >= 0 && batchSubmitPoint.Y + batchSubmit.ActualHeight <= root.ActualHeight, "native_batch_submit_stays_in_narrow_viewport");
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1280 * root.XamlRoot.RasterizationScale), (int)(800 * root.XamlRoot.RasterizationScale)));
        root.RequestedTheme = ElementTheme.Light;
        await Task.Delay(250);
        root.UpdateLayout();
        var currentPage = frame.Content as FrameworkElement ?? throw new InvalidOperationException("Download page is not loaded.");
        double availableWidth = currentPage.ActualWidth;
        bool expectsWide = availableWidth >= 900;
        layoutCoverage.Add(new { requested_window_width_dip = 1280, available_page_width_dip = availableWidth,
            actual_window_width = window.AppWindow.Size.Width, wide_covered = expectsWide });
        Check(model.WideLayout == expectsWide && model.BatchListVisibility == Visibility.Visible &&
            model.EditorVisibility == (expectsWide ? Visibility.Visible : Visibility.Collapsed),
            expectsWide ? "native_wide_batch_shows_list_and_editor_together" : "native_limited_viewport_retains_batch_list");
        await Snapshot(expectsWide ? "batch-editor-wide-light" : "batch-editor-limited-viewport-light", true);
        model.BatchItems.Clear();
        model.Input = "BV1nativeFixture2";
        model.ModeIndex = 0;
        await model.WaitForPreferenceSaveAsync();
        root.RequestedTheme = ElementTheme.Light;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1024 * root.XamlRoot.RasterizationScale), (int)(800 * root.XamlRoot.RasterizationScale)));
        await Task.Delay(300);
        model.ApplyVideo(video);
        ScrollTop();
        Check(model.WelcomeVisibility == Visibility.Collapsed && model.FooterVisibility == Visibility.Visible,
            "native_editor_replaces_preferences_preview");
        await Snapshot("parsed-light", true);
        var partsExpander = Elements(frame).OfType<Expander>().First(e => e.Header as string == model.SelectionSummary);
        partsExpander.IsExpanded = true;
        partsExpander.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
        await Task.Delay(150);
        await InvokeButton("全选");
        var selectedPartsList = Elements(frame).OfType<ListView>().Single(l => l.Name == "PartsList");
        Check(selectedPartsList.SelectedItems.Count == 2, "native_parts_selection_matches_model");
        Check(model.SelectedParts.SetEquals([1, 2]), "native_select_all");
        selectedPartsList.SelectedItems.Remove(selectedPartsList.Items[1]);
        await Task.Delay(50);
        Check(selectedPartsList.SelectedItems.Count == 1 && model.SelectedParts.SetEquals([1]), "native_control_deselect_updates_download_spec");
        await InvokeButton("清空选择");
        Check(model.SelectedParts.Count == 0 && !model.CanDownload, "native_clear_selection_disables_download");
        await InvokeButton("全选");
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(640 * root.XamlRoot.RasterizationScale), (int)(480 * root.XamlRoot.RasterizationScale)));
        await Task.Delay(300);
        string narrowNavigationMode = navigation.DisplayMode.ToString();
        ScrollTop();
        await Snapshot("parsed-narrow", true);
        var partsActions = Elements(frame).OfType<Button>().Single(b => b.Content as string == "清空选择");
        var editor = Elements(frame).OfType<ScrollViewer>().Single(v => v.Name == "EditorScroll");
        var partsActionsY = partsActions.TransformToVisual(editor).TransformPoint(default).Y;
        Check(partsActionsY >= 0 && partsActionsY + partsActions.ActualHeight <= editor.ActualHeight + 1,
            "native_narrow_parts_actions_fit_editor");
        var pinnedSubmit = Elements(frame).First(e => AutomationProperties.GetAutomationId(e) == "DownloadButton");
        var pinnedPoint = pinnedSubmit.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        Check(pinnedPoint.Y >= 0 && pinnedPoint.Y + pinnedSubmit.ActualHeight <= root.ActualHeight, "native_single_submit_stays_in_narrow_viewport");
        partsExpander.IsExpanded = false;
        model.ModeIndex = 1;
        var downloadButton = Elements(frame).First(e => AutomationProperties.GetAutomationId(e) == "DownloadButton");
        downloadButton.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 1 });
        await Snapshot("mp3-narrow", true);
        Check(model.FormatVisibility == Visibility.Collapsed, "native_mp3_quality_hidden");

        string sampleFile = Path.Combine(output, "示例文件.mp4");
        await File.WriteAllBytesAsync(sampleFile, []);
        model.ApplyResult(new BatchResult("native-single", "completed", [sampleFile], false, [new(1, "第一部分", "completed", [sampleFile], null)], output));
        await Snapshot("result-single-narrow", true);
        Check(model.DetailVisibility == Visibility.Collapsed && model.OutputPickerVisibility == Visibility.Collapsed && model.CanOpenFile, "native_compact_single_file_result");
        window.AppWindow.Resize(initialSize);
        await Task.Delay(250);
        root.RequestedTheme = ElementTheme.Dark;
        await Snapshot("result-single-dark", true);
        string otherFile = Path.Combine(output, "第二个示例文件.mp3");
        await File.WriteAllBytesAsync(otherFile, []);
        model.ApplyResult(new BatchResult("native-partial", "partial", [sampleFile, otherFile], true,
            [new(1, "第一部分", "completed", [sampleFile, otherFile], null),
             new(2, "第二部分", "failed", [], new("timeout", "网络超时，请稍后重试。", true, "UI fixture"))], output));
        await Snapshot("result-partial-dark", true);
        Check(model.DetailVisibility == Visibility.Visible && model.OutputPickerVisibility == Visibility.Visible && model.CanRetry, "native_partial_details_and_retry");
        var picker = Elements(frame).OfType<ComboBox>().First(e => AutomationProperties.GetAutomationId(e) == "OutputPicker");
        picker.SelectedIndex = 1;
        await Task.Delay(50);
        Check(model.SelectedOutput == otherFile && model.SelectedOutputName == "第二个示例文件.mp3", "native_filename_selection_preserves_full_path");
        root.RequestedTheme = ElementTheme.Light;
        model.ApplyResult(new BatchResult("native-failed", "failed", [], true, [new(1, "第一部分", "failed", [], new("platform_412", "平台暂时拒绝请求（HTTP 412），请稍后重试。", true, "UI fixture"))], output));
        await Snapshot("result-failed-light", true);
        Check(model.OutputVisibility == Visibility.Collapsed && model.DetailVisibility == Visibility.Visible, "native_failed_result_without_empty_files");
        model.ApplyResult(new BatchResult("native-cancelled", "cancelled", [], false, [new(1, "第一部分", "cancelled", [], null)], output));
        await Snapshot("result-cancelled-light", true);
        Check(model.RetryVisibility == Visibility.Collapsed, "native_cancelled_result_no_false_retry");
        model.CollapseResult();
        Check(model.VideoVisibility == Visibility.Visible, "native_return_to_download_options");
        // Keep completed download-page evidence even if a later, unrelated
        // system integration check (for example clipboard access) fails.
        await File.WriteAllTextAsync(Path.Combine(output, "download-evidence.json"), JsonSerializer.Serialize(new {
            version = App.AppVersion, scope = "download-page-and-frontend-state", backend_connected = session.Connected,
            state_checks = stateChecks, ui_checks = uiChecks.ToArray(), snapshots = snapshots.ToArray(), layout_coverage = layoutCoverage
        }, new JsonSerializerOptions { WriteIndented = true }));
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(640 * root.XamlRoot.RasterizationScale), (int)(480 * root.XamlRoot.RasterizationScale)));
        navigation.SelectedItem = navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "account");
        await Snapshot("account-narrow", false);
        navigation.SelectedItem = navigation.SettingsItem;
        await Snapshot("settings-narrow", false);
        window.AppWindow.Resize(initialSize);
        // Source-only queue fixtures use the real Page and bindings, with no media/network work.
        if (Environment.GetCommandLineArgs().Contains("--ui-regression"))
        {
            navigation.SelectedItem = navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "tasks");
            await Task.Delay(300);
            var page = frame.Content as Page ?? throw new InvalidOperationException("任务页未完成导航。");
            object context = page.DataContext;
            var fixtureQueue = new ViewModels.TasksViewModel(session);
            var taskA = new DownloadTask("native-task-a", "attempt-1", "课程学习：从第一章到第五章", "MP4 · 1080p", 5, "anonymous", output,
                "downloading", "", 1, 0, 1, false, null, "", new("downloading", 2, 2, 5, 54, 32, 10485760, 52428800, null, 3145728, 12, false));
            var taskB = taskA with { TaskId = "native-task-b", Title = "音乐现场 · 保存音频", FormatLabel = "MP3 · 192 kbps", PartCount = 1, Position = 2,
                Foreign = true,
                Progress = new("downloading", 1, 1, 1, 68, 68, 8388608, 12582912, null, 1048576, 4, false) };
            fixtureQueue.Apply(new TaskSnapshot(false, 2, [taskA, taskB, taskA with { TaskId = "native-task-c", Title = "稍后下载的视频", State = "queued", Position = 3, Progress = null }], 1));
            page.DataContext = fixtureQueue;
            var taskNavigation = navigation.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "tasks");
            // Exercise the actual shell bindings against the same isolated queue as the page.
            taskNavigation.DataContext = new { Tasks = fixtureQueue };
            root.RequestedTheme = ElementTheme.Light;
            await Snapshot("tasks-parallel-light", true);
            Check(taskNavigation.InfoBadge.Value == 3 && taskNavigation.InfoBadge.Visibility == Visibility.Visible, "native_queue_badge_bound_count");
            Check(AutomationProperties.GetName(taskNavigation).Contains("3 个"), "native_queue_badge_accessible_name");
            Check(fixtureQueue.Items.Count == 3 && fixtureQueue.Items.Count(t => t.Active) == 2, "native_parallel_task_rows");
            var foreignRow = fixtureQueue.Items.Single(r => r.Value.Foreign);
            Check(foreignRow.Percent == 68 && foreignRow.StateText.Contains("其他窗口") && !foreignRow.CanCancel,
                "native_foreign_progress_and_owner_label");
            navigation.SelectedItem = navigation.MenuItems[0];
            await Snapshot("download-with-queue-badge", true);
            Check(taskNavigation.InfoBadge.Value == 3 && Visible(taskNavigation.InfoBadge), "native_badge_visible_on_other_page");
            navigation.SelectedItem = taskNavigation;
            await Task.Delay(300);
            page = frame.Content as Page ?? throw new InvalidOperationException("任务页未完成导航。");
            context = page.DataContext;
            page.DataContext = fixtureQueue;
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(800 * root.XamlRoot.RasterizationScale), (int)(640 * root.XamlRoot.RasterizationScale)));
            navigation.IsPaneOpen = false;
            await Snapshot("tasks-compact-badge", true);
            Check(Visible(taskNavigation.InfoBadge), "native_badge_visible_in_compact_navigation");
            root.RequestedTheme = ElementTheme.Dark;
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(640 * root.XamlRoot.RasterizationScale), (int)(480 * root.XamlRoot.RasterizationScale)));
            await Snapshot("tasks-parallel-narrow-dark", true);
            var filter = Elements(frame).OfType<SelectorBar>().Single(e => e.Name == "TaskFilter");
            filter.SelectedItem = filter.Items[3];
            Check(fixtureQueue.FilterIndex == 3, "native_filter_selection_updates_queue");
            Check(fixtureQueue.Items.Count == 0, "native_task_filter_empty_state");
            await Snapshot("tasks-empty-filter-narrow", true);
            Check(taskNavigation.InfoBadge.Value == 3, "native_queue_badge_independent_of_visible_filter");
            fixtureQueue.Apply(new TaskSnapshot(false, 2, [taskA with { State = "completed", Revision = 2 }], 2));
            await Snapshot("tasks-empty-filter-with-completed-record", true);
            Check(fixtureQueue.ClearVisibility == Visibility.Visible && fixtureQueue.EmptyVisibility == Visibility.Visible, "native_completed_cleanup_and_empty_filter_coexist");
            filter.SelectedItem = filter.Items[0];
            var completedRow = fixtureQueue.Items.Single();
            Check(completedRow.MetricsVisibility == Visibility.Collapsed && completedRow.CancelVisibility == Visibility.Collapsed && completedRow.ReorderVisibility == Visibility.Collapsed,
                "native_completed_task_hides_inapplicable_controls");
            Check(completedRow.OpenVisibility == Visibility.Visible && completedRow.DetailVisibility == Visibility.Collapsed,
                "native_completed_file_entry_without_details");
            await Snapshot("tasks-completed-flat-narrow", true);
            Check(!Elements(frame).OfType<Expander>().Any(), "native_task_details_have_no_nested_expanders");
            string fixtureFile = Path.Combine(output, "P001-很长的视频文件名-用于检查窄窗口自动换行.mp4");
            var completedTask = completedRow.Value with { Result = new BatchResult("fixture", "completed", [fixtureFile], false,
                [new PartResult(1, "示例分 P", "completed", [fixtureFile], null)], output) };
            completedRow.ApplyDetails(completedTask);
            completedRow.DetailOpen = true;
            await Snapshot("tasks-single-file-details-narrow", true);
            Check(completedRow.Files.Count == 1 && completedRow.IssuesVisibility == Visibility.Collapsed, "native_success_file_shown_once_without_part_path_dump");
            Check(!Elements(frame).OfType<ComboBox>().Any(c => AutomationProperties.GetName(c) == "任务输出文件"), "native_single_file_needs_no_selector");
            var partialTask = completedTask with { State = "partial", Message = "部分分 P 下载失败", Result = new BatchResult("fixture", "partial", [fixtureFile, Path.Combine(output, "P002.mp4")], true,
                [new PartResult(3, "失败分 P", "failed", [], new ErrorInfo("fixture", "网络中断，请重试。", true, ""))], output) };
            completedRow.Update(partialTask);
            completedRow.ApplyDetails(partialTask);
            Check(completedRow.Files.Count == 2 && completedRow.Details.Contains("网络中断") && completedRow.RetryVisibility == Visibility.Visible,
                "native_partial_retains_files_failure_reason_and_retry");
            await Snapshot("tasks-multiple-files-details-narrow", true);
            var logDialog = ((Views.TasksPage)page).CreateLogDialog(string.Join(Environment.NewLine, Enumerable.Repeat("P3：网络中断，请重试。", 30)));
            var logOperation = logDialog.ShowAsync();
            await Task.Delay(200);
            var logPanel = (StackPanel)logDialog.Content;
            var logText = logPanel.Children.OfType<TextBox>().Single();
            Check(logText is { IsReadOnly: true, TextWrapping: TextWrapping.Wrap }, "native_task_log_readonly_wrapping");
            Check(logText.Text.Split('\r', '\n').Count(line => line.Length > 0) == 30, "native_task_log_preserves_all_lines");
            var copyLog = Elements(logDialog).OfType<Button>().First(b => b.Content as string == "复制日志");
            ((IInvokeProvider)new ButtonAutomationPeer(copyLog).GetPattern(PatternInterface.Invoke)).Invoke();
            await Task.Delay(150);
            var copied = logPanel.Children.OfType<InfoBar>().Single();
            Check(copied.IsOpen && copied.Severity == InfoBarSeverity.Success && copied.Message.Contains("复制"),
                "native_log_copy_result_visible_inside_dialog");
            await Snapshot("tasks-log-dialog-narrow-dark", true);
            logDialog.Hide();
            await logOperation;
            var historyDialog = ((Views.TasksPage)page).CreateLogDialog("current attempt", [
                new TaskAttempt("old-failure", 1789552000, 1789552060, "failed", "old failure evidence", true, true),
                new TaskAttempt("new-success", 1789552100, 1789552160, "completed", "success evidence", false, false)], 3);
            var historyPanel = (StackPanel)historyDialog.Content;
            var historySelector = historyPanel.Children.OfType<ComboBox>().Single();
            var historyText = historyPanel.Children.OfType<TextBox>().Single();
            var historyOperation = historyDialog.ShowAsync();
            await Task.Delay(200);
            Check(historySelector.SelectedIndex == 0 && historyText.Text.Contains("success evidence") &&
                !historyText.Text.Contains("old failure"), "native_log_history_latest_selected");
            historySelector.SelectedIndex = 1;
            Check(historyText.Text.Contains("old failure evidence") && historyText.Text.Contains("日志已截断") &&
                !historyText.Text.Contains("success evidence"), "native_log_history_selection_and_truncation");
            Check(historyPanel.Children.OfType<TextBlock>().Single().Text.Contains("已移除 3 轮"), "native_log_history_retention_notice");
            await Snapshot("tasks-log-history-narrow-dark", true);
            historyDialog.Hide();
            await historyOperation;
            var stagingDialog = ((Views.TasksPage)page).CreateStagingDialog(new StagingScan([
                new StagingEntry("active", "task-a", Path.Combine(output, ".bili-tasks", "task-a"), "其他窗口正在下载", 1048576, 2, "active", "暂存文件被其他窗口占用，不能清理。", false, false),
                new StagingEntry("resume", "task-b", Path.Combine(output, ".bili-tasks", "task-b"), "可以继续的任务", 2097152, 3, "recoverable", "继续任务会使用这些断点，已保留。", false, false),
                new StagingEntry("orphan", "task-c", Path.Combine(output, ".bili-tasks", "task-c"), "无关联任务", 524288, 1, "orphan", "移入暂存回收区后可还原。", true, false),
                new StagingEntry("recycled", "task-d", Path.Combine(output, ".bili-tasks-recycle", "recycle-id", "task-d"), "无关联任务", 524288, 1, "recycled", "保存在暂存回收区；占用仍计入磁盘，可还原。", false, true)
                ], ["测试目录：无权限，未提供清理。"], 4194304, 524288, 524288));
            var stagingPanel = (StackPanel)((ScrollViewer)stagingDialog.Content).Content;
            var stagingList = stagingPanel.Children.OfType<ListView>().Single();
            var stagingOperation = stagingDialog.ShowAsync();
            await Task.Delay(200);
            Check(!stagingDialog.IsPrimaryButtonEnabled && !stagingDialog.IsSecondaryButtonEnabled, "native_staging_empty_selection_disabled");
            stagingList.SelectedItems.Add(stagingList.Items[0]);
            Check(!stagingDialog.IsPrimaryButtonEnabled && !stagingDialog.IsSecondaryButtonEnabled, "native_staging_active_protected");
            stagingList.SelectedItems.Clear(); stagingList.SelectedItems.Add(stagingList.Items[1]);
            Check(!stagingDialog.IsPrimaryButtonEnabled, "native_staging_resume_protected");
            stagingList.SelectedItems.Clear(); stagingList.SelectedItems.Add(stagingList.Items[2]);
            Check(stagingDialog.IsPrimaryButtonEnabled && !stagingDialog.IsSecondaryButtonEnabled, "native_staging_orphan_cleanable");
            await Snapshot("tasks-staging-preview-narrow-dark", true);
            stagingList.SelectedItems.Add(stagingList.Items[0]);
            Check(!stagingDialog.IsPrimaryButtonEnabled, "native_staging_mixed_protected_selection_disabled");
            stagingList.SelectedItems.Clear(); stagingList.SelectedItems.Add(stagingList.Items[3]);
            Check(!stagingDialog.IsPrimaryButtonEnabled && stagingDialog.IsSecondaryButtonEnabled, "native_staging_restore_only_recycled");
            Check(stagingPanel.Children.OfType<TextBlock>().Any(t => t.Text.Contains("仍占用磁盘")) &&
                stagingPanel.Children.OfType<TextBlock>().Any(t => t.Text.Contains("无权限")), "native_staging_retained_space_and_errors_visible");
            Check(stagingPanel.Children.OfType<TextBlock>().Any(t => t.Text.Contains("失败项未计入")), "native_staging_incomplete_usage_explicit");
            Check(stagingPanel.Children.OfType<InfoBar>().Single() is { IsOpen: true, Severity: InfoBarSeverity.Warning },
                "native_staging_scan_warning_inside_dialog");
            stagingDialog.Hide(); await stagingOperation;
            root.RequestedTheme = ElementTheme.Light;
            stagingDialog.RequestedTheme = ElementTheme.Light;
            window.AppWindow.Resize(initialSize);
            stagingOperation = stagingDialog.ShowAsync();
            await Task.Delay(200);
            await Snapshot("tasks-staging-preview-light", true);
            stagingDialog.Hide(); await stagingOperation;
            window.AppWindow.Resize(initialSize);
            root.RequestedTheme = ElementTheme.Light;
            await Snapshot("tasks-multiple-files-details-light", true);
            var toggle = Elements(frame).OfType<AppBarButton>().First(b => AutomationProperties.GetAutomationId(b) == "TaskDetailsToggle");
            ((IInvokeProvider)new AppBarButtonAutomationPeer(toggle).GetPattern(PatternInterface.Invoke)).Invoke();
            await Task.Delay(50);
            Check(!completedRow.DetailOpen, "native_task_details_toggle_collapses_inline_content");
            fixtureQueue.Apply(new TaskSnapshot(false, 2, [], 3));
            await Snapshot("tasks-empty-narrow-dark", true);
            Check(taskNavigation.InfoBadge.Visibility == Visibility.Collapsed, "native_queue_badge_zero_hidden");
            taskNavigation.ClearValue(FrameworkElement.DataContextProperty);
            page.DataContext = context;
            window.AppWindow.Resize(initialSize);
        }
        var evidence = new { version = App.AppVersion, backend_connected = session.Connected,
            git_commit = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GitCommit")?.Value,
            build_dirty = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDirty")?.Value,
            window_type = window.GetType().BaseType?.FullName, backdrop_type = window.SystemBackdrop?.GetType().FullName,
            titlebar_type = title.GetType().FullName, navigation_type = navigation.GetType().FullName,
            extends_content_into_titlebar = window.ExtendsContentIntoTitleBar, settings_page = settingsPage,
            account_page = accountPage, invalid_input_handled = invalidInputHandled, status_preserved = statusPreserved,
            narrow_navigation_mode = narrowNavigationMode, caption_theme = window.AppWindow.TitleBar.PreferredTheme.ToString(),
            rasterization_scale = root.XamlRoot.RasterizationScale, themes, controls, state_checks = stateChecks,
            ui_checks = uiChecks, snapshots, layout_coverage = layoutCoverage };
        await File.WriteAllTextAsync(Path.Combine(output, "native-evidence.json"), JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        root.RequestedTheme = originalTheme;
        if (!session.Connected || !invalidInputHandled || !statusPreserved || narrowNavigationMode == "Expanded") Environment.ExitCode = 2;
    }
}
