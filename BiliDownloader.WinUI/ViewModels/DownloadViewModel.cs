using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using BiliDownloader.WinUI.Models;
using BiliDownloader.WinUI.Services;

namespace BiliDownloader.WinUI.ViewModels;

public sealed class DownloadViewModel(ApplicationSession session) : ViewModelBase
{
    private string input = "", directory = "", status = "等待输入", logs = "";
    private int modeIndex, credentialIndex = 1;
    private long inputRevision;
    private VideoInfo? video;
    private BatchResult? result;
    private BitmapImage? thumbnail;
    private bool showResult;
    private string progressPhase = "preparing";
    private string? selectedOutput;
    private FormatChoice? selectedFormat;
    private bool applyingPreferences, rememberPreferences = true;
    private int? preferredHeight;
    private Task preferenceSave = Task.CompletedTask;
    internal Task WaitForPreferenceSaveAsync() => preferenceSave;
    private bool adding;
    private string queueMessage = "";
    private readonly Dictionary<string, string> submissionTokens = [];
    private BatchInputRow? activeBatch;
    private BatchConfiguration? batchDefaults;
    private BatchInputRow? removedRow;
    private int removedIndex;
    private bool sourceExpanded = true, editingBatch, wideLayout, hasQueued;
    public bool SourceExpanded { get => sourceExpanded; set => Set(ref sourceExpanded, value); }
    public bool IsBatch => BatchItems.Count > 1 || BatchItems.Any(r => r.Video is null);
    public bool EditingBatch { get => editingBatch; set { if (Set(ref editingBatch, value)) { UpdateEditingMarker(); Refresh(); } } }
    public bool WideLayout { get => wideLayout; set { if (Set(ref wideLayout, value)) { UpdateEditingMarker(); Refresh(); } } }
    private void UpdateEditingMarker() { foreach (var row in BatchItems) row.IsEditing = row == activeBatch && (EditingBatch || WideLayout); }
    public Visibility WelcomeVisibility => BatchItems.Count == 0 && video is null && !showResult && !IsLocalTask && !adding
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FooterVisibility => SingleSubmitVisibility == Visibility.Visible || IsBatch || LogsVisibility == Visibility.Visible
        ? Visibility.Visible : Visibility.Collapsed;
    public string FormatPreview => ModeIndex == 1 ? "MP3 · 192 kbps"
        : preferredHeight is { } h ? $"MP4 · {h}p" : "MP4 · 最高可用画质";
    public string InputHeading => BatchItems.Count == 0 && video is null ? "添加视频链接" : "继续添加链接";
    public Visibility BatchListVisibility => IsBatch && (WideLayout || !EditingBatch) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EditorVisibility => (!IsBatch || WideLayout || EditingBatch) && VideoVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BackVisibility => IsBatch && EditingBatch && !WideLayout ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BatchSubmitVisibility => IsBatch && (!EditingBatch || WideLayout) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SingleSubmitVisibility => !IsBatch && VideoVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TasksLinkVisibility => hasQueued ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UndoVisibility => removedRow is null ? Visibility.Collapsed : Visibility.Visible;
    public bool CanUndo => removedRow is not null && CanChoose && BatchItems.Count < 50;
    public int ReadyCount => BatchItems.Count(r => r.IsSelected && r.Ready);
    public int BlockedCount => BatchItems.Count(r => r.IsSelected && !r.Added && !r.Ready);
    public string BatchSubmitText => $"添加所选 {ReadyCount} 项";
    public string BatchSummary => $"{BatchItems.Count} 项 · 可添加 {ReadyCount} 项" + (BlockedCount > 0 ? $" · {BlockedCount} 项需处理" : "");
    public string SubmissionHint => activeBatch?.Added == true ? "此项目已加入任务。可继续添加其他视频。"
        : video is null ? "" : SelectedParts.Count == 0 ? "请至少选择一个分 P。" : string.IsNullOrWhiteSpace(directory) ? "请选择保存目录。"
        : ModeIndex == 0 && SelectedFormat is null ? "请选择此视频可用的画质。" : $"{SelectedParts.Count} 个分 P · {(ModeIndex == 1 ? "MP3" : SelectedFormat?.Label)}";
    internal bool ApplyingConfiguration => applyingPreferences;
    public string BatchEditorHint => activeBatch is null ? "" : activeBatch.Added
        ? "此项目已入队，下载规格已冻结。可继续配置其他项目。"
        : "正在配置：" + activeBatch.Title + "。修改自动保留在本批次草稿中。";
    public string BatchDefaultsSummary => batchDefaults?.Summary("共用默认值") ?? "";
    public bool CanEditSpecification => CanChoose && activeBatch?.Added != true;
    public bool CanResetBatch => CanChoose && activeBatch is { Added: false };
    public ObservableCollection<BatchInputRow> BatchItems { get; } = [];
    public string QueueMessage { get => queueMessage; private set { Set(ref queueMessage, value); Refresh(); } }
    public Visibility QueueMessageVisibility => string.IsNullOrEmpty(QueueMessage) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BatchVisibility => IsBatch ? Visibility.Visible : Visibility.Collapsed;
    public bool CanAddBatch => session.Available && !adding && ReadyCount > 0;
    public ObservableCollection<VideoPart> Parts { get; } = [];
    public ObservableCollection<FormatChoice> Formats { get; } = [];
    public ObservableCollection<PartResult> Results { get; } = [];
    public ObservableCollection<string> OutputFiles { get; } = [];
    public ObservableCollection<OutputFileItem> OutputChoices { get; } = [];
    public HashSet<int> SelectedParts { get; } = [];
    public FormatChoice? SelectedFormat
    {
        get => selectedFormat;
        set
        {
            if (!Set(ref selectedFormat, value)) return;
            if (!applyingPreferences && value is not null && Formats.Contains(value))
            {
                preferredHeight = value.Height;
                RememberPreference(new { preferred_quality = preferredHeight });
            }
            SaveBatchDraft();
            Refresh();
        }
    }
    public string? SelectedOutput { get => selectedOutput; set { if (Set(ref selectedOutput, value)) Refresh(); } }
    public OutputFileItem? SelectedOutputChoice { get => OutputChoices.FirstOrDefault(file => file.Path == SelectedOutput); set => SelectedOutput = value?.Path; }
    public bool CanOpenFile => SelectedOutput is not null && File.Exists(SelectedOutput);
    public string ResultDirectory => SelectedOutput is { } path ? Path.GetDirectoryName(path) ?? "" : result?.OutputDir ?? "";
    public bool CanOpenFolder => Directory.Exists(ResultDirectory);
    public string Input { get => input; set { if (CanEditInput && Set(ref input, value)) Invalidate(); } }
    public int CredentialIndex { get => credentialIndex; set { if (Set(ref credentialIndex, value)) { if (BatchItems.Count == 0) Invalidate(); else Refresh(); } } }
    public int ModeIndex
    {
        get => modeIndex;
        set
        {
            if (value is not (0 or 1) || !Set(ref modeIndex, value)) return;
            if (!applyingPreferences) RememberPreference(new { download_mode = value == 1 ? "audio_mp3" : "audio_video" });
            SaveBatchDraft();
            Refresh();
        }
    }
    private void RememberPreference(object patch)
    {
        if (rememberPreferences && !IsBatch && activeBatch?.IsBatchDraft != true && session.Connected && !session.Closing)
            preferenceSave = session.ExecuteAsync(() => session.UpdateSettingsAsync(patch, fromDownload: true));
    }
    internal void ApplyPreferences(AppSettings settings)
    {
        applyingPreferences = true;
        try
        {
            rememberPreferences = settings.RememberDownloadPreferences;
            // Settings are application defaults; an open per-item draft is independent.
            if (activeBatch is not null) return;
            ModeIndex = settings.DownloadMode == "audio_mp3" ? 1 : 0;
            DownloadDirectory = settings.DownloadDir;
            preferredHeight = settings.PreferredQuality;
            SelectedFormat = ResolveFormat(Formats);
        }
        finally { applyingPreferences = false; }
        Refresh();
    }
    private FormatChoice? ResolveFormat(IEnumerable<FormatChoice> formats) => preferredHeight is { } height
        ? formats.FirstOrDefault(f => f.Height == height)
        : formats.FirstOrDefault(f => f.Height is null) ?? formats.OrderByDescending(f => f.Height).FirstOrDefault();
    public string QualityHint => SelectedFormat is null && preferredHeight is not null
        ? $"此视频未提供偏好的 {preferredHeight}p，请选择其他画质后加入队列。原偏好会保留，直到你主动更改。"
        : "指定分辨率时严格匹配，不自动降档。";
    public string DownloadDirectory { get => directory; set { if (Set(ref directory, value)) { SaveBatchDraft(); Refresh(); } } }
    public string Status { get => status; set => Set(ref status, value); }
    public string Logs { get => logs; private set => Set(ref logs, value); }
    public string Title => video?.Title ?? "";
    public string Metadata => video is null ? "" : $"{video.Uploader} · {Duration(video.DurationSeconds)} · {video.Parts.Length} 个分 P";
    public string SelectionSummary => $"选择分 P · 已选 {SelectedParts.Count} / {Parts.Count}";
    public string AccessHint => CredentialIndex == 0 ? session.Account.HasCredentials
        ? "使用账号当前可用的画质与访问权限。" : "请先在“账号”页扫码登录，或选择匿名访问。"
        : "无需登录，可用画质由平台决定。";
    public BitmapImage? Thumbnail { get => thumbnail; private set { if (Set(ref thumbnail, value)) Refresh(); } }
    public double Percent { get; private set; }
    public string Metrics { get; private set; } = "";
    public bool CanParse => session.Available && !adding && !string.IsNullOrWhiteSpace(input);
    public bool CanDownload => session.Available && !adding && video is not null && SelectedParts.Count > 0 && !string.IsNullOrWhiteSpace(directory)
        && activeBatch?.Added != true && (ModeIndex == 1 || SelectedFormat is not null);
    public bool CanRetry => session.Available && result?.RetryAllowed == true && video is not null;
    public bool CanChoose => session.Available && !adding;
    public bool CanEditInput => !session.Closing && !IsDownloading && !adding;
    public bool CanCancel => IsLocalTask && session.CanCancel;
    public string CancelText => session.CancelRequested ? "正在安全取消…" : IsDownloading ? "取消当前任务" : "取消解析";
    private bool IsLocalTask => session.Busy && session.ActiveMethod is "parse.start" or "parse.batch" or "media.thumbnail" or "download.start" or "download.retry";
    public bool IsIndeterminate => IsLocalTask && (!IsDownloading || progressPhase is "preparing" or "merging" or "converting");
    public Visibility VideoVisibility => video is null || showResult || IsDownloading ? Visibility.Collapsed : Visibility.Visible;
    private bool IsDownloading => session.Busy && session.ActiveMethod is "download.start" or "download.retry";
    public Visibility PartsVisibility => Parts.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ThumbnailVisibility => Thumbnail is null ? Visibility.Collapsed : Visibility.Visible;
    public double ThumbnailSpacing => Thumbnail is null ? 0 : 16;
    public Visibility FormatVisibility => ModeIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressVisibility => IsLocalTask ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OtherTaskVisibility => session.Busy && !IsLocalTask ? Visibility.Visible : Visibility.Collapsed;
    public string OtherTaskStatus => session.ActiveMethod switch
    {
        "auth.qr.start" => "正在扫码登录。请在账号页完成或取消后继续。",
        "session.validate" => "正在验证登录状态，请稍候。",
        "session.clear" => "正在清除登录状态，请稍候。",
        "diagnostics.run" => "正在运行环境诊断，请稍候。",
        "updates.check" => "正在检查更新，请稍候。",
        _ => ""
    };
    public Visibility ActiveTitleVisibility => IsDownloading && video is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MetricsVisibility => IsDownloading && !string.IsNullOrEmpty(Metrics) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LogsVisibility => string.IsNullOrEmpty(Logs) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ResultVisibility => showResult ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailVisibility => Results.Count > 1 || OutputFiles.Count != 1 || result?.Outcome != "completed" ? Visibility.Visible : Visibility.Collapsed;
    public string ResultSummary => result is null ? "" : $"{(result.Outcome switch { "completed" => "下载完成", "partial" => "部分完成", "cancelled" => "已取消", _ => "下载失败" })} · 成功 {Results.Count(p => p.Status == "completed")} / {Results.Count}";
    public string SelectedOutputName => SelectedOutput is null ? "" : Path.GetFileName(SelectedOutput);
    public Visibility OutputVisibility => OutputFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SingleOutputVisibility => OutputFiles.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OutputPickerVisibility => OutputFiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyOutputFolderVisibility => OutputFiles.Count == 0 && CanOpenFolder ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => result?.RetryAllowed == true && video is not null ? Visibility.Visible : Visibility.Collapsed;

