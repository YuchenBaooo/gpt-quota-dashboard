using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GptQuota;

internal sealed record ChromeProfile(string Directory, string Name)
{
    public string Label => Name.StartsWith("GPT ", StringComparison.Ordinal) ? Name[4..] : Name;
}

internal static partial class ChromeProfiles
{
    private static readonly string DataPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data");

    public static bool Exists(string directory) =>
        IsProfileDirectory().IsMatch(directory) && File.Exists(Path.Combine(DataPath, directory, "Preferences"));

    public static IReadOnlyList<ChromeProfile> Read()
    {
        string file = Path.Combine(DataPath, "Local State");
        if (!File.Exists(file)) return [];

        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var json = JsonDocument.Parse(input);
        if (!json.RootElement.TryGetProperty("profile", out var profiles) ||
            !profiles.TryGetProperty("info_cache", out var metadata)) return [];

        return metadata.EnumerateObject()
            .Where(item => Exists(item.Name) && item.Value.ValueKind == JsonValueKind.Object &&
                           !Flag(item.Value, "is_ephemeral") && !Flag(item.Value, "is_omitted"))
            .Select(item => new ChromeProfile(item.Name,
                item.Value.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString()! : item.Name))
            .OrderBy(item => item.Directory == "Default" ? 0 : 1)
            .ThenBy(item => item.Directory.Length)
            .ThenBy(item => item.Directory, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool Flag(JsonElement value, string key) =>
        value.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;

    public static string FindExecutable()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                                      Environment.SpecialFolder.LocalApplicationData })
        {
            string candidate = Path.Combine(Environment.GetFolderPath(folder), "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(candidate)) return candidate;
        }

        const string appPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(appPath);
            if (key?.GetValue(null) is string candidate && File.Exists(candidate)) return candidate;
        }
        throw new IOException("未找到 Google Chrome。");
    }

    [GeneratedRegex(@"^(?:Default|Profile [0-9]+)$")]
    private static partial Regex IsProfileDirectory();
}

internal enum UsageState { Ready, SignedOut, NoLimits, Challenge, Unavailable }

internal sealed record Allowance(decimal Remaining, string? Reset);

internal sealed record UsageReading(UsageState State, DateTimeOffset CheckedAt,
    Allowance? FiveHour = null, Allowance? Weekly = null, string? Detail = null, string? AccountName = null)
{
    private static readonly string[] LoadingNames =
        ["Loading profile", "Loading user profile", "Loading", "正在加载个人资料", "正在加载个人档案",
         "正在載入個人資料", "正在載入個人檔案", "正在加载", "正在載入", "加载中", "載入中"];

    public static UsageReading Now(UsageState state, string? detail = null) =>
        new(state, DateTimeOffset.Now, Detail: detail);

    public static string? NormalizeAccountName(string? value)
    {
        value = value?.Trim();
        if (value is not { Length: > 0 and <= 160 }) return null;
        string label = value.TrimEnd('.', '…', '。').TrimEnd();
        return label.Length == 0 || LoadingNames.Contains(label, StringComparer.OrdinalIgnoreCase) ? null : value;
    }

    public UsageReading CleanAccountName() => this with { AccountName = NormalizeAccountName(AccountName) };
}

internal sealed record TrackedProfile(ChromeProfile Profile, UsageReading? Reading = null, UsageReading? LastGood = null,
                                      string? ExpectedAccountName = null);

internal static class UsageStore
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GptQuota");

    private static string StateFile => Path.Combine(Root, "accounts.json");

    public static TrackedProfile[]? Load() =>
        File.Exists(StateFile) ? JsonSerializer.Deserialize<TrackedProfile[]>(File.ReadAllBytes(StateFile)) : null;

    public static void Save(TrackedProfile[] profiles)
    {
        Directory.CreateDirectory(Root);
        string temp = Path.Combine(Root, "accounts.tmp");
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(profiles));
        File.Move(temp, StateFile, overwrite: true);
    }
}

internal sealed class QuotaCell : INotifyPropertyChanged
{
    private readonly ResetDeadline? deadline;
    private readonly TimeSpan period;
    private readonly bool waitingForUse;

