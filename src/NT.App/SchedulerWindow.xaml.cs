using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NT.Core;

namespace NT.App;

/// <summary>Dedicated Queues &amp; Scheduler dialog: manage queues, file execution order, start/stop schedules, concurrency, and post-queue actions.</summary>
public partial class SchedulerWindow : Window
{
    private readonly DownloadManager _manager;
    private readonly ObservableCollection<QueueListRow> _queueRows = new();
    private readonly ObservableCollection<QueueFileRow> _fileRows = new();
    private string _selectedQueueId;
    private bool _loadingSettings;
    private bool _closed;
    private int _refreshPending;

    public sealed record QueueListRow(string Id, string Name, bool IsBuiltIn, bool IsRunning, bool HasSchedule, string CountBadge, string StatusSummary);
    public sealed record QueueFileRow(int Position, string Id, string FileName, string FilePath, string SizeText, string StatusText);

    public SchedulerWindow(DownloadManager manager, string? initialQueueId = null)
    {
        _manager = manager;
        _selectedQueueId = string.IsNullOrWhiteSpace(initialQueueId) ? DownloadManager.MainQueueId : initialQueueId;
        InitializeComponent();

        QueueList.ItemsSource = _queueRows;
        QueueFilesList.ItemsSource = _fileRows;

        foreach (var kind in CompletionActionInfo.All)
            CompletionCombo.Items.Add(new ComboBoxItem { Content = CompletionActionInfo.Label(kind), Tag = kind.ToString() });
        CompletionCombo.SelectedIndex = 0;

        _manager.Changed += ManagerChanged;
        Closed += (_, _) => { _closed = true; _manager.Changed -= ManagerChanged; };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };

