using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace GptQuota;

public partial class ImportConfigurationWindow : Window
{
    private readonly ImportAccountRow[] mappings;
    private readonly AccountRow[] tracked;
    private readonly DispatcherTimer discovery = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private LocalProfileChoice[] choices = [];
    private bool reading;
    private bool closed;
    private bool updating;

    internal ImportConfigurationWindow(AccountConfigEntry[] accounts, AccountRow[] tracked)
    {
        InitializeComponent();
        this.tracked = tracked;
        mappings = accounts.Select(account => new ImportAccountRow(account)).ToArray();
        foreach (var row in mappings) row.PropertyChanged += (_, _) => { if (!updating) UpdateSummary(); };
        MappingList.ItemsSource = mappings;
        ContentRendered += async (_, _) => await Discover();
        discovery.Tick += async (_, _) => await Discover();
        discovery.Start();
    }

    internal AccountConfigBinding[] Bindings { get; private set; } = [];

    private async Task Discover()
    {
        if (reading || closed) return;
        reading = true;
        try
        {
            var profiles = await Task.Run(ChromeProfiles.Read);
            if (closed) return;
            var known = tracked.ToDictionary(row => row.Profile.Directory, row =>
                row.Record.Reading?.State is UsageState.Ready or UsageState.NoLimits ? row.AccountName : null,
                StringComparer.Ordinal);
            LocalProfileChoice[] next = [new(null, null), .. profiles.Select(profile =>
                new LocalProfileChoice(profile, known.GetValueOrDefault(profile.Directory)))];
            if (!next.SequenceEqual(choices))
            {
                updating = true;
                try
                {
                    choices = next;
                    foreach (var row in mappings) row.UpdateChoices(next);
                    var used = mappings.Where(row => row.Selection is not null).Select(row => row.SelectedDirectory)
                        .ToHashSet(StringComparer.Ordinal);
                    var unmatched = mappings.Where(row => row.Selection is null && !row.UserSelected).ToArray();
                    var suggested = AccountConfiguration.Suggest(unmatched.Select(row => row.Account).ToArray(),
                        next.Where(choice => !used.Contains(choice.Directory)));
                    for (int i = 0; i < unmatched.Length; i++) unmatched[i].Suggest(suggested[i]);
                }
                finally { updating = false; }
            }
            UpdateSummary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            if (!closed) SummaryText.Text = "暂时无法读取 Chrome 资料，正在重试。";
        }
        finally { reading = false; }
    }

    private void UpdateSummary()
    {
        var selected = mappings.Where(row => row.Selection is not null).ToArray();
        bool unique = selected.Select(row => row.SelectedDirectory).Distinct(StringComparer.Ordinal).Count() == selected.Length;
        ImportButton.IsEnabled = selected.Length > 0 && unique;
        ImportButton.Content = selected.Length == 0 ? "导入所选" : $"导入 {selected.Length} 个";
        SummaryText.Text = !unique ? "每个原账号请选择不同的本机 Chrome 资料。" : selected.Length == mappings.Length
            ? $"已匹配 {selected.Length} 个账号，请核对对应关系后导入。"
            : $"已匹配 {selected.Length}/{mappings.Length}，可继续新建资料，或先导入已选项。";
    }

    private void OpenChrome(object sender, RoutedEventArgs e)
    {
        try { ChromeBrowser.OpenChromeForAdding(choices.FirstOrDefault(choice => choice.Profile is not null)?.Profile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            SummaryText.Text = ex.Message;
        }
    }

    private async void ImportSelected(object sender, RoutedEventArgs e)
    {
        var selected = mappings.Where(row => row.Selection?.Profile is not null)
            .Select(row => new AccountConfigBinding(row.Account, row.Selection!.Profile!)).ToArray();
        if (selected.Length == 0 || selected.Select(binding => binding.Profile.Directory)
                .Distinct(StringComparer.Ordinal).Count() != selected.Length) return;
        if (selected.Any(binding => !ChromeProfiles.Exists(binding.Profile.Directory)))
        {
            await Discover();
            SummaryText.Text = "有 Chrome 资料已不存在，请重新选择。";
            return;
        }
        Bindings = selected;
        DialogResult = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        discovery.Stop();
        base.OnClosed(e);
    }
}

internal sealed class ImportAccountRow(AccountConfigEntry account) : INotifyPropertyChanged
{
    private string selectedDirectory = "";
    private bool updating;

    public AccountConfigEntry Account { get; } = account;
    public string Title => Account.ChatGptName ?? Account.ChromeName;
    public string Source => Account.ChatGptName is null ? "原 Chrome 资料" : $"原 Chrome · {Account.ChromeName}";
    public LocalProfileChoice[] Choices { get; private set; } = [];
    public bool UserSelected { get; private set; }
    public string SelectedDirectory
    {
        get => selectedDirectory;
        set
        {
            if (updating || value == selectedDirectory) return;
            selectedDirectory = value ?? "";
            UserSelected = true;
            Changed();
        }
    }
    public LocalProfileChoice? Selection => Choices.FirstOrDefault(choice => choice.Profile is not null &&
        choice.Directory == selectedDirectory);
    public string SelectedCaption => Selection?.Caption ?? "请选择本机资料";
    public string SelectionHint => Selection is not { } selected ? "可新建同名 Chrome 资料"
        : selected.AccountName is not string name ? "导入后检查本机登录状态"
        : Account.ChatGptName is not null && !AccountConfiguration.SameName(name, Account.ChatGptName)
            ? $"上次读取 · {name}（需核对）" : $"上次读取 · {name}";

    public void UpdateChoices(LocalProfileChoice[] choices)
    {
        updating = true;
        try
        {
            Choices = choices;
            if (selectedDirectory.Length > 0 && Choices.All(choice => choice.Directory != selectedDirectory))
            {
                selectedDirectory = "";
                UserSelected = false;
            }
            Changed();
        }
        finally { updating = false; }
    }

    public void Suggest(string? directory)
    {
        if (UserSelected || selectedDirectory.Length != 0 || directory is null) return;
        selectedDirectory = directory;
        updating = true;
        try { Changed(); }
        finally { updating = false; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