    public void Invalidate()
    {
        inputRevision++;
        // The input is an append buffer. Prepared items own their parse and draft.
        if (BatchItems.Count > 0 || removedRow is not null) { Refresh(); return; }
        activeBatch = null; batchDefaults = null;
        BatchItems.Clear(); QueueMessage = ""; submissionTokens.Clear();
        video = null; Thumbnail = null;
        if (result is not null) result = result with { RetryAllowed = false };
        if (!session.Busy) { showResult = false; Status = "链接或账号模式已改变，请重新解析。"; }
        Refresh();
        if (session.Connected && !session.Closing) _ = session.ExecuteAsync(async () => { await session.Client.RequestAsync("parse.invalidate"); });
    }

    public async Task ParseAsync()
    {
        if (!CanParse) return;
        long revision = ++inputRevision;
        activeBatch = null; batchDefaults = null; BatchItems.Clear(); submissionTokens.Clear(); QueueMessage = "";
        video = null; result = null; showResult = false; Thumbnail = null;
        SelectedParts.Clear(); Parts.Clear(); Formats.Clear(); SelectedFormat = null;
        Percent = 0; Metrics = "";
        Status = "正在解析…"; session.Shell.IsOpen = false; Refresh();
        var parsed = Protocol.Read<VideoInfo>(await session.RunAsync("parse.start", new { input, credential_mode = CredentialIndex == 0 ? "saved" : "anonymous" }));
        if (revision != inputRevision || session.Closing) return;
        ApplyVideo(parsed);
        Status = "解析完成，请选择下载规格。"; Refresh();
        QueueMessage = Status;
        if (parsed.ThumbnailAvailable)
        {
            Status = "正在加载封面…";
            try
            {
                var image = await session.RunAsync("media.thumbnail", new { parse_id = parsed.ParseId });
                var decoded = await WindowsShellService.DecodeImageAsync(image.GetProperty("base64").GetString()!);
                if (revision == inputRevision && !session.Closing) Thumbnail = decoded;
            }
            catch (Exception ex)
            {
                AppendLog("封面加载失败，解析结果仍可下载。"); FrontendLog.Write(ex);
                if (revision == inputRevision && !session.Closing)
                    session.Shell.Notify("封面加载失败，视频已解析，可继续下载。", InfoBarSeverity.Warning);
            }
        }
    }

