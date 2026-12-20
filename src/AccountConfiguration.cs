using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace GptQuota;

internal sealed record AccountConfigEntry(string ChromeName, string? ChatGptName);
internal sealed record AccountConfigFile(string Format, int Version, AccountConfigEntry[] Accounts);
internal sealed record AccountConfigBinding(AccountConfigEntry Account, ChromeProfile Profile);

internal sealed record LocalProfileChoice(ChromeProfile? Profile, string? AccountName)
{
    public string Directory => Profile?.Directory ?? "";
    public string Caption => Profile is null ? "请选择本机资料" : AccountName is null
        ? $"{Profile.Name}  ({Directory})"
        : $"{Profile.Name}  ·  {AccountName}  ({Directory})";
}

internal static class AccountConfiguration
{
    private const string Format = "GptQuota.AccountConfiguration";
    private const int Version = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static AccountConfigEntry[] CreateEntries(IEnumerable<TrackedProfile> profiles) =>
        profiles.Select(profile => new AccountConfigEntry(profile.Profile.Name,
            UsageReading.NormalizeAccountName(profile.ExpectedAccountName) ??
            UsageReading.NormalizeAccountName(profile.Reading?.AccountName))).ToArray();

    public static void Export(string path, IEnumerable<TrackedProfile> profiles)
    {
        var entries = CreateEntries(profiles);
        string target = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(target)!, ".gptquota-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew))
                JsonSerializer.Serialize(file, new AccountConfigFile(Format, Version, entries), JsonOptions);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static AccountConfigEntry[] Import(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new InvalidDataException("配置文件过大。请选择 GPT 额度导出的账号配置。");
        var config = JsonSerializer.Deserialize<AccountConfigFile>(file, JsonOptions);
        if (config is not { Format: Format, Version: Version, Accounts.Length: > 0 })
            throw new InvalidDataException("无法识别此账号配置文件或文件版本。");

        foreach (var entry in config.Accounts)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.ChromeName) ||
                entry.ChromeName.Length > 512 || entry.ChromeName.Any(char.IsControl) ||
                (entry.ChatGptName is not null && (UsageReading.NormalizeAccountName(entry.ChatGptName) is null ||
                                                  entry.ChatGptName.Any(char.IsControl))))
                throw new InvalidDataException("账号配置中存在无效的资料名称。");
        }

        return config.Accounts.Select(entry => entry with
        {
            ChromeName = entry.ChromeName.Trim(),
            ChatGptName = UsageReading.NormalizeAccountName(entry.ChatGptName)
        }).ToArray();
    }

    public static bool SameName(string? first, string? second) =>
        first is not null && second is not null && string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string?[] Suggest(IReadOnlyList<AccountConfigEntry> entries, IEnumerable<LocalProfileChoice> choices)
    {
        var available = choices.Where(choice => choice.Profile is not null).ToArray();
        var proposed = entries.Select(entry => FindMatch(entry, available)).ToArray();
        var duplicates = proposed.Where(directory => directory is not null).GroupBy(directory => directory)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return proposed.Select(directory => duplicates.Contains(directory) ? null : directory).ToArray();
    }

    private static string? FindMatch(AccountConfigEntry entry, LocalProfileChoice[] choices)
    {
        var accountMatches = choices.Where(choice => SameName(choice.AccountName, entry.ChatGptName)).ToArray();
        var both = accountMatches.Where(choice => SameName(choice.Profile!.Name, entry.ChromeName)).ToArray();
        if (both.Length == 1) return both[0].Directory;
        if (accountMatches.Length == 1) return accountMatches[0].Directory;

        var profileMatches = choices.Where(choice => SameName(choice.Profile!.Name, entry.ChromeName) &&
            (entry.ChatGptName is null || choice.AccountName is null || SameName(choice.AccountName, entry.ChatGptName))).ToArray();
        return profileMatches.Length == 1 ? profileMatches[0].Directory : null;
    }
}