    public QuotaCell(Allowance? allowance, DateTimeOffset? checkedAt, TimeSpan period, bool muted,
                     string missing, DateTimeOffset now, bool linkedWindowRunning = false)
    {
        this.period = period;
        IsMuted = muted;
        ValueText = allowance is null ? "—" : FormatPercent(allowance.Remaining);
        BarValue = (double)(allowance?.Remaining ?? 0);

        string? label = allowance?.Reset;
        ResetDeadline? reported = !string.IsNullOrWhiteSpace(label) && checkedAt is DateTimeOffset time
            ? UsageText.ReadDeadline(label, time, period) : null;
        // At full quota the site can show an entire relative window before any use.
        bool idleHint = !linkedWindowRunning && reported is { IsRelative: true, At: var resetAt } &&
                        resetAt - checkedAt == period;
        bool waitingLabel = UsageText.IsWaitingForUse(label) ||
                            !linkedWindowRunning && string.IsNullOrWhiteSpace(label);
        waitingForUse = allowance is { Remaining: 100 } && (idleHint || reported is null && waitingLabel);

        if (waitingForUse)
        {
            HasTimeline = true;
            TimeProgress = 1;
            TimeStatus = "使用后开始计时";
            ResetText = "";
            return;
        }

        deadline = reported;
        HasTimeline = deadline is not null;
        ResetText = deadline is ResetDeadline reset ? $"重置 · {reset.Display}"
            : !string.IsNullOrWhiteSpace(label) ? $"重置 · {UsageText.DisplayResetLabel(label)}"
            : allowance is null ? missing : "重置时间未显示";
        UpdateTime(now);
    }