    internal void ApplyVideo(VideoInfo parsed)
    {
        SourceExpanded = false;
        activeBatch = null;
        video = parsed; result = null; showResult = false; Thumbnail = null;
        applyingPreferences = true;
        try
        {
            SelectedParts.Clear(); Parts.Clear();
            foreach (var p in parsed.Parts) Parts.Add(p);
            Formats.Clear();
            foreach (var f in parsed.Formats) Formats.Add(f);
            SelectedFormat = ResolveFormat(Formats);
            if (parsed.Parts.Length > 0) SelectedParts.Add(DefaultPart(parsed));
        }
        finally { applyingPreferences = false; }
        Refresh();
    }

    private static int DefaultPart(VideoInfo parsed) => parsed.Parts.Any(p => p.Index == parsed.CurrentPartIndex)
        ? parsed.CurrentPartIndex : parsed.Parts[0].Index;
    private BatchConfiguration CurrentConfiguration() => new(ModeIndex, preferredHeight, directory, SelectedParts.Order().ToArray());
    public void SaveBatchDraft()
    {
        if (!applyingPreferences && activeBatch is { Added: false } row)
            row.SaveDraft(CurrentConfiguration());
    }
    public void ApplyBatchDefaults()
    {
        if (!CanResetBatch) return;
        SaveBatchDraft();
        batchDefaults = CurrentConfiguration() with { PartIndices = [] };
        foreach (var row in BatchItems.Where(r => r.Video is not null && !r.Added && !r.HasOverride))
            row.UseDefaults(batchDefaults with { PartIndices = [DefaultPart(row.Video!)] });
        QueueMessage = "已将当前模式、画质和目录设为共用默认值。单项覆盖与已入队任务保留。";
        Refresh();
    }
    public void ResetBatchDraft()
    {
        if (!CanResetBatch || batchDefaults is null) return;
        var row = activeBatch!;
        row.UseDefaults(batchDefaults with { PartIndices = [DefaultPart(row.Video!)] });
        LoadBatchDraft(row);
        QueueMessage = "此项目已恢复本批次的默认规格。";
    }
    private void LoadBatchDraft(BatchInputRow row)
    {
        ApplyVideo(row.Video!);
        applyingPreferences = true;
        try
        {
            activeBatch = row;
            UpdateEditingMarker();
            Thumbnail = row.Thumbnail;
            var draft = row.Draft!;
            ModeIndex = draft.ModeIndex; preferredHeight = draft.Height; DownloadDirectory = draft.Directory;
            SelectedFormat = ResolveFormat(Formats);
            SelectedParts.Clear(); SelectedParts.UnionWith(draft.PartIndices);
        }
        finally { applyingPreferences = false; }
        Refresh();
    }

