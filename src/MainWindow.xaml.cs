using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GptQuota;

public partial class MainWindow : Window
{
    private static readonly TimeSpan DeferredRefreshInterval = TimeSpan.FromSeconds(30);
    private const string IdleText = "F5 立即刷新";

    private readonly ObservableCollection<AccountRow> rows = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim refreshSlot = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> visibleChecks = new(StringComparer.Ordinal);
    private readonly DispatcherTimer autoRefresh = new(DispatcherPriority.Background);
    private readonly DispatcherTimer timelineClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
    private int refreshMinutes = RefreshSettings.DefaultMinutes;
    private bool loaded;
    private bool modalOpen;
    private bool closing;
    private TimeSpan RefreshInterval => TimeSpan.FromMinutes(refreshMinutes);

    public MainWindow()
    {
        InitializeComponent();
        UpdateRefreshIntervalText();
        AccountList.ItemsSource = rows;
        autoRefresh.Tick += AutoRefreshDue;
        timelineClock.Tick += (_, _) => UpdateTimelines();
        IsVisibleChanged += (_, _) => UpdateTimelineClock();
        StateChanged += (_, _) => UpdateTimelineClock();
    }

    internal async void LoadDashboard()
    {
        try
        {
            refreshMinutes = await Task.Run(RefreshSettings.Load);
            if (lifetime.IsCancellationRequested) return;
            UpdateRefreshIntervalText();
            var saved = await Task.Run(UsageStore.Load);
            var current = await Task.Run(ChromeProfiles.Read);
            if (lifetime.IsCancellationRequested) return;

            if (saved is null)
            {
                foreach (var profile in current) rows.Add(new(new(profile)));
                Save();
            }
            else
            {
                var byDirectory = current.ToDictionary(item => item.Directory, StringComparer.Ordinal);
                foreach (var entry in saved)
                    if (byDirectory.TryGetValue(entry.Profile.Directory, out var profile))
                        rows.Add(new(entry with { Profile = profile }));
            }

            loaded = true;
            UpdateChromeCount();
            UpdateTimelines();
            FooterText.Text = rows.Count > 0 ? IdleText : "通过“添加账号”选择 Chrome 资料";
            ScheduleAutoRefresh(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            loaded = true;
            UpdateChromeCount();
            UpdateAdvice(DateTimeOffset.Now);
            EmptyText.Text = "暂时无法读取资料。可从“添加账号”重新发现 Chrome 资料。";
            FooterText.Text = "读取本地资料时出现问题";
        }
    }

    private async void AutoRefreshDue(object? sender, EventArgs e)
    {
        if (lifetime.IsCancellationRequested) return;
        if (modalOpen || visibleChecks.Count > 0 || refreshSlot.CurrentCount == 0 ||
            rows.Any(row => row.IsBusy) || CodexLoginSession.CallbackInUse())
        {
            autoRefresh.Interval = DeferredRefreshInterval;
            return;
        }

        autoRefresh.Interval = RefreshInterval;
        await RefreshAsync(rows.ToArray());
    }

    private void ScheduleAutoRefresh(TimeSpan delay)
    {
        if (lifetime.IsCancellationRequested) return;
        autoRefresh.Stop();
        autoRefresh.Interval = delay;
        autoRefresh.Start();
    }

    private void UpdateRefreshIntervalText() =>
        RefreshIntervalButton.Content = $"刷新间隔 · {refreshMinutes} 分钟";

    private void ChangeRefreshInterval(object sender, RoutedEventArgs e)
    {
        var dialog = new RefreshIntervalWindow(refreshMinutes) { Owner = this };
        if (ShowModal(dialog) != true) return;

        refreshMinutes = dialog.Minutes;
        UpdateRefreshIntervalText();
        ScheduleAutoRefresh(RefreshInterval);
        UpdateAdvice(DateTimeOffset.Now);
        if (!rows.Any(row => row.IsBusy)) FooterText.Text = $"已保存刷新间隔 · {IdleText}";
    }

    private void UpdateChromeCount()
    {
        AccountCount.Text = $"{rows.Count} 个资料";
        EmptyText.Text = "点击“添加账号”开始";
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddButton.IsEnabled = loaded;
        ExportButton.IsEnabled = loaded && rows.Count > 0;
        ImportButton.IsEnabled = loaded;
        RefreshIntervalButton.IsEnabled = loaded;
        RefreshButton.IsEnabled = loaded && rows.Any(row => row.CanRefresh);
        AdvicePanel.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateTimelineClock()
    {
        if (IsVisible && WindowState != WindowState.Minimized && !closing)
        {
            UpdateTimelines();
            timelineClock.Start();
        }
        else timelineClock.Stop();
    }

    private void UpdateTimelines()
    {
        var now = DateTimeOffset.Now;
        foreach (var row in rows) row.UpdateTime(now);
        UpdateAdvice(now);
    }

    private void UpdateAdvice(DateTimeOffset now)
    {
        if (rows.Count == 0) return;
        var ranked = SwitchAdvice.Rank(rows, now, RefreshInterval + RefreshInterval);
        string conditions = $"周额度至少 {SwitchAdvice.MinimumWeekly:0}%，且网页显示 5 小时额度为 100% 并已重置或待使用。";
        if (ranked.Length == 0)
        {
            AdviceText.Text = "暂无符合切换条件的账号";
            AdvicePanel.ToolTip = conditions;
            return;
        }

        var best = ranked[0];
        string alternatives = ranked.Length > 1 ? $"  ·  另有 {ranked.Length - 1} 个符合" : "";
        AdviceText.Text = $"优先切换到 {best.Label}  ·  周剩 {QuotaCell.FormatPercent(best.Weekly)}  ·  5 小时额度已满{alternatives}";
        var details = ranked.Select(candidate => $"{candidate.Label}  ·  周剩 {QuotaCell.FormatPercent(candidate.Weekly)}");
        AdvicePanel.ToolTip = string.Join(Environment.NewLine, details.Prepend(conditions));
    }

    private void ApplyReading(AccountRow row, UsageReading reading)
    {
        row.Apply(reading);
        UpdateAdvice(DateTimeOffset.Now);
    }

    private async void AddProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new AddProfileWindow(rows.Select(row => row.Profile).ToArray()) { Owner = this };
        if (ShowModal(dialog) != true || dialog.Selected is not ChromeProfile profile ||
            rows.Any(row => row.Profile.Directory == profile.Directory)) return;

        var row = new AccountRow(new(profile));
        rows.Add(row);
        UpdateChromeCount();
        UpdateAdvice(DateTimeOffset.Now);
        Save();
        if (!autoRefresh.IsEnabled) ScheduleAutoRefresh(RefreshInterval);
        await RefreshAsync([row]);
    }

    private void ExportConfiguration(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = "GPT额度-账号配置.gptquota.json",
            DefaultExt = ".gptquota.json",
            Filter = "GPT 额度账号配置 (*.gptquota.json)|*.gptquota.json|JSON 文件 (*.json)|*.json",
            AddExtension = true
        };
        modalOpen = true;
        try
        {
            if (dialog.ShowDialog(this) != true) return;
            AccountConfiguration.Export(dialog.FileName, rows.Select(row => row.Record));
            FooterText.Text = $"已导出 {rows.Count} 个账号配置 · {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, $"无法保存账号配置。\n{ex.Message}", "导出配置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { modalOpen = false; }
    }

    private async void ImportConfiguration(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog
        {
            Filter = "GPT 额度账号配置 (*.gptquota.json)|*.gptquota.json|JSON 文件 (*.json)|*.json",
            CheckFileExists = true
        };
        AccountConfigBinding[] bindings;
        modalOpen = true;
        try
        {
            if (file.ShowDialog(this) != true) return;
            var accounts = AccountConfiguration.Import(file.FileName);
            var dialog = new ImportConfigurationWindow(accounts, rows.ToArray()) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            bindings = dialog.Bindings;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, "请选择由 GPT 额度导出的账号配置文件。", "导入配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally { modalOpen = false; }

        var imported = new List<AccountRow>();
        foreach (var binding in bindings)
        {
            if (!ChromeProfiles.Exists(binding.Profile.Directory)) continue;
            var row = rows.FirstOrDefault(item => item.Profile.Directory == binding.Profile.Directory);
            if (row is null)
            {
                row = new AccountRow(new(binding.Profile, ExpectedAccountName: binding.Account.ChatGptName));
                rows.Add(row);
            }
            else row.BindConfiguration(binding.Profile, binding.Account.ChatGptName);
            imported.Add(row);
        }
        for (int i = 0; i < imported.Count; i++) rows.Move(rows.IndexOf(imported[i]), i);
        UpdateChromeCount();
        UpdateAdvice(DateTimeOffset.Now);
        Save();
        if (!autoRefresh.IsEnabled) ScheduleAutoRefresh(RefreshInterval);
        FooterText.Text = $"已导入 {imported.Count} 个账号，检查本机登录状态";
        await RefreshAsync(imported.ToArray());
    }

    private void AdoptAccountName(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountRow { CanAdoptAccountName: true } row }) return;
        row.BindConfiguration(row.Profile, row.AccountName);
        UpdateAdvice(DateTimeOffset.Now);
        Save();
    }

