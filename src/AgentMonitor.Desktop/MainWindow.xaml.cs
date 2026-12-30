using System.Collections.ObjectModel;
using System.ComponentModel;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AgentMonitor.Core;

namespace AgentMonitor.Desktop;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly ObservableCollection<AgentRule> rules = [];
    private readonly ObservableCollection<CleanupCandidateView> cleanupRows = [];
    private MonitorSettings? settings;
    private bool ready, refreshing, refreshRequested, commanding, updatingFilters;
    private long cursor = long.MaxValue;
    private int selectedPage, filterRevision;
    private List<Activity> page = [];
    private DateTime? loadedAt;
    private string appliedSearch = "";
    private TemporaryFileCleaner? cleaner;
    private CancellationTokenSource? cleanupCancellation;
    private bool cleanupBusy, cleanupSelectionChanging, closeAfterCleanup;
    private List<string> pendingDeletion = [];

    public MainWindow()
    {
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            Color.FromRgb(32, 32, 32), Color.FromRgb(32, 32, 32),
            Color.FromRgb(56, 56, 56), Color.FromRgb(80, 80, 80));
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 32);
        MinWidth = Math.Min(MinWidth, Width); MinHeight = Math.Min(MinHeight, Height);
        StartDatePicker.SelectedDate = DateTime.Today.AddDays(-6);
        EndDatePicker.SelectedDate = DateTime.Today;
        StartDatePicker.DisplayDateEnd = EndDatePicker.DisplayDateEnd = DateTime.Today;
        ScopeFilter.ItemsSource = new[] { new FilterItem("Agent", "仅 Agent"), new("All", "全部 C 盘") };
        ScopeFilter.SelectedIndex = 0;
        KindFilter.ItemsSource = new[] { new FilterItem("NewFiles", "新建文件"), new("Growth", "已有文件增长"), new("All", "全部文件活动") };
        KindFilter.SelectedIndex = 0;
        RangePreset.ItemsSource = new[] { new FilterItem("7", "近 7 天"), new("30", "近 30 天"), new("Custom", "自定义日期范围") };
        RangePreset.SelectedIndex = 0;
        RulesGrid.ItemsSource = rules;
        AgentFilter.ItemsSource = new[] { new FilterItem("", "全部 Agent") }; AgentFilter.SelectedIndex = 0;
        OperationFilter.ItemsSource = new[] { new FilterItem("", "全部操作"), new("Write", "写入"), new("Create", "创建"), new("Truncate", "截断 / 覆盖"), new("Rename", "重命名请求"), new("Delete", "删除请求"), new("SetLength", "大小设置") };
        OperationFilter.SelectedIndex = 0; OperationFilter.IsEnabled = false;
        CleanupAgeFilter.ItemsSource = new[] { new FilterItem("7", "超过 7 天未修改"), new("30", "超过 30 天未修改"), new("Custom", "自定义截止日期") };
        CleanupAgeFilter.SelectedIndex = 0;
        CleanupCutoffPicker.SelectedDate = DateTime.Today.AddDays(-7);
        CleanupCutoffPicker.DisplayDateEnd = DateTime.Today.AddDays(-1);
        CleanupGrid.ItemsSource = cleanupRows;
        timer.Tick += async (_, _) => await RefreshAll();
    }

    private string ActivityKind => KindFilter.SelectedValue as string ?? "NewFiles";
    private bool IncludeAllProcesses => ScopeFilter.SelectedValue as string == "All";

    private void ContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (TimelineGrid is null || TimelineGrid.Columns.Count < 6) return;
        TimelineGrid.Columns[5].Visibility = e.NewSize.Width < 1300 ? Visibility.Collapsed : Visibility.Visible;
        TimelineGrid.Columns[1].Width = e.NewSize.Width < 1250 ? 120 : 140;
        DetailColumn.Width = new GridLength(e.NewSize.Width < 1250 ? 260 : 300);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    { ready = true; UpdateFilterPresentation(); await RefreshAll(); if (ready) timer.Start(); }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!cleanupBusy) return;
        e.Cancel = true; closeAfterCleanup = true; cleanupCancellation?.Cancel();
        CleanupFeedback.Text = "正在取消当前操作，处理完成后关闭窗口。已删除的文件无法撤销。";
    }
    private void OnClosed(object? sender, EventArgs e)
    { ready = false; timer.Stop(); cleanupCancellation?.Cancel(); cleanupCancellation?.Dispose(); }

    private (DateTime Start, DateTime End) SelectedRange()
    {
        var preset = RangePreset.SelectedValue as string ?? "7";
        if (preset != "Custom") return (DateTime.Today.AddDays(preset == "30" ? -29 : -6), DateTime.Today);
        if (StartDatePicker.SelectedDate is not { } start || EndDatePicker.SelectedDate is not { } end)
            throw new ArgumentException("请选择完整的起始日期和结束日期。");
        start = start.Date; end = end.Date;
        if (start > end) throw new ArgumentException("起始日期不能晚于结束日期。");
        if (end > DateTime.Today) throw new ArgumentException("结束日期不能晚于今天。");
        if ((end - start).Days >= 366) throw new ArgumentException("单次查询最多选择 366 个自然日；只能查询仍保留的历史。");
        return (start, end);
    }
    private QueryFilter Filter()
    {
        var (start, end) = SelectedRange();
        return new()
        {
            Day = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StartDay = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EndDay = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IncludeUnconfirmed = IncludeAllProcesses, AgentId = AgentFilter.SelectedValue as string,
            ActivityKind = ActivityKind, Operation = ActivityKind == "All" ? OperationFilter.SelectedValue as string : null,
            Search = appliedSearch, BeforeId = cursor
        };
    }
    private void UpdateFilterPresentation()
    {
        CustomRangePanel.Visibility = RangePreset.SelectedValue as string == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        OperationFilter.IsEnabled = ActivityKind == "All";
        TimelineScopeNote.Text = ActivityKind switch
        {
            "NewFiles" => "仅显示已确认创建的文件；大小为所选范围内最后观测，可能继续变化。",
            "Growth" => "仅显示已有文件的正向大小变化；所选范围内新建的文件不重复计入。",
            _ => "显示成功、失败及未确认请求；请求量不等于成功写入量。"
        };
        TimelineGrid.Columns[4].Header = ActivityKind switch { "NewFiles" => "最后观测大小", "Growth" => "观测增长", _ => "请求量" };
        try
        {
            var (start, end) = SelectedRange();
            var source = AgentFilter.SelectedItem is FilterItem { Id.Length: > 0 } chosen ? $" · 来源：{chosen.Name}" : "";
            var operation = ActivityKind == "All" && OperationFilter.SelectedItem is FilterItem { Id.Length: > 0 } selectedOperation ? $" · {selectedOperation.Name}" : "";
            RangeSummary.Text = $"{start:yyyy-MM-dd} — {end:yyyy-MM-dd} · {(IncludeAllProcesses ? "全部进程（含归属未确认）" : "已识别 Agent 及其子进程")}{source}{operation} · 当前最多保留 {settings?.RetentionDays ?? 30} 天，受容量上限影响可能更短";
            FilterFeedback.Visibility = Visibility.Collapsed;
        }
        catch (ArgumentException ex) { ShowFilterError(ex.Message); }
    }
    private void ShowFilterError(string message)
    { FilterFeedback.Text = message; FilterFeedback.Visibility = Visibility.Visible; }

    private async Task RefreshAll()
    {
        if (!ready || commanding || selectedPage == 4) return;
        if (refreshing) { refreshRequested = true; return; }
        refreshing = true;
        try
        {
            do
            {
                refreshRequested = false;
                QueryFilter filter;
                try { filter = Filter(); }
                catch (ArgumentException ex) { ShowFilterError(ex.Message); return; }
                var revision = filterRevision;
                var reply = await PipeProtocol.Call(new() { Command = "overview", Filter = filter }, 20000);
                if (!ready) return;
                if (revision != filterRevision) { refreshRequested = true; continue; }
                loadedAt = DateTime.Now; SetStatus(reply.Status!); RenderOverview(reply.Overview!);
                if (selectedPage == 1 && cursor == long.MaxValue) await LoadTimeline();
                if (settings is null) await ReadSettings();
            } while (refreshRequested && ready && selectedPage != 4);
        }
        catch (Exception ex) { if (ready) Disconnected(ex); }
        finally { refreshing = false; }
    }
    private void SetStatus(CollectorStatus status)
    {
        StatusText.Text = Display.State(status.State);
        StatusDot.Fill = status.State == "Running" ? (Brush)FindResource("Ink") : Brushes.Transparent;
        StatusDot.Stroke = (Brush)FindResource("Ink");
        Notice.BorderBrush = (Brush)FindResource(status.State == "Faulted" ? "Ink" : "Line");
        NoticeIcon.Symbol = status.State == "Running" ? Wpf.Ui.Controls.SymbolRegular.Pulse24 : Wpf.Ui.Controls.SymbolRegular.Info24;
        NoticeText.Text = status.Detail;
        ResumeButton.IsEnabled = !commanding && status.State != "Running";
        PauseButton.IsEnabled = !commanding && status.State == "Running";
        StopButton.IsEnabled = !commanding && status.State is "Running" or "Paused";
        SaveSettingsButton.IsEnabled = !commanding;
        EtwLostValue.Text = status.EtwLost.ToString("N0"); QueueDroppedValue.Text = status.QueueDropped.ToString("N0");
        CapturedValue.Text = status.CapturedOperations.ToString("N0"); StoredValue.Text = status.StoredRecords.ToString("N0");
        HealthSummary.Text = $"后台启动：{Display.Time(status.StartedUtc)}　最近响应：{Display.Time(status.HeartbeatUtc)}\n无法解析位置的信号：{status.UnresolvedPaths:N0}（可能包含非磁盘信号）　后台权限：{(status.IsElevated ? "已提升" : "普通用户")}";
        if (selectedPage != 4) FooterText.Text = $"更新于 {DateTime.Now:HH:mm:ss} · 按本机自然日统计 · 大小为观测值；事件缺失及采集间断可能影响统计。";
    }
    private void RenderOverview(Overview overview)
    {
        var total = overview.Total;
        var any = total.Records > 0;
        switch (ActivityKind)
        {
            case "NewFiles":
                BytesLabel.Text = "新增文件观测大小"; BytesNote.Text = "所选范围内最后观测，可能继续变化";
                BytesCard.Text = total.NewFiles > 0 ? total.NewFilesUnknownSize == total.NewFiles ? "未知" : Display.Bytes(total.NewFileBytes) : "无记录";
                FilesLabel.Text = "新增文件"; FilesCard.Text = total.NewFiles.ToString("N0");
                DeltaLabel.Text = "大小未知文件"; DeltaCard.Text = total.NewFilesUnknownSize.ToString("N0");
                DeltaNote.Text = "未获取大小的文件不补零"; RecordsNote.Text = "已确认创建，按文件身份去重";
                TrendTitle.Text = "新增文件趋势"; RankingCaption.Text = "按新增文件的已知观测大小排序";
                break;
            case "Growth":
                BytesLabel.Text = "已有文件观测增长"; BytesNote.Text = "仅累加正向变化，不含选期新建文件";
                BytesCard.Text = any ? Display.Delta(total.ExistingGrowthBytes) : "无记录";
                FilesLabel.Text = "发生增长的已有文件"; FilesCard.Text = total.GrowthFiles.ToString("N0");
                DeltaLabel.Text = "增长观测记录"; DeltaCard.Text = total.Records.ToString("N0");
                DeltaNote.Text = "缺少基线的活动不推算增长"; RecordsNote.Text = "按已知前后大小观测筛选";
                TrendTitle.Text = "已有文件增长趋势"; RankingCaption.Text = "按已有文件的正向观测增长排序";
                break;
            default:
                BytesLabel.Text = "累计写入请求量"; BytesNote.Text = "含成功、失败及未确认请求";
                BytesCard.Text = any ? Display.Bytes(total.RequestBytes) : "无记录";
                FilesLabel.Text = "涉及文件"; FilesCard.Text = total.Files.ToString("N0");
                DeltaLabel.Text = "已观测大小变化";
                DeltaCard.Text = any && total.UnknownSizeRecords < total.Records ? Display.Delta(total.KnownSizeDelta) : "未知";
                DeltaNote.Text = $"{total.UnknownSizeRecords:N0} 条缺少完整大小观测";
                RecordsNote.Text = "同进程同文件写入按秒合并";
                TrendTitle.Text = "写入请求趋势"; RankingCaption.Text = "按累计写入请求量排序，包含失败及未确认请求";
                break;
        }
        RecordsCard.Text = total.Records.ToString("N0");
        RankingTitle.Text = IncludeAllProcesses ? "活动来源排行" : "Agent 活动排行";
        AgentGrid.ItemsSource = overview.Agents.Select(a => new AgentView(a, ActivityKind)).OrderByDescending(a => a.RankValue).ToList();
        AgentGrid.Columns[0].Header = IncludeAllProcesses ? "来源" : "AGENT";
        AgentGrid.Columns[1].Header = ActivityKind switch { "NewFiles" => "观测大小（已知）", "Growth" => "观测增长", _ => "写入请求量" };
        AgentGrid.Columns[2].Header = ActivityKind switch { "NewFiles" => "新增文件", "Growth" => "增长文件", _ => "涉及文件" };
        AgentGrid.Columns[3].Header = ActivityKind == "NewFiles" ? "大小未知文件" : "请求次数";
        AgentGrid.Columns[4].Visibility = ActivityKind == "NewFiles" ? Visibility.Collapsed : Visibility.Visible;
        EmptyOverview.Text = "此日期和筛选范围没有已保存记录。请结合采集健康判断覆盖情况。";
        EmptyOverview.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        var (start, end) = SelectedRange();
        long Metric(DayTotal day) => ActivityKind switch { "NewFiles" => day.NewFileBytes, "Growth" => day.ExistingGrowthBytes, _ => day.RequestBytes };
        var maximum = Math.Max(1, overview.Days.Select(Metric).DefaultIfEmpty(0).Max());
        TrendCaption.Text = $"{start:MM-dd} 至 {end:MM-dd} · {(ActivityKind == "NewFiles" ? "按创建日归组，显示已知观测大小" : ActivityKind == "Growth" ? "每日正向观测增长" : "每日累计写入请求量")}";
        DailyBars.ItemsSource = Enumerable.Range(0, (end - start).Days + 1).Select(offset =>
        {
            var date = start.AddDays(offset);
            var day = overview.Days.FirstOrDefault(d => d.Day == date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var description = day is null ? "无记录" : ActivityKind == "NewFiles" ? $"{day.NewFiles:N0} 个 · {(day.NewFilesUnknownSize == day.NewFiles ? "大小未知" : Display.Bytes(day.NewFileBytes))}" : Display.Bytes(Metric(day));
            return new DayView(date.ToString("MM-dd  ddd"), description, day is null ? 0 : (double)Metric(day) / maximum);
        }).ToList();
        var limitBytes = (long)(settings?.MaxStorageMb ?? 2048) * 1024 * 1024;
        DataUsageText.Text = Display.Bytes(overview.DataBytes); DataLimitText.Text = $"容量上限 {Display.Bytes(limitBytes)}";
        StorageUsage.Value = Math.Clamp(100d * overview.DataBytes / limitBytes, 0, 100);
        RetentionDaysText.Text = $"最多 {settings?.RetentionDays ?? 30} 天";
        RetentionText.Text = $"监控数据 {Display.Bytes(overview.DataBytes)} / {Display.Bytes(limitBytes)}　当前最早记录：{Display.Time(overview.OldestUtc)}\n首次启用：{Display.Time(overview.FirstActivationUtc)}。当前最多保留 {settings?.RetentionDays ?? 30} 天；达到容量上限会更早清理旧记录，缺失历史无法补回。";
        HealthGrid.ItemsSource = overview.Health.Select(h => new { Time = Display.Time(h.AtUtc), Severity = h.Severity switch { "Error" => "错误", "Warning" => "提醒", _ => "信息" }, h.Message }).ToList();
        CoverageGrid.ItemsSource = overview.Coverage.Select(c => new { Start = Display.Time(c.StartUtc), End = c.EndUtc is null ? "持续至最近响应" : Display.Time(c.EndUtc), State = Display.State(c.State), c.Detail }).ToList();
        UpdateFilterPresentation();
    }
    private void Disconnected(Exception exception)
    {
        StatusText.Text = "后台未连接"; StatusDot.Fill = Brushes.Transparent;
        Notice.BorderBrush = (Brush)FindResource("Ink"); NoticeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Info24;
        NoticeText.Text = $"无法连接本机后台。{(loadedAt is { } time ? $"页面数据停留在 {time:HH:mm:ss}。" : "首次使用请双击发布包最外层的 AgentMonitor.exe 完成安装；已安装时请查看采集健康和后台任务状态。")} {exception.Message}";
        FooterText.Text = loadedAt is { } previous ? $"后台未连接 · 页面数据更新于 {previous:HH:mm:ss}，暂未刷新。" : "后台未连接 · 暂无可显示的数据。";
        ResumeButton.IsEnabled = PauseButton.IsEnabled = StopButton.IsEnabled = SaveSettingsButton.IsEnabled = false;
    }
    private async Task LoadTimeline()
    {
        var revision = filterRevision; var requestedCursor = cursor;
        var reply = await PipeProtocol.Call(new() { Command = "activities", Filter = Filter() }, 20000);
        if (!ready || revision != filterRevision || requestedCursor != cursor) return;
        page = reply.Activities ?? [];
        var selectedId = (TimelineGrid.SelectedItem as ActivityView)?.Row.Id;
        var rows = page.Select(a => new ActivityView(a, ActivityKind)).ToList();
        TimelineGrid.ItemsSource = rows; TimelineGrid.SelectedItem = rows.FirstOrDefault(a => a.Row.Id == selectedId);
        TimelineCount.Text = page.Count == 0 ? "此日期和筛选范围没有已保存条目；请结合采集健康查看覆盖情况。" : $"本页 {page.Count} 条 · 首次活动 {Display.Time(page[^1].FirstUtc)} 至 {Display.Time(page[0].FirstUtc)}";
        OlderButton.IsEnabled = page.Count == 200;
    }
    private async Task QueryTimeline(bool reset)
    {
        if (reset) cursor = long.MaxValue;
        try { await LoadTimeline(); }
        catch (ArgumentException ex) { ShowFilterError(ex.Message); }
        catch (Exception ex) { Disconnected(ex); }
    }
    private async void Navigate(object sender, RoutedEventArgs e)
    {
        var button = (RadioButton)sender; var index = int.Parse((string)button.Tag, CultureInfo.InvariantCulture);
        button.IsChecked = true; selectedPage = index;
        PageTitle.Text = new[] { "每日概览", "文件时间线", "采集健康", "设置与 Agent", "C 盘清理" }[index];
        PageSubtitle.Text = new[] { "按范围查看新建文件、已有文件增长和来源。", "沿时间查看文件变化，追溯 Agent 与进程来源。", "了解采集是否连续，以及记录中有哪些缺口。", "管理监控记录的保留方式与 Agent 识别规则。", "先检查候选文件，再手动确认清理。" }[index];
        var contentPages = new[] { OverviewPage, TimelinePage, HealthPage, SettingsPage, CleanupPage };
        for (var i = 0; i < contentPages.Length; i++) contentPages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        MonitoringToolbar.Visibility = index is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = index == 4 ? Visibility.Collapsed : Visibility.Visible;
        if (index == 4) { EnsureCleaner(); FooterText.Text = "清理使用当前用户权限 · 监控日期范围与清理截止时间分别设置。"; }
        else if (index != 3) { cursor = long.MaxValue; await RefreshAll(); }
    }
    private void ShowTimeline(object sender, RoutedEventArgs e) => Navigate(TimelineNav, e);
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAll();
    private async void MonitorFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingFilters) return;
        if (ReferenceEquals(sender, ScopeFilter)) PopulateAgentFilter();
        filterRevision++; cursor = long.MaxValue; ClearMonitorResults(); UpdateFilterPresentation(); await RefreshAll();
    }
    private async void QueryClick(object sender, RoutedEventArgs e)
    { appliedSearch = PathFilter.Text.Trim(); filterRevision++; cursor = long.MaxValue; ClearMonitorResults(); UpdateFilterPresentation(); await RefreshAll(); }
    private void ClearMonitorResults()
    {
        BytesCard.Text = FilesCard.Text = DeltaCard.Text = RecordsCard.Text = "—";
        DailyBars.ItemsSource = null; AgentGrid.ItemsSource = null; TimelineGrid.ItemsSource = null;
        page = []; OlderButton.IsEnabled = false;
        TimelineCount.Text = "正在应用筛选…";
        EmptyOverview.Text = "正在应用筛选…"; EmptyOverview.Visibility = Visibility.Visible;
    }
    private async void NewestClick(object sender, RoutedEventArgs e) => await QueryTimeline(true);
    private async void OlderClick(object sender, RoutedEventArgs e)
    { if (page.Count > 0) { cursor = page.Min(a => a.Id); await QueryTimeline(false); } }
    private void SearchKeyDown(object sender, KeyEventArgs e)
    { if (e.Key == Key.Enter) { e.Handled = true; QueryClick(sender, e); } }
    private void ActivitySelected(object sender, SelectionChangedEventArgs e)
    {
        var view = TimelineGrid.SelectedItem as ActivityView;
        ActivityDetailPanel.DataContext = view;
        ActivityDetailPanel.Visibility = view is null ? Visibility.Collapsed : Visibility.Visible;
        ActivityDetailEmpty.Visibility = view is null ? Visibility.Visible : Visibility.Collapsed;
        CopyPathButton.IsEnabled = OpenLocationButton.IsEnabled = view is not null;
    }
    private void CopyPath(object sender, RoutedEventArgs e)
    { if (TimelineGrid.SelectedItem is ActivityView view) Clipboard.SetText(view.Row.NewPath ?? view.Path); }
    private void OpenLocation(object sender, RoutedEventArgs e)
    {
        if (TimelineGrid.SelectedItem is not ActivityView view) return;
        var path = view.Row.NewPath ?? view.Path;
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
            else NoticeText.Text = "文件及上级目录已不存在；时间线记录仍保留。";
        }
        catch (Exception ex) { NoticeText.Text = ex.Message; }
    }
    private async Task Control(string command)
    {
        if (commanding) return; commanding = true;
        ResumeButton.IsEnabled = PauseButton.IsEnabled = StopButton.IsEnabled = false;
        try { var reply = await PipeProtocol.Call(new() { Command = command }, 15000); commanding = false; SetStatus(reply.Status!); await RefreshAll(); }
        catch (Exception ex) { Disconnected(ex); }
        finally { commanding = false; }
    }
    private async void Resume(object sender, RoutedEventArgs e) => await Control("resume");
    private async void Pause(object sender, RoutedEventArgs e) => await Control("pause");
    private async void Stop(object sender, RoutedEventArgs e) => await Control("stop");
    private void PopulateAgentFilter()
    {
        updatingFilters = true;
        try
        {
            var selected = AgentFilter.SelectedValue as string ?? "";
            var items = new[] { new FilterItem("", IncludeAllProcesses ? "全部来源" : "全部 Agent") }.Concat((settings?.Agents ?? []).Select(a => new FilterItem(a.Id, a.Name))).ToList();
            if (IncludeAllProcesses) items.Add(new("unknown", "归属未确认"));
            AgentFilter.ItemsSource = items; AgentFilter.SelectedValue = items.Any(item => item.Id == selected) ? selected : "";
        }
        finally { updatingFilters = false; }
    }
    private async Task ReadSettings()
    {
        try
        {
            var reply = await PipeProtocol.Call(new() { Command = "settings" }); settings = reply.Settings!;
            RetentionDaysBox.Text = settings.RetentionDays.ToString(CultureInfo.InvariantCulture); CapacityBox.Text = settings.MaxStorageMb.ToString(CultureInfo.InvariantCulture);
            rules.Clear(); foreach (var rule in settings.Agents) rules.Add(rule);
            PopulateAgentFilter(); UpdateFilterPresentation();
        }
        catch (Exception ex) { Disconnected(ex); }
    }
    private async void ReloadSettings(object sender, RoutedEventArgs e)
    { await ReadSettings(); SettingsFeedback.Text = settings is null ? "读取失败" : "已重新读取"; }
    private void AddAgent(object sender, RoutedEventArgs e)
    { var rule = new AgentRule(); rules.Add(rule); RulesGrid.SelectedItem = rule; RulesGrid.ScrollIntoView(rule); }
    private void RemoveAgent(object sender, RoutedEventArgs e)
    { if (RulesGrid.SelectedItem is AgentRule rule) rules.Remove(rule); }
    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (settings is null) return;
        RulesGrid.CommitEdit(DataGridEditingUnit.Cell, true); RulesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (!int.TryParse(RetentionDaysBox.Text, out var days) || !int.TryParse(CapacityBox.Text, out var limit)) { SettingsFeedback.Text = "天数和容量请填写整数。"; return; }
        try
        {
            var next = new MonitorSettings { RetentionDays = days, MaxStorageMb = limit, Agents = rules.ToList() }; next.Validate(); SaveSettingsButton.IsEnabled = false;
            var reply = await PipeProtocol.Call(new() { Command = "save-settings", Settings = next }, 30000);
            settings = reply.Settings; SettingsFeedback.Text = "已保存，后续活动立即生效。已清理的历史无法恢复。";
            PopulateAgentFilter(); UpdateFilterPresentation(); await RefreshAll();
        }
        catch (Exception ex) { SettingsFeedback.Text = ex.Message; }
        finally { SaveSettingsButton.IsEnabled = true; }
    }

    private void EnsureCleaner()
    {
        if (cleaner is not null) return;
        try
        {
            cleaner = new TemporaryFileCleaner(); CleanupRootText.Text = cleaner.RootPath;
            if (!cleaner.IsSupported) CleanupFeedback.Text = cleaner.UnavailableReason;
            ScanCleanupButton.IsEnabled = cleaner.IsSupported;
        }
        catch (Exception ex) { CleanupFeedback.Text = ex.Message; ScanCleanupButton.IsEnabled = false; }
    }
    private void ClearCleanupRows()
    {
        cleaner?.InvalidateScan();
        foreach (var row in cleanupRows) row.PropertyChanged -= CleanupRowChanged;
        cleanupRows.Clear(); pendingDeletion.Clear(); CleanupConfirmation.Visibility = Visibility.Collapsed; UpdateCleanupSelection();
    }
    private void CleanupCriteriaChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ready || cleanupBusy) return;
        CleanupCustomPanel.Visibility = CleanupAgeFilter.SelectedValue as string == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        ClearCleanupRows(); CleanupFeedback.Text = "条件已更新，请重新扫描。扫描不会删除文件。";
    }
    private DateTime CleanupCutoffUtc()
    {
        if (CleanupAgeFilter.SelectedValue as string != "Custom") return DateTime.UtcNow.AddDays(CleanupAgeFilter.SelectedValue as string == "30" ? -30 : -7);
        if (CleanupCutoffPicker.SelectedDate is not { } selected) throw new ArgumentException("请选择清理截止日期。");
        var cutoff = DateTime.SpecifyKind(selected.Date, DateTimeKind.Local).ToUniversalTime();
        if (cutoff > DateTime.UtcNow.AddHours(-24)) throw new ArgumentException("清理截止时间需早于 24 小时前，请选择更早的日期。");
        return cutoff;
    }
    private void SetCleanupBusy(bool value)
    {
        cleanupBusy = value;
        CleanupAgeFilter.IsEnabled = CleanupCutoffPicker.IsEnabled = !value;
        ScanCleanupButton.IsEnabled = !value && cleaner?.IsSupported == true;
        CancelCleanupButton.IsEnabled = value; CleanupProgress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in cleanupRows) row.CanSelect = !value && !row.Consumed;
        UpdateCleanupSelection();
    }
    private async void ScanCleanupClick(object sender, RoutedEventArgs e)
    {
        if (cleanupBusy) return; EnsureCleaner();
        if (cleaner is not { IsSupported: true } activeCleaner) return;
        DateTime cutoff;
        try { cutoff = CleanupCutoffUtc(); }
        catch (ArgumentException ex) { CleanupFeedback.Text = ex.Message; return; }
        ClearCleanupRows(); cleanupCancellation?.Dispose(); cleanupCancellation = new CancellationTokenSource();
        var token = cleanupCancellation.Token; SetCleanupBusy(true); CleanupFeedback.Text = "正在扫描当前用户的 C 盘临时目录…";
        try
        {
            var result = await Task.Run(() => activeCleaner.Scan(cutoff, token), token);
            if (!ready) return;
            foreach (var candidate in result.Candidates)
            {
                var row = new CleanupCandidateView(candidate, result.CutoffUtc); row.PropertyChanged += CleanupRowChanged; cleanupRows.Add(row);
            }
            CleanupFeedback.Text = $"扫描完成：{result.Candidates.Count:N0} 个候选，合计 {Display.Bytes(result.Candidates.Sum(file => file.Size))}；跳过 {result.SkippedCount:N0} 项。{(result.Truncated ? "已达到扫描数量上限，本次仅显示部分候选。" : "请检查后勾选。")}";
        }
        catch (OperationCanceledException) { CleanupFeedback.Text = "扫描已取消，请重新扫描；未删除任何文件。"; }
        catch (Exception ex) { CleanupFeedback.Text = $"扫描失败：{ex.Message}"; }
        finally { FinishCleanupOperation(); }
    }
    private void CleanupRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CleanupCandidateView.Selected) || cleanupSelectionChanging) return;
        pendingDeletion.Clear(); CleanupConfirmation.Visibility = Visibility.Collapsed; UpdateCleanupSelection();
    }
    private void UpdateCleanupSelection()
    {
        var selectable = cleanupRows.Where(row => !row.Consumed).ToList(); var selected = selectable.Where(row => row.Selected).ToList();
        CleanupSelectionText.Text = selected.Count == 0 ? "尚未选择文件" : $"已选择 {selected.Count:N0} 个文件 · {Display.Bytes(selected.Sum(row => row.Candidate.Size))}";
        DeleteCleanupButton.IsEnabled = !cleanupBusy && selected.Count > 0; SelectAllCleanupCheck.IsEnabled = !cleanupBusy && selectable.Count > 0;
        cleanupSelectionChanging = true; SelectAllCleanupCheck.IsChecked = selectable.Count > 0 && selected.Count == selectable.Count; cleanupSelectionChanging = false;
    }
    private void SelectAllCleanup(object sender, RoutedEventArgs e)
    {
        if (cleanupSelectionChanging || cleanupBusy) return;
        cleanupSelectionChanging = true; var selected = SelectAllCleanupCheck.IsChecked == true;
        foreach (var row in cleanupRows.Where(row => !row.Consumed)) row.Selected = selected;
        cleanupSelectionChanging = false; pendingDeletion.Clear(); CleanupConfirmation.Visibility = Visibility.Collapsed; UpdateCleanupSelection();
    }
    private void DeleteCleanupClick(object sender, RoutedEventArgs e)
    {
        if (cleanupBusy) return;
        var selected = cleanupRows.Where(row => row.Selected && !row.Consumed).ToList(); if (selected.Count == 0) return;
        pendingDeletion = selected.Select(row => row.Candidate.Id).ToList();
        CleanupConfirmationText.Text = $"将永久删除当前勾选的 {selected.Count:N0} 个文件，扫描大小合计 {Display.Bytes(selected.Sum(row => row.Candidate.Size))}。文件不会进入回收站，操作无法撤销。执行时会重新核验文件，变更、占用或权限不足的项目会跳过。";
        CleanupConfirmation.Visibility = Visibility.Visible; ConfirmCleanupButton.Focus();
    }
    private void DismissCleanupConfirmation(object sender, RoutedEventArgs e)
    { pendingDeletion.Clear(); CleanupConfirmation.Visibility = Visibility.Collapsed; }
    private async void ConfirmCleanupClick(object sender, RoutedEventArgs e)
    {
        if (cleanupBusy || cleaner is null || pendingDeletion.Count == 0) return;
        var ids = pendingDeletion.ToArray(); pendingDeletion.Clear(); CleanupConfirmation.Visibility = Visibility.Collapsed;
        cleanupCancellation?.Dispose(); cleanupCancellation = new CancellationTokenSource(); var token = cleanupCancellation.Token;
        SetCleanupBusy(true); CleanupFeedback.Text = "正在核验并清理所选文件…";
        try
        {
            var activeCleaner = cleaner; var result = await Task.Run(() => activeCleaner.DeleteSelected(ids, token));
            var rowsById = cleanupRows.ToDictionary(row => row.Candidate.Id, StringComparer.Ordinal);
            foreach (var item in result.Items)
            {
                if (rowsById.TryGetValue(item.Id, out var row)) row.StatusText = $"{item.Status switch { CleanupItemStatus.Deleted => "已删除", CleanupItemStatus.Cancelled => "已取消", _ => "已跳过" }} · {item.Detail}";
            }
            CleanupFeedback.Text = $"{(result.Cancelled ? "清理已取消" : "清理完成")}：已删除 {result.DeletedCount:N0} 个文件，文件大小合计 {Display.Bytes(result.DeletedBytes)}；跳过 {result.SkippedCount:N0} 项。再次清理需要重新扫描。";
        }
        catch (Exception ex) { CleanupFeedback.Text = $"清理中断：{ex.Message} 请检查下方结果并重新扫描。"; }
        finally
        {
            cleanupSelectionChanging = true;
            foreach (var row in cleanupRows) { row.Consumed = true; row.Selected = false; row.CanSelect = false; }
            cleanupSelectionChanging = false; FinishCleanupOperation();
        }
    }
    private void CancelCleanupClick(object sender, RoutedEventArgs e)
    { cleanupCancellation?.Cancel(); CancelCleanupButton.IsEnabled = false; CleanupFeedback.Text = "正在取消当前操作，请稍候…"; }
    private void FinishCleanupOperation()
    {
        SetCleanupBusy(false); cleanupCancellation?.Dispose(); cleanupCancellation = null;
        if (closeAfterCleanup) { closeAfterCleanup = false; Close(); }
    }
}