    public async Task ParseBatchAsync()
    {
        if (!CanParse) return;
        SaveBatchDraft();
        batchDefaults ??= CurrentConfiguration() with { PartIndices = [] };
        int access = CredentialIndex;
        adding = true; session.Shell.IsOpen = false; QueueMessage = ""; Refresh();
        try
        {
            var retained = BatchItems.Select(r => r.Video?.ParseId).Append(removedRow?.Video?.ParseId).Where(id => id is not null).Distinct().ToArray();
            var inspected = Protocol.Read<BatchParseResult>(await session.Client.RequestAsync("parse.inspect", new { input, retained_parse_ids = retained }));
            var pending = inspected.Items.Where(i => !string.IsNullOrEmpty(i.Message) || !BatchItems.Any(r => r.Input == i.Input && r.CredentialIndex == access)).ToArray();
            if (BatchItems.Count + pending.Length > 50) { QueueMessage = "本页最多保留 50 项，请移除已添加的项目后继续。"; return; }
            int addedCount = 0;
            for (int i = 0; i < pending.Length; i++)
            {
                Status = $"正在解析 {i + 1} / {pending.Length}…"; Refresh();
                var item = pending[i];
                if (string.IsNullOrEmpty(item.Message))
                {
                    var parsed = Protocol.Read<BatchParseResult>(await session.RunAsync("parse.batch", new { input = item.Input, credential_mode = access == 0 ? "saved" : "anonymous" }));
                    item = parsed.Items.Single();
                }
                if (session.Closing) return;
                if (item.Video is { } candidate && BatchItems.Any(r => r.Video?.RawId == candidate.RawId && r.Video.CurrentPartIndex == candidate.CurrentPartIndex && r.CredentialIndex == access)) continue;
                var row = new BatchInputRow(item) { CredentialIndex = access };
                if (item.Video is { Parts.Length: > 0 } info) row.UseDefaults(batchDefaults with { PartIndices = [DefaultPart(info)] });
                AttachRow(row); BatchItems.Add(row); addedCount++;
                if (IsBatch) foreach (var existing in BatchItems) existing.IsBatchDraft = true;
                Refresh();
            }
            input = ""; Refresh();
            QueueMessage = addedCount == 0 ? "这些链接已在列表中，保留原有配置。" : $"已解析 {addedCount} 项。";
            if (BatchItems.Count == 1 && BatchItems[0].Video is { ThumbnailAvailable: true } thumbnailInfo)
            {
                LoadBatchDraft(BatchItems[0]);
                Status = "正在加载封面…";
                try
                {
                    var image = await session.RunAsync("media.thumbnail", new { parse_id = thumbnailInfo.ParseId });
                    BatchItems[0].Thumbnail = await WindowsShellService.DecodeImageAsync(image.GetProperty("base64").GetString()!);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppendLog("封面加载失败，视频仍可下载。"); FrontendLog.Write(ex); }
            }
        }
        finally
        {
            adding = false;
            var first = activeBatch ?? BatchItems.FirstOrDefault(r => r.Video is not null);
            if (first is not null) { LoadBatchDraft(first); Thumbnail = first.Thumbnail; }
            SourceExpanded = BatchItems.Count == 0;
            EditingBatch = false;
            Refresh();
        }
    }