    private async void RefreshAll(object sender, RoutedEventArgs e)
    {
        await RefreshAsync(rows.ToArray());
    }

    private async void RefreshAccount(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AccountRow row }) await RefreshAsync([row]);
    }

    private void SwitchCodex(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountRow row }) return;
        var dialog = new CodexSwitchWindow(row.Profile, row.Label, refreshSlot, lifetime.Token) { Owner = this };
        ShowModal(dialog);
    }

    private bool? ShowModal(Window dialog)
    {
        modalOpen = true;
        try { return dialog.ShowDialog(); }
        finally { modalOpen = false; }
    }

    private async Task RefreshAsync(AccountRow[] input)
    {
        var selected = input.Where(row => !row.IsBusy).ToArray();
        if (selected.Length == 0 || lifetime.IsCancellationRequested) return;
        foreach (var row in selected) row.SetBusy(true);
        UpdateChromeCount();
        FooterText.Text = selected.Length == 1 ? $"正在检查 {selected[0].Label}" : $"正在检查 {selected.Length} 个账号";

        foreach (var row in selected)
        {
            try
            {
                await refreshSlot.WaitAsync(lifetime.Token);
                try
                {
                    var reading = await ChromeBrowser.CheckAsync(row.Profile, lifetime.Token,
                                                                  retryAccountName: row.AccountName is null);
                    ApplyReading(row, reading);
                }
                finally { refreshSlot.Release(); }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                ApplyReading(row, UsageReading.Now(UsageState.Unavailable, ex.Message));
            }
            finally
            {
                row.SetBusy(false);
                UpdateChromeCount();
            }
            if (lifetime.IsCancellationRequested) return;
            Save();
        }
        if (!rows.Any(row => row.IsBusy)) FooterText.Text = $"检查完成 · {DateTime.Now:HH:mm}  /  {IdleText}";
    }

    private async void OpenAccount(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountRow row }) return;
        string directory = row.Profile.Directory;
        if (visibleChecks.TryGetValue(directory, out var previous)) previous.Cancel();
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        watch.CancelAfter(TimeSpan.FromMinutes(12));
        visibleChecks[directory] = watch;
        bool waitingForLogin = row.Record.Reading?.State is UsageState.SignedOut or UsageState.Unavailable or null;
        try
        {
            var window = await ChromeBrowser.OpenForUserAsync(row.Profile, watch.Token);
            FooterText.Text = row.Record.Reading?.State == UsageState.SignedOut
                ? $"在 Chrome 中登录 {row.Label}，额度将在登录后更新" : $"已打开 {row.Label}";
            bool sawLogin = false;
            int signedOutChecks = 0;
            int returnedToChatGpt = 0;
            while (!watch.IsCancellationRequested)
            {
                var page = await ChromeBrowser.ReadOpenWindowAsync(window, watch.Token);
                if (page is null)
                {
                    if (waitingForLogin || sawLogin) await RefreshAsync([row]);
                    break;
                }
                sawLogin |= page.SignedOut;
                signedOutChecks = page.SignedOut ? signedOutChecks + 1 : 0;
                if (signedOutChecks >= 2 && !row.IsBusy && row.Record.Reading?.State != UsageState.SignedOut)
                {
                    ApplyReading(row, UsageReading.Now(UsageState.SignedOut, "打开此资料的 ChatGPT 后完成登录。"));
                    Save();
                }
                if (page.HasAllowance && !row.IsBusy)
                {
                    ApplyReading(row, new(UsageState.Ready, DateTimeOffset.Now, page.FiveHour, page.Weekly,
                                          AccountName: page.AccountName));
                    Save();
                    FooterText.Text = $"已更新 {row.Label}";
                    break;
                }
                returnedToChatGpt = sawLogin && page.ChatGptVisible && !page.SignedOut &&
                                     !page.Challenge && !page.OnUsagePage ? returnedToChatGpt + 1 : 0;
                if (!row.IsBusy && (returnedToChatGpt >= 2 ||
                    page.SignedIn && !page.OnUsagePage && (waitingForLogin || sawLogin)))
                {
                    await RefreshAsync([row]);
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), watch.Token);
            }
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            FooterText.Text = ex.Message;
        }
        finally
        {
            if (visibleChecks.TryGetValue(directory, out var check) && ReferenceEquals(check, watch))
                visibleChecks.Remove(directory);
        }
    }

    private void Save()
    {
        try { UsageStore.Save(rows.Select(row => row.Record).ToArray()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FooterText.Text = "本次结果已显示，暂时无法保存到本地。";
        }
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void ToggleMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.F5 && loaded)
        {
            e.Handled = true;
            await RefreshAsync(rows.ToArray());
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closing) return;
        e.Cancel = true;
        Hide();
    }

    internal void StopRefreshing()
    {
        closing = true;
        autoRefresh.Stop();
        timelineClock.Stop();
        lifetime.Cancel();
    }

    internal async Task PrepareToExitAsync()
    {
        StopRefreshing();
        if (await refreshSlot.WaitAsync(ChromeBrowser.QueryShutdownTimeout)) refreshSlot.Release();
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRefreshing();
        base.OnClosed(e);
    }
}
