using System.Collections.ObjectModel;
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
    private MonitorSettings? settings;
    private bool ready, refreshing, commanding;
    private long cursor = long.MaxValue;
    private int selectedPage;
    private List<Activity> page = [];
    private CollectorStatus? lastStatus;
    private DateTime? loadedAt;

    public MainWindow()
    {
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            Color.FromRgb(32, 32, 32), Color.FromRgb(32, 32, 32),
            Color.FromRgb(56, 56, 56), Color.FromRgb(80, 80, 80));
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 32);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        DayPicker.SelectedDate = DateTime.Today;
        RulesGrid.ItemsSource = rules;
        AgentFilter.ItemsSource = new[] { new FilterItem("", "全部 Agent") }; AgentFilter.SelectedIndex = 0;
        OperationFilter.ItemsSource = new[] { new FilterItem("", "全部操作"), new("Write", "写入"), new("Create", "创建"), new("Truncate", "截断 / 覆盖"), new("Rename", "重命名请求"), new("Delete", "删除请求"), new("SetLength", "大小设置") };
        OperationFilter.SelectedIndex = 0;
        timer.Tick += async (_, _) => await RefreshAll();
    }

    private void ContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (TimelineGrid is null || TimelineGrid.Columns.Count < 6) return;
        TimelineGrid.Columns[5].Visibility = e.NewSize.Width < 1300 ? Visibility.Collapsed : Visibility.Visible;
        TimelineGrid.Columns[1].Width = e.NewSize.Width < 1250 ? 120 : 140;
        DetailColumn.Width = new GridLength(e.NewSize.Width < 1250 ? 260 : 300);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    { ready = true; await RefreshAll(); await ReadSettings(); timer.Start(); }
    private void OnClosed(object? sender, EventArgs e) { ready = false; timer.Stop(); }
    private QueryFilter Filter(bool timeline = false) => new()
    {
        Day = (DayPicker.SelectedDate ?? DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IncludeUnconfirmed = UnknownCheck.IsChecked == true,
        AgentId = timeline ? AgentFilter.SelectedValue as string : null,
        Operation = timeline ? OperationFilter.SelectedValue as string : null,
        Search = timeline ? PathFilter.Text.Trim() : "", BeforeId = cursor
    };

    private async Task RefreshAll()
    {
        if (!ready || refreshing || commanding) return;
        refreshing = true;
        try
        {
            var reply = await PipeProtocol.Call(new() { Command = "overview", Filter = Filter() });
            loadedAt = DateTime.Now; SetStatus(reply.Status!); RenderOverview(reply.Overview!);
            if (selectedPage == 1 && cursor == long.MaxValue) await LoadTimeline();
            if (settings is null) await ReadSettings();
        }
        catch (Exception ex) { Disconnected(ex); }
        finally { refreshing = false; }
    }

    private void SetStatus(CollectorStatus status)
    {
        lastStatus = status; StatusText.Text = Display.State(status.State);
        StatusDot.Fill = status.State == "Running" ? (Brush)FindResource("Ink") : Brushes.Transparent;
        StatusDot.Stroke = (Brush)FindResource("Ink");
        Notice.BorderBrush = (Brush)FindResource(status.State == "Faulted" ? "Ink" : "Line");
        NoticeIcon.Symbol = status.State == "Running" ? Wpf.Ui.Controls.SymbolRegular.Pulse24 : Wpf.Ui.Controls.SymbolRegular.Info24;
        NoticeText.Text = status.Detail;
        ResumeButton.IsEnabled = !commanding && status.State != "Running";
        PauseButton.IsEnabled = !commanding && status.State == "Running";
        StopButton.IsEnabled = !commanding && status.State is "Running" or "Paused";
        SaveSettingsButton.IsEnabled = !commanding;
        EtwLostValue.Text = status.EtwLost.ToString("N0");
        QueueDroppedValue.Text = status.QueueDropped.ToString("N0");
        CapturedValue.Text = status.CapturedOperations.ToString("N0");
        StoredValue.Text = status.StoredRecords.ToString("N0");
        HealthSummary.Text = $"后台启动：{Display.Time(status.StartedUtc)}　最近响应：{Display.Time(status.HeartbeatUtc)}\n无法解析位置的信号：{status.UnresolvedPaths:N0}（可能包含非磁盘信号）　后台权限：{(status.IsElevated ? "已提升" : "普通用户")}";
        FooterText.Text = $"更新于 {DateTime.Now:HH:mm:ss} · 按本机自然日统计 · 请求量不等于成功写入量或 SSD 物理写入量。";
    }

    private void RenderOverview(Overview overview)
    {
        var total = overview.Total;
        var any = total.Records > 0;
        BytesCard.Text = any ? Display.Bytes(total.RequestBytes) : "无记录";
        FilesCard.Text = any ? total.Files.ToString("N0") : "—";
        DeltaCard.Text = any && total.UnknownSizeRecords < total.Records ? Display.Delta(total.KnownSizeDelta) : "未知";
        DeltaNote.Text = any ? $"{total.UnknownSizeRecords:N0} 条缺少完整大小观测" : "缺失的观测不会补零";
        RecordsCard.Text = any ? total.Records.ToString("N0") : "无记录";
        AgentGrid.ItemsSource = overview.Agents.Select(a => new AgentView(a)).ToList();
        EmptyOverview.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        var end = DayPicker.SelectedDate ?? DateTime.Today;
        var maximum = Math.Max(1, overview.Days.Select(d => d.RequestBytes).DefaultIfEmpty(0).Max());
        DailyBars.ItemsSource = Enumerable.Range(0, 7).Select(offset =>
        {
            var date = end.AddDays(offset - 6);
            var day = overview.Days.FirstOrDefault(d => d.Day == date.ToString("yyyy-MM-dd"));
            return new DayView(date.ToString("MM-dd  ddd"), day is null ? "无记录" : Display.Bytes(day.RequestBytes), day is null ? 0 : (double)day.RequestBytes / maximum);
        }).ToList();
        var limitBytes = (long)(settings?.MaxStorageMb ?? 2048) * 1024 * 1024;
        DataUsageText.Text = Display.Bytes(overview.DataBytes);
        DataLimitText.Text = $"容量上限 {Display.Bytes(limitBytes)}";
        StorageUsage.Value = Math.Clamp(100d * overview.DataBytes / limitBytes, 0, 100);
        RetentionDaysText.Text = $"最多 {settings?.RetentionDays ?? 7} 天";
        RetentionText.Text = $"监控数据 {Display.Bytes(overview.DataBytes)} / {(settings is null ? "2 GiB" : Display.Bytes((long)settings.MaxStorageMb * 1024 * 1024))}　当前最早记录：{Display.Time(overview.OldestUtc)}\n首次启用：{Display.Time(overview.FirstActivationUtc)}。最多保留 {settings?.RetentionDays ?? 7} 天；达到容量上限会更早清理旧记录。";
        HealthGrid.ItemsSource = overview.Health.Select(h => new { Time = Display.Time(h.AtUtc), Severity = h.Severity switch { "Error" => "错误", "Warning" => "提醒", _ => "信息" }, h.Message }).ToList();
        CoverageGrid.ItemsSource = overview.Coverage.Select(c => new { Start = Display.Time(c.StartUtc), End = c.EndUtc is null ? "持续至最近响应" : Display.Time(c.EndUtc), State = Display.State(c.State), c.Detail }).ToList();
    }

    private void Disconnected(Exception exception)
    {
        StatusText.Text = "后台未连接"; StatusDot.Fill = Brushes.Transparent;
        Notice.BorderBrush = (Brush)FindResource("Ink");
        NoticeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Info24;
        NoticeText.Text = $"无法连接本机后台。{(loadedAt is { } time ? $"页面数据停留在 {time:HH:mm:ss}。" : "首次使用请双击发布包最外层的 AgentMonitor.exe 完成安装；已安装时请查看采集健康和后台任务状态。")} {exception.Message}";
        FooterText.Text = loadedAt is { } previous ? $"后台未连接 · 页面数据更新于 {previous:HH:mm:ss}，暂未刷新。" : "后台未连接 · 暂无可显示的数据。";
        ResumeButton.IsEnabled = PauseButton.IsEnabled = StopButton.IsEnabled = SaveSettingsButton.IsEnabled = false;
    }

    private async Task LoadTimeline()
    {
        var reply = await PipeProtocol.Call(new() { Command = "activities", Filter = Filter(true) });
        page = reply.Activities ?? [];
        var selectedId = (TimelineGrid.SelectedItem as ActivityView)?.Row.Id;
        var rows = page.Select(a => new ActivityView(a)).ToList();
        TimelineGrid.ItemsSource = rows;
        TimelineGrid.SelectedItem = rows.FirstOrDefault(a => a.Row.Id == selectedId);
        TimelineCount.Text = page.Count == 0 ? "此日期和筛选范围没有已保存条目；请结合采集健康查看覆盖情况。" : $"本页 {page.Count} 条 · 首次活动 {Display.Time(page[^1].FirstUtc)} 至 {Display.Time(page[0].FirstUtc)}";
        OlderButton.IsEnabled = page.Count == 200;
    }

    private async Task QueryTimeline(bool reset)
    {
        if (reset) cursor = long.MaxValue;
        try { await LoadTimeline(); } catch (Exception ex) { Disconnected(ex); }
    }
    private async void Navigate(object sender, RoutedEventArgs e)
    {
        var button = (RadioButton)sender; var index = int.Parse((string)button.Tag, CultureInfo.InvariantCulture);
        button.IsChecked = true;
        selectedPage = index; PageTitle.Text = new[] { "每日概览", "文件时间线", "采集健康", "设置与 Agent" }[index];
        PageSubtitle.Text = new[]
        {
            "从写入请求到文件归属，了解 Agent 的磁盘活动。",
            "沿时间查看文件变化，追溯 Agent 与进程来源。",
            "了解采集是否连续，以及记录中有哪些缺口。",
            "管理监控记录的保留方式与 Agent 识别规则。"
        }[index];
        var contentPages = new[] { OverviewPage, TimelinePage, HealthPage, SettingsPage };
        for (var i = 0; i < contentPages.Length; i++) contentPages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        if (index == 1) await QueryTimeline(true);
        else if (index != 3) await RefreshAll();
    }
    private void ShowTimeline(object sender, RoutedEventArgs e) => Navigate(TimelineNav, e);
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAll();
    private async void DayChanged(object? sender, SelectionChangedEventArgs e) { if (ready) { cursor = long.MaxValue; await RefreshAll(); } }
    private async void ScopeChanged(object sender, RoutedEventArgs e) { if (ready) { cursor = long.MaxValue; await RefreshAll(); } }
    private async void QueryClick(object sender, RoutedEventArgs e) => await QueryTimeline(true);
    private async void NewestClick(object sender, RoutedEventArgs e) => await QueryTimeline(true);
    private async void OlderClick(object sender, RoutedEventArgs e) { if (page.Count > 0) { cursor = page.Min(a => a.Id); await QueryTimeline(false); } }
    private async void SearchKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; await QueryTimeline(true); } }
    private void ActivitySelected(object sender, SelectionChangedEventArgs e)
    {
        var view = TimelineGrid.SelectedItem as ActivityView;
        ActivityDetailPanel.DataContext = view;
        ActivityDetailPanel.Visibility = view is null ? Visibility.Collapsed : Visibility.Visible;
        ActivityDetailEmpty.Visibility = view is null ? Visibility.Visible : Visibility.Collapsed;
        CopyPathButton.IsEnabled = OpenLocationButton.IsEnabled = view is not null;
    }
    private void CopyPath(object sender, RoutedEventArgs e) { if (TimelineGrid.SelectedItem is ActivityView view) Clipboard.SetText(view.Row.NewPath ?? view.Path); }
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

    private async Task ReadSettings()
    {
        try
        {
            var reply = await PipeProtocol.Call(new() { Command = "settings" }); settings = reply.Settings!;
            RetentionDaysBox.Text = settings.RetentionDays.ToString(CultureInfo.InvariantCulture); CapacityBox.Text = settings.MaxStorageMb.ToString(CultureInfo.InvariantCulture);
            rules.Clear(); foreach (var rule in settings.Agents) rules.Add(rule);
            var selected = AgentFilter.SelectedValue as string;
            AgentFilter.ItemsSource = new[] { new FilterItem("", "全部 Agent") }.Concat(settings.Agents.Select(a => new FilterItem(a.Id, a.Name))).Append(new("unknown", "未确认")).ToList();
            AgentFilter.SelectedValue = selected ?? "";
        }
        catch (Exception ex) { Disconnected(ex); }
    }
    private async void ReloadSettings(object sender, RoutedEventArgs e) { await ReadSettings(); SettingsFeedback.Text = settings is null ? "读取失败" : "已重新读取"; }
    private void AddAgent(object sender, RoutedEventArgs e) { var rule = new AgentRule(); rules.Add(rule); RulesGrid.SelectedItem = rule; RulesGrid.ScrollIntoView(rule); }
    private void RemoveAgent(object sender, RoutedEventArgs e) { if (RulesGrid.SelectedItem is AgentRule rule) rules.Remove(rule); }
    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (settings is null) return;
        RulesGrid.CommitEdit(DataGridEditingUnit.Cell, true); RulesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (!int.TryParse(RetentionDaysBox.Text, out var days) || !int.TryParse(CapacityBox.Text, out var limit)) { SettingsFeedback.Text = "天数和容量请填写整数。"; return; }
        try
        {
            var next = new MonitorSettings { RetentionDays = days, MaxStorageMb = limit, Agents = rules.ToList() }; next.Validate();
            SaveSettingsButton.IsEnabled = false;
            var reply = await PipeProtocol.Call(new() { Command = "save-settings", Settings = next }, 30000);
            settings = reply.Settings; SettingsFeedback.Text = "已保存，后续活动立即生效。"; await RefreshAll();
        }
        catch (Exception ex) { SettingsFeedback.Text = ex.Message; }
        finally { SaveSettingsButton.IsEnabled = true; }
    }
}