    private void AttachRow(BatchInputRow row) => row.SelectionChanged = Refresh;
    public void SelectBatch(bool selected)
    { if (!CanChoose) return; foreach (var row in BatchItems.Where(r => !r.Added)) row.IsSelected = selected; Refresh(); }
    public void RemoveBatch(BatchInputRow row)
    {
        if (!CanChoose || !BatchItems.Contains(row)) return;
        SaveBatchDraft(); removedRow = row; removedIndex = BatchItems.IndexOf(row); BatchItems.Remove(row);
        if (activeBatch == row)
        {
            activeBatch = null; video = null; Thumbnail = null;
            var next = BatchItems.FirstOrDefault(r => r.Video is not null);
            if (next is not null) LoadBatchDraft(next);
        }
        EditingBatch = false; SourceExpanded = BatchItems.Count == 0;
        QueueMessage = "已从待添加列表移除，可撤销。已入队的任务不受影响。"; Refresh();
    }
    public void UndoRemove()
    {
        if (!CanUndo) return;
        var row = removedRow!; BatchItems.Insert(Math.Min(removedIndex, BatchItems.Count), row); removedRow = null;
        if (video is null && row.Video is not null) LoadBatchDraft(row);
        SourceExpanded = false; QueueMessage = "已恢复项目及原有配置。"; Refresh();
    }
    public async Task RetryBatchAsync(BatchInputRow row)
    {
        if (!CanChoose || !row.CanRetry || !BatchItems.Contains(row)) return;
        adding = true; Status = "正在重试解析…"; session.Shell.IsOpen = false; Refresh();
        try
        {
            var parsed = Protocol.Read<BatchParseResult>(await session.RunAsync("parse.batch", new { input = row.Input, credential_mode = row.CredentialIndex == 0 ? "saved" : "anonymous" }));
            row.Replace(parsed.Items.Single());
            if (row.Video is { Parts.Length: > 0 } info)
            {
                row.UseDefaults((batchDefaults ?? CurrentConfiguration()) with { PartIndices = [DefaultPart(info)] });
                if (video is null) LoadBatchDraft(row);
            }
            QueueMessage = row.Video is null ? "解析仍未成功，请查看该项提示。" : "此项解析成功，其他项目配置已保留。";
        }
        finally { adding = false; Refresh(); }
    }

