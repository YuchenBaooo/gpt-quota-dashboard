using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace GptQuota;

internal static class ChromeAccessibility
{
    private static readonly Condition AddressField = new PropertyCondition(AutomationElement.AutomationIdProperty, "view_1012");
    private static readonly Condition Document = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);
    private static readonly Condition AccountNameRow = new PropertyCondition(AutomationElement.AutomationIdProperty, "account-name");

    private static readonly string[] LoginLabels =
        ["Log in", "Login", "Sign in", "登录", "登入", "登錄", "登录 ChatGPT", "登入 ChatGPT", "Log in to ChatGPT"];
    private static readonly string[] AccountLabels =
        ["Open profile menu", "Open account menu", "Account menu", "User menu", "Profile menu",
         "打开个人资料菜单", "打开个人档案菜单", "打开账户菜单", "账户菜单", "用户菜单", "開啟個人資料選單"];
    private static readonly string[] UsageHeadings =
        ["Usage", "Usage limits", "Usage overview", "Usage dashboard", "Rate limits", "Plan limits",
         "使用量", "用量", "用量概览", "用量限制", "使用限制", "额度", "用量上限", "使用量限制",
         "使用情況", "用量總覽", "使用量上限", "用量上限"];

    public static UsagePage Read(nint window, bool standalone = false)
    {
        var root = AutomationElement.FromHandle(window);
        var doc = root.FindFirst(TreeScope.Descendants, Document);
        // Standalone Chrome windows can omit the full address from their toolbar.
        Uri? address = standalone ? ToUri(Value(doc)) ?? ReadAddress(root) : ReadAddress(root);
        if (address is null) return new();
        if (IsLogin(address)) return new(SignedOut: true);
        if (!IsChatGpt(address)) return new();

        if (doc is null) return new();
        if (IsChallenge(doc.Current.Name)) return new(Challenge: true);

        var frame = ToUri(Value(doc));
        if (frame is not null && !IsChatGpt(frame)) return new();

        bool hasAccount = FindNamedControl(doc, AccountLabels) is not null;
        bool hasLogin = FindNamedControl(doc, LoginLabels) is not null;
        if (hasLogin && !hasAccount) return new(SignedOut: true, ChatGptVisible: true);

        if (IsAccountSettings(address) || frame is not null && IsAccountSettings(frame))
        {
            string? name = ReadSettingsAccountName(doc);
            return new(SignedIn: hasAccount || name is not null, ChatGptVisible: true, AccountName: name);
        }

        // ChatGPT can update the hash while the settings dialog stays open.
        // On the home page, inspect only a settings dialog, never the chat text.
        bool isUsageRoute = IsUsage(address) || frame is not null && IsUsage(frame);
        var dialog = FindDialog(doc);
        if (!isUsageRoute && dialog is null)
            return new(SignedIn: hasAccount, ChatGptVisible: true);

        AutomationElement scope = dialog ?? doc;
        var lines = TextLines(scope);
        if (lines.Take(25).Any(IsChallenge)) return new(Challenge: true);

        bool hasUsageHeading = lines.Take(120).Any(value => UsageHeadings.Contains(value, StringComparer.OrdinalIgnoreCase));
        if (!isUsageRoute && !hasUsageHeading)
            return new(SignedIn: hasAccount, ChatGptVisible: true);

        var (fiveHour, weekly) = UsageText.Parse(lines);
        // A usage heading, by itself, can exist before the page has hydrated.
        bool usageSettings = isUsageRoute && (hasUsageHeading ||
            doc.Current.Name is "Settings" or "设置" or "設定");
        bool signedIn = hasAccount || fiveHour is not null || weekly is not null || usageSettings;
        return new(SignedIn: signedIn, FiveHour: fiveHour, Weekly: weekly,
                   OnUsagePage: usageSettings || hasUsageHeading, ChatGptVisible: true);
    }

    private static AutomationElement? FindDialog(AutomationElement doc)
    {
        string[] names = ["dialog", "对话框", "對話框", "ダイアログ"];
        return doc.FindFirst(TreeScope.Descendants, new OrCondition(names.Select(name =>
            (Condition)new PropertyCondition(AutomationElement.LocalizedControlTypeProperty, name)).ToArray()));
    }

    private static string[] TextLines(AutomationElement scope)
    {
        var filter = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Header),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.HeaderItem));
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.NameProperty);
        using (cache.Activate())
        {
            var nodes = scope.FindAll(TreeScope.Descendants, filter);
            return nodes.Cast<AutomationElement>().Take(950)
                .Select(node => node.Cached.Name?.Trim() ?? "").Where(name => name.Length > 0).ToArray();
        }
    }

    private static string? ReadSettingsAccountName(AutomationElement doc)
    {
        var row = doc.FindFirst(TreeScope.Descendants, AccountNameRow);
        if (row is null) return null;

        // The name row exposes its title and description before the account's current value.
        return TextLines(row) is [_, _, var name] ? UsageReading.NormalizeAccountName(name) : null;
    }

    private static AutomationElement? FindNamedControl(AutomationElement scope, string[] labels)
    {
        var match = new OrCondition(labels.Select(name =>
            (Condition)new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase)).ToArray());
        return scope.FindFirst(TreeScope.Descendants, new AndCondition(match, new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))));
    }

    private static Uri? ReadAddress(AutomationElement root) =>
        ToUri(Value(root.FindFirst(TreeScope.Descendants, AddressField)));

    private static string? Value(AutomationElement? element) =>
        element?.TryGetCurrentPattern(ValuePattern.Pattern, out var value) == true
            ? ((ValuePattern)value).Current.Value : null;

    private static Uri? ToUri(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var full)) return full;
        if ((text.StartsWith("chatgpt.com", StringComparison.OrdinalIgnoreCase) ||
             text.StartsWith("auth.openai.com", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate("https://" + text, UriKind.Absolute, out var inferred)) return inferred;
        return null;
    }

    private static bool IsChatGpt(Uri address) => address.Scheme == "https" && address.IsDefaultPort && address.Host == "chatgpt.com";

    private static bool IsLogin(Uri url) =>
        url.Scheme == "https" && url.IsDefaultPort &&
        (url.Host == "auth.openai.com" && !url.AbsolutePath.StartsWith("/error", StringComparison.OrdinalIgnoreCase) ||
         IsChatGpt(url) && new[] { "/auth/login", "/auth/signup", "/login", "/signup" }
             .Any(path => url.AbsolutePath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                          url.AbsolutePath.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)));

    private static bool IsUsage(Uri url) =>
        url.Fragment.StartsWith("#settings/usage", StringComparison.OrdinalIgnoreCase) ||
        url.AbsolutePath.TrimEnd('/') is "/settings/usage" or "/codex/settings/usage" or "/codex/cloud/settings/analytics";

    private static bool IsAccountSettings(Uri url) =>
        url.AbsolutePath.TrimEnd('/').Equals("/settings/account", StringComparison.OrdinalIgnoreCase) ||
        url.AbsolutePath == "/" && url.Fragment.Equals("#settings/Account", StringComparison.OrdinalIgnoreCase);

    private static bool IsChallenge(string value) => value.Equals("Just a moment...", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("Verify you are human", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("Checking your browser", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("验证您是真人", StringComparison.Ordinal) ||
        value.Contains("验证您是否是真人", StringComparison.Ordinal);

    public static bool IsTransient(Exception ex) =>
        ex is ElementNotAvailableException or ElementNotEnabledException or COMException or InvalidOperationException;
}