        RefreshAll(loadEditorFields: true);
    }

    private void ManagerChanged()
    {
        if (_closed) return;
        if (Interlocked.Exchange(ref _refreshPending, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref _refreshPending, 0);
                if (!_closed) RefreshAll(loadEditorFields: false);
            }));
        }
    }

    private DownloadQueueSnapshot? SelectedSnapshot(IReadOnlyList<DownloadQueueSnapshot> all) =>
        all.FirstOrDefault(q => string.Equals(q.Id, _selectedQueueId, StringComparison.Ordinal))
        ?? all.FirstOrDefault();

    private void RefreshAll(bool loadEditorFields)
    {
        var allQueues = _manager.Queues;
        var jobsById = _manager.Jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);
        var active = SelectedSnapshot(allQueues);
        if (active is not null) _selectedQueueId = active.Id;

        _loadingSettings = true;
        try
        {
            _queueRows.Clear();
            foreach (var q in allQueues)
            {
                int waiting = q.JobIds.Count(id => jobsById.TryGetValue(id, out var j) && j.Status != "Completed");
                int total = q.JobIds.Count(id => jobsById.ContainsKey(id));
                string badge = total == 0 ? "0" : (waiting > 0 && waiting != total ? $"{waiting}/{total}" : total.ToString(CultureInfo.InvariantCulture));
                string sched = FormatScheduleSummary(q.Schedule);
                string summary = q.IsRunning
                    ? $"Running · {q.MaxConcurrentDownloads} at a time"
                    : (!string.IsNullOrEmpty(sched) ? sched : $"Stopped · {q.MaxConcurrentDownloads} at a time");
                _queueRows.Add(new QueueListRow(q.Id, q.Name, q.IsBuiltIn, q.IsRunning, q.Schedule.Kind != QueueScheduleKind.None, badge, summary));
            }

            QueueList.SelectedItem = _queueRows.FirstOrDefault(r => r.Id == _selectedQueueId);
        }
        finally
        {
            _loadingSettings = false;
        }

        RefreshSelectedDetails(active, jobsById, loadEditorFields);
    }

    private void RefreshSelectedDetails(DownloadQueueSnapshot? q, Dictionary<string, DownloadJob> jobsById, bool loadEditorFields)
    {
        var selectedFileId = (QueueFilesList.SelectedItem as QueueFileRow)?.Id;
        _fileRows.Clear();

        if (q is null)
        {
            StartQueueBtn.IsEnabled = StopQueueBtn.IsEnabled = RenameQueueBtn.IsEnabled = DeleteQueueBtn.IsEnabled = false;
            EmptyQueueHint.Visibility = Visibility.Visible;
            UpdateFileActionButtons();
            return;
        }

        int pos = 1;
        int activeCount = 0;
        int incompleteCount = 0;
        foreach (var id in q.JobIds)
        {
            if (!jobsById.TryGetValue(id, out var j)) continue;
            if (j.Status is "Downloading" or "Connecting") activeCount++;
            if (j.Status != "Completed") incompleteCount++;
            string size = j.TotalBytes > 0 ? DownloadRow.FormatBytes(j.TotalBytes) : "—";
            string status = j.Status == "Paused" && !q.IsRunning ? "Waiting in queue" : j.Status;
            _fileRows.Add(new QueueFileRow(pos++, j.Id, j.FileName, j.FilePath, size, status));
        }

        EmptyQueueHint.Visibility = _fileRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selectedFileId is not null)
            QueueFilesList.SelectedItem = _fileRows.FirstOrDefault(f => f.Id == selectedFileId);

        RenameQueueBtn.IsEnabled = !q.IsBuiltIn;
        DeleteQueueBtn.IsEnabled = !q.IsBuiltIn;
        StartQueueBtn.IsEnabled = !q.IsRunning && incompleteCount > 0;
        StopQueueBtn.IsEnabled = q.IsRunning || activeCount > 0;

        string schedNote = FormatScheduleSummary(q.Schedule);
        QueueStateSubtitle.Text = q.IsRunning
            ? $"{q.Name} — Running ({activeCount} active, limit {q.MaxConcurrentDownloads})"
            : $"{q.Name} — Stopped ({incompleteCount} waiting)" + (string.IsNullOrEmpty(schedNote) ? "" : $" · {schedNote}");

        if (loadEditorFields)
            LoadEditorFields(q);

        UpdateFileActionButtons();
    }

    private void LoadEditorFields(DownloadQueueSnapshot q)
    {
        _loadingSettings = true;
        try
        {
            ScheduleValidationError.Text = "";
            foreach (ComboBoxItem item in QueueConcurrencyCombo.Items)
            {
                if (int.TryParse(item.Tag as string, out int n) && n == q.MaxConcurrentDownloads)
                {
                    QueueConcurrencyCombo.SelectedItem = item;
                    break;
                }
            }
            if (QueueConcurrencyCombo.SelectedItem is null) QueueConcurrencyCombo.SelectedIndex = 0;

            var s = q.Schedule;
            StartAtCheck.IsChecked = s.Kind != QueueScheduleKind.None;
            OneTimeRadio.IsChecked = s.Kind != QueueScheduleKind.Weekly;
            WeeklyRadio.IsChecked = s.Kind == QueueScheduleKind.Weekly;

            var localDate = (s.OneTimeDateUtc ?? DateTimeOffset.Now).ToLocalTime();
            OneTimeDateBox.Text = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            StartTimeBox.Text = s.Kind == QueueScheduleKind.None && s.StartTime == TimeSpan.Zero
                ? DateTime.Now.AddHours(1).ToString("HH:mm", CultureInfo.InvariantCulture)
                : $"{(int)s.StartTime.TotalHours:00}:{s.StartTime.Minutes:00}";

            DaySun.IsChecked = (s.DaysMask & (1 << 0)) != 0;
            DayMon.IsChecked = (s.DaysMask & (1 << 1)) != 0;
            DayTue.IsChecked = (s.DaysMask & (1 << 2)) != 0;
            DayWed.IsChecked = (s.DaysMask & (1 << 3)) != 0;
            DayThu.IsChecked = (s.DaysMask & (1 << 4)) != 0;
            DayFri.IsChecked = (s.DaysMask & (1 << 5)) != 0;
            DaySat.IsChecked = (s.DaysMask & (1 << 6)) != 0;

            StopAtCheck.IsChecked = s.StopAtEnabled;
            StopTimeBox.Text = $"{(int)s.StopTime.TotalHours:00}:{s.StopTime.Minutes:00}";

            foreach (ComboBoxItem item in CompletionCombo.Items)
            {
                if (string.Equals(item.Tag as string, q.CompletionActionName, StringComparison.OrdinalIgnoreCase))
                {
                    CompletionCombo.SelectedItem = item;
                    break;
                }
            }
            if (CompletionCombo.SelectedItem is null) CompletionCombo.SelectedIndex = 0;
            ForceCompletionCheck.IsChecked = q.CompletionForce;
            UpdateScheduleControlStates();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void UpdateScheduleControlStates()
    {
        bool startOn = StartAtCheck.IsChecked == true;
        bool oneTime = OneTimeRadio.IsChecked == true;
        StartSchedulePanel.IsEnabled = startOn;
        OneTimeDatePanel.Visibility = oneTime ? Visibility.Visible : Visibility.Collapsed;
        DaysPanel.Visibility = oneTime ? Visibility.Collapsed : Visibility.Visible;
        StopTimeBox.IsEnabled = StopAtCheck.IsChecked == true;
    }

    private void ScheduleToggled(object sender, RoutedEventArgs e)
    {
        if (!_loadingSettings) UpdateScheduleControlStates();
    }

    private static string FormatScheduleSummary(DownloadQueueSchedule s)
    {
        if (s.Kind == QueueScheduleKind.OneTime && s.OneTimeDateUtc is { } dt)
            return $"At {dt.ToLocalTime():MM-dd HH:mm}";
        if (s.Kind == QueueScheduleKind.Weekly)
            return $"Daily at {(int)s.StartTime.TotalHours:00}:{s.StartTime.Minutes:00}";
        return "";
    }

    private void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || QueueList.SelectedItem is not QueueListRow row) return;
        _selectedQueueId = row.Id;
        RefreshAll(loadEditorFields: true);
    }

    private void QueueFilesList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFileActionButtons();

    private void UpdateFileActionButtons()
    {
        int idx = QueueFilesList.SelectedIndex;
        int count = _fileRows.Count;
        bool hasSel = idx >= 0;
        MoveUpBtn.IsEnabled = hasSel && idx > 0;
        MoveTopBtn.IsEnabled = hasSel && idx > 0;
        MoveDownBtn.IsEnabled = hasSel && idx < count - 1;
        MoveBottomBtn.IsEnabled = hasSel && idx < count - 1;
        RemoveFromQueueBtn.IsEnabled = hasSel;
    }

    private void NewQueue_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new TextPromptWindow(
            "New download queue",
            "Enter a name for the new queue:",
            "",
            val => string.IsNullOrWhiteSpace(val) ? "Queue name cannot be empty." : val.Trim().Length > 60 ? "Queue name is too long." : null)
        { Owner = this };

        if (prompt.ShowDialog() != true) return;
        try
        {
            var created = _manager.CreateQueue(prompt.Value.Trim(), 1);
            _selectedQueueId = created.Id;
            StatusBanner.Text = $"Created queue \"{created.Name}\".";
            RefreshAll(loadEditorFields: true);
        }
        catch (Exception ex) { StatusBanner.Text = ex.Message; }
    }

    private void RenameQueue_Click(object sender, RoutedEventArgs e)
    {
        var q = SelectedSnapshot(_manager.Queues);
        if (q is null || q.IsBuiltIn) return;
        var prompt = new TextPromptWindow(
            "Rename queue",
            $"Enter a new name for \"{q.Name}\":",
            q.Name,
            val => string.IsNullOrWhiteSpace(val) ? "Queue name cannot be empty." : null)
        { Owner = this };

        if (prompt.ShowDialog() != true) return;
        try
        {
            _manager.RenameQueue(q.Id, prompt.Value.Trim());
            StatusBanner.Text = $"Renamed queue to \"{prompt.Value.Trim()}\".";
            RefreshAll(loadEditorFields: true);
        }
        catch (Exception ex) { StatusBanner.Text = ex.Message; }
    }

    private void DeleteQueue_Click(object sender, RoutedEventArgs e)
    {
        var q = SelectedSnapshot(_manager.Queues);
        if (q is null || q.IsBuiltIn) return;
        if (MessageBox.Show(this, $"Delete \"{q.Name}\"? Items in this queue stay in All downloads.", "Delete queue", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        try
        {
            _manager.DeleteQueue(q.Id);
            _selectedQueueId = DownloadManager.MainQueueId;
            StatusBanner.Text = $"Deleted \"{q.Name}\".";
            RefreshAll(loadEditorFields: true);
        }
        catch (Exception ex) { StatusBanner.Text = ex.Message; }
    }

    private void StartQueue_Click(object sender, RoutedEventArgs e)
    {
        var q = SelectedSnapshot(_manager.Queues);
        if (q is null) return;
        int n = _manager.StartQueue(q.Id);
        StatusBanner.Text = n > 0 ? $"Started \"{q.Name}\" ({q.MaxConcurrentDownloads} at a time)." : $"No waiting files in \"{q.Name}\".";
        RefreshAll(loadEditorFields: false);
    }

    private void StopQueue_Click(object sender, RoutedEventArgs e)
    {
        var q = SelectedSnapshot(_manager.Queues);
        if (q is null) return;
        int n = _manager.StopQueue(q.Id);
        StatusBanner.Text = n > 0 ? $"Stopped \"{q.Name}\" ({n} paused)." : $"Stopped \"{q.Name}\".";
        RefreshAll(loadEditorFields: false);
    }

    private void MoveSelectedFile(int delta)
    {
        if (QueueFilesList.SelectedItem is not QueueFileRow file) return;
        if (_manager.MoveJobInQueue(_selectedQueueId, file.Id, delta))
        {
            RefreshAll(loadEditorFields: false);
            QueueFilesList.SelectedItem = _fileRows.FirstOrDefault(f => f.Id == file.Id);
        }
    }

    private void MoveSelectedFileTo(int index)
    {
        if (QueueFilesList.SelectedItem is not QueueFileRow file) return;
        if (_manager.MoveJobInQueueTo(_selectedQueueId, file.Id, index))
        {
            RefreshAll(loadEditorFields: false);
            QueueFilesList.SelectedItem = _fileRows.FirstOrDefault(f => f.Id == file.Id);
        }
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelectedFile(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelectedFile(1);
    private void MoveTop_Click(object sender, RoutedEventArgs e) => MoveSelectedFileTo(0);
    private void MoveBottom_Click(object sender, RoutedEventArgs e) => MoveSelectedFileTo(_fileRows.Count - 1);

    private void RemoveFromQueue_Click(object sender, RoutedEventArgs e)
    {
        if (QueueFilesList.SelectedItem is not QueueFileRow file) return;
        _manager.AssignToQueue(file.Id, null);
        StatusBanner.Text = $"Removed \"{file.FileName}\" from queue.";
        RefreshAll(loadEditorFields: false);
    }

    private void ApplySettings_Click(object sender, RoutedEventArgs e)
    {
        var q = SelectedSnapshot(_manager.Queues);
        if (q is null) return;

        try
        {
            ScheduleValidationError.Text = "";
            int conc = QueueConcurrencyCombo.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag as string, out int c) ? c : 1;

            TimeSpan startTime = TimeSpan.Zero;
            DateTimeOffset? oneTimeUtc = null;
            QueueScheduleKind kind = QueueScheduleKind.None;
            int daysMask = 0x7F;

            if (StartAtCheck.IsChecked == true)
            {
                if (!TimeSpan.TryParseExact(StartTimeBox.Text.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out startTime)
                    && !TimeSpan.TryParseExact(StartTimeBox.Text.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out startTime))
                {
                    throw new FormatException("Start time must be in 24-hour HH:mm format (e.g. 02:30).");
                }
                if (startTime < TimeSpan.Zero || startTime >= TimeSpan.FromDays(1))
                    throw new FormatException("Start time must be between 00:00 and 23:59.");

                if (OneTimeRadio.IsChecked == true)
                {
                    if (!DateTime.TryParseExact(OneTimeDateBox.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        throw new FormatException("Date must be yyyy-MM-dd (e.g. " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ").");
                    var local = DateTime.SpecifyKind(date.Date + startTime, DateTimeKind.Local);
                    oneTimeUtc = new DateTimeOffset(local).ToUniversalTime();
                    kind = QueueScheduleKind.OneTime;
                }
                else
                {
                    daysMask =
                        (DaySun.IsChecked == true ? (1 << 0) : 0) |
                        (DayMon.IsChecked == true ? (1 << 1) : 0) |
                        (DayTue.IsChecked == true ? (1 << 2) : 0) |
                        (DayWed.IsChecked == true ? (1 << 3) : 0) |
                        (DayThu.IsChecked == true ? (1 << 4) : 0) |
                        (DayFri.IsChecked == true ? (1 << 5) : 0) |
                        (DaySat.IsChecked == true ? (1 << 6) : 0);
                    if (daysMask == 0) throw new FormatException("Choose at least one day of the week.");
                    kind = QueueScheduleKind.Weekly;
                }
            }

            TimeSpan stopTime = TimeSpan.Zero;
            bool stopEnabled = StopAtCheck.IsChecked == true;
            if (stopEnabled)
            {
                if (!TimeSpan.TryParseExact(StopTimeBox.Text.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out stopTime)
                    && !TimeSpan.TryParseExact(StopTimeBox.Text.Trim(), @"h\:mm", CultureInfo.InvariantCulture, out stopTime))
                {
                    throw new FormatException("Stop time must be in 24-hour HH:mm format (e.g. 07:00).");
                }
                if (stopTime < TimeSpan.Zero || stopTime >= TimeSpan.FromDays(1))
                    throw new FormatException("Stop time must be between 00:00 and 23:59.");
            }

            string actionName = (CompletionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "None";
            bool force = ForceCompletionCheck.IsChecked == true;

            _manager.ConfigureQueue(q.Id, new DownloadQueueSettings(
                q.Name,
                conc,
                new DownloadQueueSchedule(kind, startTime, oneTimeUtc, daysMask, stopEnabled, stopTime),
                actionName,
                force));

            StatusBanner.Text = $"Saved settings for \"{q.Name}\".";
            RefreshAll(loadEditorFields: false);
        }
        catch (Exception ex)
        {
            ScheduleValidationError.Text = ex.Message;
            QueueTabs.SelectedItem = TabSchedule;
        }
    }
}