    public void ConfigureBatch(BatchInputRow row)
    {
        if (row.CanConfigure && row.Draft is not null && CanChoose)
        { SaveBatchDraft(); LoadBatchDraft(row); EditingBatch = true; Refresh(); }
    }

    private async Task<TaskReply> EnqueueVideoAsync(VideoInfo parsed, BatchConfiguration draft, string? formatId)
    {
        string key = System.Text.Json.JsonSerializer.Serialize(new { parsed.ParseId, draft, formatId });
        if (!submissionTokens.TryGetValue(key, out var token)) submissionTokens[key] = token = Guid.NewGuid().ToString("N");
        var reply = Protocol.Read<TaskReply>(await session.Client.RequestAsync("tasks.create", new { parse_id = parsed.ParseId,
            part_indices = draft.PartIndices, format_id = formatId, download_mode = draft.ModeIndex == 0 ? "audio_video" : "audio_mp3", download_dir = draft.Directory, token }));
        session.Tasks.Upsert(reply.Task);
        return reply;
    }

    public async Task EnqueueAsync()
    {
        if (!CanDownload) return;
        SaveBatchDraft();
        var draft = CurrentConfiguration();
        adding = true; Refresh();
        try
        {
            var reply = await EnqueueVideoAsync(video!, draft, draft.ModeIndex == 0 ? SelectedFormat?.FormatId : null);
            QueueMessage = reply.Duplicate ? "此任务已存在，可在任务页查看。" : "已加入队列。可继续添加视频，或前往任务页查看。";
            hasQueued = true;
            foreach (var row in BatchItems.Where(r => r.Video?.ParseId == video!.ParseId)) row.MarkAdded();
            await session.Tasks.ReloadAsync();
        }
        finally { adding = false; Refresh(); }
    }

