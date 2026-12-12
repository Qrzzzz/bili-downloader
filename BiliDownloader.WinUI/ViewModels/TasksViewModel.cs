using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BiliDownloader.WinUI.Models;
using BiliDownloader.WinUI.Services;

namespace BiliDownloader.WinUI.ViewModels;

public sealed class TaskRow(DownloadTask task, ApplicationSession session) : ViewModelBase
{
    public DownloadTask Value { get; private set; } = task;
    private DownloadTask? detail;
    private Task? detailRequest;
    private bool detailOpen;
    public bool DetailOpen { get => detailOpen; set { Set(ref detailOpen, value); Refresh(); } }
    public Visibility DetailVisibility => DetailOpen ? Visibility.Visible : Visibility.Collapsed;
    public string DetailButtonText => DetailOpen ? "收起详情" : "详情";
    public Visibility MetricsVisibility => string.IsNullOrWhiteSpace(Metrics) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RemoveVisibility => !Active && Value.State != "queued" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReorderVisibility => Value.State == "queued" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OpenVisibility => Value.State is "completed" or "partial" ? Visibility.Visible : Visibility.Collapsed;
    public bool CanInspect => session.Connected && !session.Closing;
    public string Id => Value.TaskId;
    public string Title => Value.Title;
    public string Specification => $"{Value.FormatLabel} · {Value.PartCount} 个分 P";
    public bool Active => Value.State is "preparing" or "downloading" or "waiting_resources" or "merging" or "converting" or "postprocessing" or "verifying" or "cancelling";
    public bool NeedsAttention => Value.State is "partial" or "failed" or "cancelled" or "interrupted" or "blocked";
    public bool CanAct => session.Connected && !session.Closing && !Value.Foreign;
    public bool CanCancel => CanAct && (Active || Value.State == "queued") && Value.State != "cancelling";
    public bool CanResume => CanAct && NeedsAttention;
    public bool CanRetry => CanResume && Value.State is "failed" or "partial";
    public bool CanRemove => CanAct && !Active && Value.State != "queued";
    public bool CanReorder => CanAct && Value.State == "queued";
    public Visibility CancelVisibility => Active || Value.State == "queued" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResumeVisibility => NeedsAttention ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReauthorizeVisibility => NeedsAttention && Value.CredentialMode == "saved" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => Value.State is "failed" or "partial" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressVisibility => Active ? Visibility.Visible : Visibility.Collapsed;
    public bool Indeterminate => Value.State != "downloading" || Value.Progress?.OverallPercent is null;
    public double Percent => Math.Clamp(Value.Progress?.OverallPercent ?? 0, 0, 100);
    public string StateGlyph => Active ? "\uE896" : NeedsAttention ? "\uE7BA"
        : Value.State == "completed" ? "\uE73E" : "\uE823";
    public string StateText => (Value.Foreign ? "其他窗口 · " : "") + (Value.State switch
    {
        "queued" => "等待下载", "preparing" => "正在准备", "downloading" => "正在下载",
        "waiting_resources" => "等待处理资源", "merging" => "正在合并", "converting" => "正在转换 MP3",
        "postprocessing" => "正在处理", "verifying" => "正在校验", "cancelling" => "正在安全取消",
        "completed" => "已完成", "partial" => "部分完成", "failed" => "失败", "cancelled" => "已取消",
        "interrupted" => "已中断", "blocked" => "需处理", _ => "未知状态"
    });
    public string Metrics => Value.Progress is { } p && Active
        ? $"P{p.PartIndex} · {p.PartNumber}/{p.PartCount} · {Percent:0.#}%" +
          (p.SpeedBytesPerSecond is { } speed ? $" · {speed / 1048576:0.00} MiB/s" : "") : Value.Message;
    public string Directory => Value.OutputDir;
    public string Details => detail is null ? "" : string.Join(Environment.NewLine,
        (detail.Result?.PartResults ?? []).Where(p => p.Status != "completed")
            .Select(p => $"{p.Label} · {p.StatusText}" + (p.Error is { } e ? $" · {e.Message}" : "")));
    public Visibility IssuesVisibility => string.IsNullOrWhiteSpace(Details) ? Visibility.Collapsed : Visibility.Visible;
    public string Logs => detail?.Logs ?? "";
    public TaskAttempt[] Attempts => detail?.Attempts ?? [];
    public int AttemptsDropped => detail?.AttemptsDropped ?? 0;
    public ObservableCollection<OutputFileItem> Files { get; } = [];
    private OutputFileItem? selectedFile;
    public OutputFileItem? SelectedFile { get => selectedFile; set { Set(ref selectedFile, value); Refresh(); } }
    public bool CanOpenFile => SelectedFile is not null && File.Exists(SelectedFile.Path);
    public bool CanOpenFolder => System.IO.Directory.Exists(Directory);
    public void Update(DownloadTask value) { Value = value; Refresh(); }
    public Task LoadDetailsAsync()
    {
        if (detailRequest is { IsCompleted: false }) return detailRequest;
        if (!session.Connected || session.Closing) return Task.CompletedTask;
        return detailRequest = ReadDetailsAsync();
    }
    private async Task ReadDetailsAsync()
    {
        var reply = Protocol.Read<TaskReply>(await session.Client.RequestAsync("tasks.get", new { task_id = Id }));
        ApplyDetails(reply.Task);
    }
    internal void ApplyDetails(DownloadTask value)
    {
        detail = value;
        string? selected = SelectedFile?.Path;
        Files.Clear();
        foreach (var path in detail.Result?.SavedFiles ?? []) Files.Add(new OutputFileItem(path));
        SelectedFile = Files.FirstOrDefault(f => f.Path == selected) ?? Files.FirstOrDefault();
        Refresh();
    }
}