    public static string FormatPercent(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";

    public string ValueText { get; }
    public double BarValue { get; }
    public string ResetText { get; }
    public bool IsMuted { get; }
    public bool HasTimeline { get; }
    public double TimeProgress { get; private set; }
    public string TimeStatus { get; private set; } = "";

    public bool IsRunningAt(DateTimeOffset time) => deadline?.At > time;
    public bool IsResetAt(DateTimeOffset time) => waitingForUse || deadline?.At <= time;

    public void UpdateTime(DateTimeOffset now)
    {
        if (deadline is not ResetDeadline reset) return;
        TimeSpan remaining = reset.At - now;
        double left = Math.Clamp(remaining.TotalSeconds / period.TotalSeconds, 0, 1);
        double progress = left == 0 ? 1 : Math.Min(0.98, 1 - left);
        string text = left == 0 ? "已到重置时间" : $"剩余 {FormatRemaining(remaining)}";
        if (TimeProgress == progress && TimeStatus == text) return;
        TimeProgress = progress;
        TimeStatus = text;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeProgress)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeStatus)));
    }

    private string FormatRemaining(TimeSpan remaining)
    {
        double hours = remaining.TotalHours;
        if (period.Days > 0)
            return hours < 1 ? "0d <1h" : $"{remaining.Days}d {remaining.Hours}h";

        return hours < 0.1 ? "<0.1h" : hours.ToString("0.#", CultureInfo.InvariantCulture) + "h";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class AccountRow : INotifyPropertyChanged
{
    private static readonly TimeSpan FiveHourPeriod = TimeSpan.FromHours(5);
    private static readonly TimeSpan WeeklyPeriod = TimeSpan.FromDays(7);

    public AccountRow(TrackedProfile record)
    {
        Record = record with {
            Reading = record.Reading?.CleanAccountName(),
            LastGood = record.LastGood?.CleanAccountName(),
            ExpectedAccountName = UsageReading.NormalizeAccountName(record.ExpectedAccountName)
        };
        (FiveHour, Weekly) = BuildCells();
    }

    public TrackedProfile Record { get; private set; }
    public ChromeProfile Profile => Record.Profile;
    public string? AccountName => Record.Reading?.AccountName;
    public string? ExpectedAccountName => Record.ExpectedAccountName;
    public string Label => AccountName ?? ExpectedAccountName ?? Profile.Label;
    public bool NeedsAccountCheck => ExpectedAccountName is not null &&
                                    !AccountConfiguration.SameName(AccountName, ExpectedAccountName);
    public bool CanAdoptAccountName => !IsBusy && NeedsAccountCheck && AccountName is not null &&
                                     Record.Reading?.State is UsageState.Ready or UsageState.NoLimits;
    public string LabelHelp => ExpectedAccountName is string expected && NeedsAccountCheck
        ? $"{Label}\nChrome 资料 · {Profile.Label}\n迁移配置 · {expected}"
        : $"{Label}\nChrome 资料 · {Profile.Label}";
    public bool IsBusy { get; private set; }
    public bool CanRefresh => !IsBusy;
    public string OpenText => Record.Reading?.State == UsageState.SignedOut ? "登录" : "打开";
    public string Status => IsBusy ? "正在检查" : Record.Reading?.State switch
    {
        UsageState.Ready when WeeklyExhausted => "周额度已用完",
        UsageState.Ready or UsageState.NoLimits when NeedsAccountCheck => AccountName is null ? "已登录 · 待核对" : "名称不符",
        UsageState.Ready => "已登录",
        UsageState.SignedOut => "未登录",
        UsageState.NoLimits => "已登录 · 暂无读数",
        UsageState.Challenge => "需网页验证",
        UsageState.Unavailable => "暂时无法读取",
        _ => "等待检查"
    };

    public string UpdatedText
    {
        get
        {
            if (Record.Reading is null) return "等待首次检查";
            if (IsUsingCache) return $"缓存 · {Record.LastGood!.CheckedAt.ToLocalTime():MM/dd HH:mm}";
            return $"检查 · {Record.Reading.CheckedAt.ToLocalTime():MM/dd HH:mm}";
        }
    }

    public string StatusHelp => NeedsAccountCheck
        ? $"迁移配置 · {ExpectedAccountName}\n本机显示 · {AccountName ?? "待核对"}\n{Record.Reading?.Detail ?? Status}"
        : Record.Reading?.Detail ?? Status;
    private bool IsUsingCache => Record.LastGood is not null &&
        Record.Reading?.State is UsageState.Unavailable or UsageState.Challenge or UsageState.NoLimits;
    private UsageReading? VisibleReading => IsUsingCache ? Record.LastGood : Record.Reading;
    private string EmptyReset => Record.Reading?.State is UsageState.Ready or UsageState.NoLimits
        ? "页面未显示" : "—";
    public bool WeeklyExhausted => VisibleReading?.Weekly?.Remaining == 0;

    public QuotaCell FiveHour { get; private set; }
    public QuotaCell Weekly { get; private set; }

    public void UpdateTime(DateTimeOffset now)
    {
        FiveHour.UpdateTime(now);
        Weekly.UpdateTime(now);
    }

    private (QuotaCell FiveHour, QuotaCell Weekly) BuildCells()
    {
        var reading = VisibleReading;
        bool muted = WeeklyExhausted;
        var now = DateTimeOffset.Now;
        var fiveHour = new QuotaCell(reading?.FiveHour, reading?.CheckedAt, FiveHourPeriod, muted, EmptyReset, now);
        var weekly = new QuotaCell(reading?.Weekly, reading?.CheckedAt, WeeklyPeriod, muted, EmptyReset, now,
                                   linkedWindowRunning: reading is not null && fiveHour.IsRunningAt(reading.CheckedAt));
        return (fiveHour, weekly);
    }

    public void SetBusy(bool busy)
    {
        IsBusy = busy;
        Changed();
    }

    public void BindConfiguration(ChromeProfile profile, string? expectedAccountName)
    {
        Record = Record with
        {
            Profile = profile,
            ExpectedAccountName = UsageReading.NormalizeAccountName(expectedAccountName)
        };
        Changed();
    }

    public void Apply(UsageReading reading)
    {
        string? name = reading.State == UsageState.SignedOut
            ? null : UsageReading.NormalizeAccountName(reading.AccountName) ?? AccountName;
        reading = reading with { AccountName = name };

        var lastGood = reading.State switch
        {
            UsageState.Ready => reading,
            UsageState.SignedOut => null,
            _ => Record.LastGood
        };
        Record = Record with { Reading = reading, LastGood = lastGood };
        (FiveHour, Weekly) = BuildCells();
        Changed();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

internal static class SwitchAdvice
{
    public const decimal MinimumWeekly = 14;

    public static (string Label, decimal Weekly)[] Rank(IEnumerable<AccountRow> accounts, DateTimeOffset now,
                                                        TimeSpan maximumAge)
    {
        var earliest = now - maximumAge;
        var candidates = new List<(string Label, decimal Weekly)>();
        foreach (var row in accounts)
        {
            if (row.Record.Reading is { State: UsageState.Ready, FiveHour.Remaining: 100,
                                       Weekly.Remaining: >= MinimumWeekly } reading &&
                reading.CheckedAt >= earliest && !row.NeedsAccountCheck && row.FiveHour.IsResetAt(reading.CheckedAt))
                candidates.Add((row.Label, reading.Weekly.Remaining));
        }
        return candidates.OrderByDescending(candidate => candidate.Weekly).ToArray();
    }
}