    public async Task EnqueueBatchAsync()
    {
        if (!CanAddBatch) return;
        SaveBatchDraft();
        var submissions = BatchItems.Where(r => r.IsSelected && r.Ready)
            .Select(r => (Row: r, Draft: r.Draft! with { PartIndices = r.Draft!.PartIndices.ToArray() })).ToArray();
        adding = true; Refresh();
        int count = 0;
        try
        {
            foreach (var (row, draft) in submissions)
            {
                var parsed = row.Video!;
                var format = draft.Height is { } height ? parsed.Formats.FirstOrDefault(f => f.Height == height)
                    : parsed.Formats.FirstOrDefault(f => f.Height is null);
                if (draft.ModeIndex == 0 && format is null) { row.SetMessage($"所选画质不可用（{draft.Height}p），请逐项配置。"); continue; }
                if (draft.PartIndices.Length == 0 || string.IsNullOrWhiteSpace(draft.Directory))
                { row.SetMessage("请选择分 P 并填写保存目录。"); continue; }
                try
                {
                    await EnqueueVideoAsync(parsed, draft, draft.ModeIndex == 0 ? format?.FormatId : null);
                    row.MarkAdded(); count++;
                }
                catch (BackendException ex) { row.SetMessage(ex.Message); }
            }
            hasQueued |= count > 0;
            QueueMessage = $"已加入 {count} 个任务。" + (BlockedCount > 0 ? $"另有 {BlockedCount} 项需处理，请查看对应提示。" : "");
            await session.Tasks.ReloadAsync();
        }
        finally { adding = false; Refresh(); }
    }

    public async Task DownloadAsync(bool retry = false)
    {
        if (retry ? !CanRetry : !CanDownload) return;
        showResult = false; progressPhase = "preparing"; Percent = 0; Metrics = ""; Status = "正在准备下载…";
        session.Shell.IsOpen = false; Refresh();
        var value = retry
            ? await session.RunAsync("download.retry", new { batch_id = result!.BatchId })
            : await session.RunAsync("download.start", new { parse_id = video!.ParseId, part_indices = SelectedParts.Order().ToArray(),
                format_id = SelectedFormat?.FormatId, download_mode = ModeIndex == 0 ? "audio_video" : "audio_mp3",
                credential_mode = CredentialIndex == 0 ? "saved" : "anonymous", download_dir = directory });
        if (session.Closing) return;
        ApplyResult(Protocol.Read<BatchResult>(value));
        session.Shell.Notify(Status, result!.Outcome == "completed" ? InfoBarSeverity.Success
            : result.Outcome == "failed" ? InfoBarSeverity.Error : InfoBarSeverity.Warning);
        try { session.ApplySettings(Protocol.Read<AppSettings>(await session.Client.RequestAsync("settings.get"))); }
        catch (Exception ex) { FrontendLog.Write(ex); }
        if (result.PartResults.Any(p => p.Error?.Code is "login_invalid" or "access_403")) await session.Account.ValidateAsync(false);
    }

    internal void ApplyResult(BatchResult value)
    {
        result = value;
        Results.Clear(); OutputFiles.Clear(); OutputChoices.Clear();
        foreach (var p in result.PartResults) Results.Add(p);
        foreach (var file in result.SavedFiles) { OutputFiles.Add(file); OutputChoices.Add(new OutputFileItem(file)); }
        SelectedOutput = OutputFiles.FirstOrDefault();
        showResult = true; Status = ResultSummary;
        Refresh();
    }

    public void CollapseResult() { showResult = false; Refresh(); }
    public void Progress(DownloadProgress p)
    {
        progressPhase = p.Phase;
        Percent = p.OverallPercent ?? Percent;
        string phase = p.Phase switch { "downloading" => "下载", "merging" => "合并", "converting" => "转换 MP3", "completed" => "完成", "failed" => "失败", "cancelled" => "取消", _ => "准备" };
        Status = p.CancelRequested || session.CancelRequested ? "已请求取消，等待当前文件安全处理结束…" : $"P{p.PartIndex} · {phase}（{p.PartNumber}/{p.PartCount}）";
        var metrics = new List<string> { $"{Percent:0.0}%" };
        if (p.DownloadedBytes is not null) metrics.Add($"{Bytes(p.DownloadedBytes)} / {Bytes(p.TotalBytes ?? p.TotalBytesEstimate)}");
        if (p.SpeedBytesPerSecond is not null) metrics.Add($"{Bytes(p.SpeedBytesPerSecond)}/s");
        if (p.EtaSeconds is not null) metrics.Add($"剩余 {Duration(p.EtaSeconds)}");
        Metrics = p.Phase is "merging" or "converting" ? "正在处理已下载的文件，请稍候。" : string.Join(" · ", metrics);
        Refresh();
    }
    public void AppendLog(string text) { Logs = (Logs + text + Environment.NewLine); if (Logs.Length > 64000) Logs = Logs[^48000..]; Refresh(); }
    private static string Duration(double? seconds) => seconds is null ? "未知" : TimeSpan.FromSeconds(Math.Max(0, Math.Min(seconds.Value, 31536000))).ToString(@"hh\:mm\:ss");
    private static string Bytes(double? bytes) => bytes is null ? "未知" : bytes >= 1048576 ? $"{bytes / 1048576:0.0} MiB" : $"{bytes / 1024:0.0} KiB";
}