public sealed class TasksViewModel(ApplicationSession session) : ViewModelBase
{
    private readonly Dictionary<string, TaskRow> rows = [];
    public ObservableCollection<TaskRow> Items { get; } = [];
    private long revision = -1;
    private bool refreshing;
    private int filterIndex;
    public int FilterIndex { get => filterIndex; set { if (Set(ref filterIndex, value)) Refilter(); } }
    public bool Paused { get; private set; }
    public string PauseGlyph => Paused ? "\uE768" : "\uE769";
    public string PauseText => Paused ? "继续队列" : "暂停队列";
    public bool CanManage => session.Connected && !session.Closing;
    public bool CanClearCompleted => CanManage && rows.Values.Any(r => r.Value.State == "completed" && r.CanRemove);
    public bool SavedRunning => rows.Values.Any(r => r.Active && r.Value.CredentialMode == "saved" && !r.Value.Foreign);
    public int PendingCount => rows.Values.Count(r => r.Active || r.Value.State == "queued");
    public Visibility BadgeVisibility => PendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string NavigationName => PendingCount > 0 ? $"任务，{PendingCount} 个下载任务等待或执行中" : "任务";
    public string EmptyTitle => rows.Count == 0 ? "从第一个下载开始" : "这里暂时没有任务";
    public Visibility ClearVisibility => rows.Values.Any(r => r.Value.State == "completed") ? Visibility.Visible : Visibility.Collapsed;
    public string Summary => $"运行 {rows.Values.Count(r => r.Active)} · 等待 {rows.Values.Count(r => r.Value.State == "queued")} · " +
        $"{rows.Values.Where(r => r.Active).Sum(r => r.Value.Progress?.SpeedBytesPerSecond ?? 0) / 1048576:0.00} MiB/s" + (Paused ? " · 队列已暂停" : "");
    public string EmptyText => rows.Count == 0 ? "还没有任务。在“添加下载”中解析视频并加入队列。" : "此筛选下没有任务。";
    public Visibility EmptyVisibility => Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public void Apply(TaskSnapshot snapshot)
    {
        if (snapshot.Revision < revision) return;
        revision = snapshot.Revision; Paused = snapshot.Paused;
        var ids = snapshot.Tasks.Select(t => t.TaskId).ToHashSet();
        foreach (var id in rows.Keys.Where(id => !ids.Contains(id)).ToArray()) rows.Remove(id);
        foreach (var task in snapshot.Tasks) Upsert(task);
        Refilter();
    }
    public void Changed(TaskChange change)
    {
        if (change.Revision <= revision) return;
        revision = change.Revision; Paused = change.Paused; Upsert(change.Task); Refilter();
    }
    public void Upsert(DownloadTask task)
    {
        if (rows.TryGetValue(task.TaskId, out var row))
        {
            if (task.Revision < row.Value.Revision) return;
            bool changed = task.State != row.Value.State;
            row.Update(task);
            if (changed && task.State is "completed" or "partial" or "failed" or "cancelled" or "interrupted" or "blocked")
                session.Shell.Notify($"{task.Title}：{row.StateText}。" + task.Message,
                    task.State == "completed" ? InfoBarSeverity.Success : task.State == "failed" ? InfoBarSeverity.Error : InfoBarSeverity.Warning);
        }
        else rows[task.TaskId] = new TaskRow(task, session);
    }
    private void Refilter()
    {
        var wanted = rows.Values.Where(r => FilterIndex switch
        { 1 => r.Active || r.Value.State == "queued", 2 => r.Value.State == "completed", 3 => r.NeedsAttention, _ => true })
            .OrderBy(r => r.Value.Position).ToArray();
        for (int i = Items.Count - 1; i >= 0; i--) if (!wanted.Contains(Items[i])) Items.RemoveAt(i);
        for (int i = 0; i < wanted.Length; i++)
        {
            int old = Items.IndexOf(wanted[i]);
            if (old < 0) Items.Insert(i, wanted[i]); else if (old != i) Items.Move(old, i);
        }
        Refresh(); session.Account.Refresh();
    }
    public async Task ReloadAsync()
    {
        if (!CanManage || refreshing) return;
        refreshing = true;
        try
        {
            Apply(Protocol.Read<TaskSnapshot>(await session.Client.RequestAsync("tasks.list")));
            foreach (var row in rows.Values.Where(r => r.DetailOpen).ToArray()) await row.LoadDetailsAsync();
        }
        finally { refreshing = false; }
    }
    public async Task TogglePauseAsync()
    {
        Apply(Protocol.Read<TaskSnapshot>(await session.Client.RequestAsync(Paused ? "queue.resume" : "queue.pause")));
        session.Shell.Notify(Paused ? "队列已暂停；正在执行的任务会继续。" : "队列已继续。", InfoBarSeverity.Success);
    }
    public async Task ActAsync(TaskRow row, string action, bool reauthorize = false)
    {
        await session.Client.RequestAsync("tasks." + action, new { task_id = row.Id, reauthorize });
        await ReloadAsync();
        session.Shell.Notify(action switch
        {
            "cancel" => $"已请求取消“{row.Title}”，请等待任务安全结束。",
            "resume" => $"已提交继续下载请求：{row.Title}。",
            "retry" => $"已提交重试请求：{row.Title}。",
            "remove" => "任务记录已移除，下载文件已保留。",
            "reorder" => "任务已移至队首。",
            _ => "任务操作已完成。"
        }, action == "cancel" ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }
    public async Task ClearCompletedAsync()
    {
        int count = 0;
        foreach (var row in rows.Values.Where(r => r.Value.State == "completed" && r.CanRemove).ToArray())
        {
            await session.Client.RequestAsync("tasks.remove", new { task_id = row.Id });
            count++;
        }
        await ReloadAsync();
        session.Shell.Notify(count > 0 ? $"已清理 {count} 条已完成记录，下载文件已保留。" : "没有可清理的已完成记录。",
            count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
    }
    public void Disconnected()
    {
        foreach (var row in rows.Values.Where(r => r.Active)) row.Update(row.Value with { State = "interrupted", Message = "后端连接已中断，重新打开后可确认恢复。", Progress = null });
        Refilter();
    }
}