public sealed record OutputFileItem(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public override string ToString() => Name;
}

public sealed record BatchConfiguration(int ModeIndex, int? Height, string Directory, int[] PartIndices)
{
    public string Summary(string source) => $"{source} · {(ModeIndex == 1 ? "MP3 · 192 kbps" : Height is { } h ? $"MP4 · {h}p（严格）" : "MP4 · 最高可用")}" +
        (PartIndices.Length == 0 ? "" : " · " + string.Join("、", PartIndices.Select(p => $"P{p}"))) + " · " + Directory;
}

public sealed class BatchInputRow(BatchParseItem item) : ViewModelBase
{
    public bool IsBatchDraft { get; set; }
    private bool isEditing;
    public bool IsEditing { get => isEditing; set { if (Set(ref isEditing, value)) Refresh(); } }
    public Visibility EditingVisibility => IsEditing ? Visibility.Visible : Visibility.Collapsed;
    public BitmapImage? Thumbnail { get; set; }
    private bool isSelected = true;
    public Action? SelectionChanged { get; set; }
    public bool IsSelected { get => isSelected; set { if (Set(ref isSelected, value)) SelectionChanged?.Invoke(); } }
    public string Input => item.Input;
    public int CredentialIndex { get; init; } = 1;
    public VideoInfo? Video => item.Video;
    public string Title => item.Video?.Title ?? item.Input;
    public string Message { get; private set; } = item.Message;
    public bool Added { get; private set; }
    public bool HasOverride { get; private set; }
    public BatchConfiguration? Draft { get; private set; }
    public string ConfigurationSummary => Draft is null ? "" : $"{(Draft.ModeIndex == 1 ? "MP3" : Draft.Height is { } h ? $"MP4 · {h}p" : "MP4 · 最高可用")} · {Draft.PartIndices.Length} 个分 P · {(CredentialIndex == 0 ? "登录态" : "匿名")} · {Draft.Directory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()}";
    public string ConfigurationDetail => Draft?.Summary("下载规格") ?? Input;
    public Visibility ValidationVisibility => string.IsNullOrEmpty(ValidationMessage) ? Visibility.Collapsed : Visibility.Visible;
    public bool CanConfigure => Video is not null && !Added;
    public bool CanSelect => !Added;
    public bool CanRetry => Video is null && Input.StartsWith("https://", StringComparison.Ordinal);
    public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ConfigureVisibility => CanConfigure ? Visibility.Visible : Visibility.Collapsed;
    public string ValidationMessage => Added ? "已加入任务" : Video is null ? Message
        : Draft is null || Draft.PartIndices.Length == 0 ? "请选择分 P"
        : string.IsNullOrWhiteSpace(Draft.Directory) ? "请选择保存目录"
        : Draft.ModeIndex == 0 && !Video.Formats.Any(f => f.Height == Draft.Height) ? $"所选画质不可用（{Draft.Height}p），请选择其他画质"
        : Message;
    public bool Ready => Video is not null && !Added && Draft is { PartIndices.Length: > 0 } && !string.IsNullOrWhiteSpace(Draft.Directory)
        && (Draft.ModeIndex == 1 || Video.Formats.Any(f => f.Height == Draft.Height));
    public void Replace(BatchParseItem value) { item = value; Message = value.Message; Refresh(); }
    public void MarkAdded() { Added = true; Message = "已加入队列"; Refresh(); }
    public void SetMessage(string text) { Message = text; Refresh(); }
    public void UseDefaults(BatchConfiguration value)
    { if (Added) return; Draft = value; HasOverride = false; Message = item.Message; Refresh(); }
    public void SaveDraft(BatchConfiguration value)
    {
        if (Added || Draft is null || (Draft.ModeIndex == value.ModeIndex && Draft.Height == value.Height &&
            Draft.Directory == value.Directory && Draft.PartIndices.SequenceEqual(value.PartIndices))) return;
        Draft = value; HasOverride = true; Message = ""; Refresh();
    }
}
