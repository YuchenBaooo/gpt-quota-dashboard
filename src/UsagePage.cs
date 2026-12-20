using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GptQuota;

internal sealed record UsagePage(bool SignedOut = false, bool SignedIn = false, bool Challenge = false,
                                Allowance? FiveHour = null, Allowance? Weekly = null, bool OnUsagePage = false,
                                bool ChatGptVisible = false, string? AccountName = null)
{
    public bool HasAllowance => FiveHour is not null || Weekly is not null;
}

internal readonly record struct ResetDeadline(DateTimeOffset At, bool Approximate, bool IsRelative = false)
{
    public string Display => $"{(Approximate ? "约 " : "")}{At.ToLocalTime():MM/dd HH:mm}";
}

internal static partial class UsageText
{
    private const string ReadTimeSuffix = "（读取时）";
    private static readonly CultureInfo[] ResetCultures = [CultureInfo.GetCultureInfo("zh-CN"), CultureInfo.GetCultureInfo("en-US")];

    private enum Period { None, FiveHour, Weekly }

    public static (Allowance? FiveHour, Allowance? Weekly) Parse(IEnumerable<string> text)
    {
        var lines = new List<string>();
        foreach (string value in text)
        {
            foreach (string line in value.Normalize(NormalizationForm.FormKC).Split('\n'))
            {
                string compact = Space().Replace(line, " ").Trim();
                if (compact.Length is > 0 and <= 260 && (lines.Count == 0 || lines[^1] != compact))
                    lines.Add(compact);
            }
        }

        Allowance? fiveHour = null;
        Allowance? weekly = null;
        bool leavingSharedLimits = false;
        for (int index = 0; index < lines.Count; index++)
        {
            string label = lines[index];
            if (SharedSection().IsMatch(label)) leavingSharedLimits = false;
            if (OtherSection().IsMatch(label)) leavingSharedLimits = true;
            if (leavingSharedLimits) continue;

            Period period = Identify(label);
            if (period == Period.None) continue;

            int end = index + 1;
            while (end < lines.Count && end <= index + 9 &&
                   Identify(lines[end]) == Period.None && !OtherSection().IsMatch(lines[end])) end++;

            var block = lines.GetRange(index, end - index);
            var allowance = ReadAllowance(block);
            if (allowance is null) continue;

            if (period == Period.FiveHour) fiveHour ??= allowance;
            else weekly ??= allowance;
        }
        return (fiveHour, weekly);
    }

    private static Period Identify(string line)
    {
        if (FiveHourTitle().IsMatch(line)) return Period.FiveHour;
        if (WeeklyTitle().IsMatch(line)) return Period.Weekly;
        return Period.None;
    }

    private static Allowance? ReadAllowance(List<string> block)
    {
        string combined = string.Join(' ', block);
        Match left = LeftPercent().Match(combined);
        Match used = UsedPercent().Match(combined);
        MatchCollection plain = PlainPercent().Matches(combined);
        string? number = left.Success ? left.Groups["pct"].Value
            : used.Success ? used.Groups["pct"].Value
            : plain.Count == 1 ? plain[0].Groups["pct"].Value : null;
        if (number is null || !decimal.TryParse(number.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                                                CultureInfo.InvariantCulture, out decimal percent) ||
            percent is < 0 or > 100) return null;

        return new(left.Success || !used.Success ? percent : 100 - percent, ReadReset(block));
    }

    private static string? ReadReset(List<string> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            string value = lines[i];
            Match tail = ResetAfter().Match(value);
            Match lead = ResetBefore().Match(value);
            if (!tail.Success && !lead.Success) continue;
            string part = (tail.Success ? tail : lead).Groups["time"].Value.Trim(' ', ':', '·', '–', '—', '(', ')');
            if (part.Length == 0 && i + 1 < lines.Count) part = lines[i + 1];
            part = part.TrimEnd('.', '。');
            if (part.Length is 0 or > 64 || !TimeHint().IsMatch(part)) continue;
            return RelativeTime().IsMatch(part) ? part + ReadTimeSuffix : part;
        }
        return null;
    }

    public static ResetDeadline? ReadDeadline(string value, DateTimeOffset checkedAt, TimeSpan period)
    {
        value = value.Trim();
        bool relative = value.EndsWith(ReadTimeSuffix, StringComparison.Ordinal);
        if (relative) value = value[..^ReadTimeSuffix.Length];
        value = value.Normalize(NormalizationForm.FormKC);
        ResetDeadline? countdown = ReadRelativeDeadline(value, checkedAt);
        return relative || RelativeTime().IsMatch(value) ? countdown
            : countdown ?? ReadCalendarDeadline(value, checkedAt, period);
    }

    public static string DisplayResetLabel(string label)
    {
        label = StripReadTimeSuffix(label);
        return IsFirstUse().IsMatch(label) ? "首次使用后" : label;
    }

    public static bool IsWaitingForUse(string? label) =>
        label is not null && IsFirstUse().IsMatch(StripReadTimeSuffix(label.Trim()));

    private static string StripReadTimeSuffix(string label) =>
        label.EndsWith(ReadTimeSuffix, StringComparison.Ordinal) ? label[..^ReadTimeSuffix.Length] : label;

    private static ResetDeadline? ReadRelativeDeadline(string value, DateTimeOffset checkedAt)
    {
        var matches = DurationPart().Matches(value);
        if (matches.Count == 0 || !DurationWords().IsMatch(DurationPart().Replace(value, " "))) return null;
        int minutes = 0;
        foreach (Match match in matches)
        {
            int amount = int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
            string unit = match.Groups["unit"].Value.ToLowerInvariant();
            if (unit is "minute" or "minutes" or "min" or "mins" or "m" or "分钟" or "分鐘")
                minutes += amount;
            else if (unit is "day" or "days" or "d" or "天" or "日") minutes += amount * 1440;
            else if (unit is "week" or "weeks" or "w" or "周" or "週") minutes += amount * 10080;
            else minutes += amount * 60;
        }

        return minutes > 40320 ? null : new(checkedAt.AddMinutes(minutes), Approximate: true, IsRelative: true);
    }

    private static ResetDeadline? ReadCalendarDeadline(string value, DateTimeOffset checkedAt, TimeSpan period)
    {
        DateTime localCheck = checkedAt.ToLocalTime().DateTime;
        Match day = NamedDay().Match(value);
        bool tomorrow = day.Success &&
            (day.Value.StartsWith("tomorrow", StringComparison.OrdinalIgnoreCase) || day.Value is "明天" or "明日");
        if (day.Success) value = NamedDay().Replace(value, "").Trim();

        Match clock = CalendarClock().Match(value);
        if (!clock.Success) return null;
        bool yearPresent = CalendarYear().IsMatch(value);
        string calendar = value.Remove(clock.Index, clock.Length).Trim(' ', ',');
        calendar = CalendarConnective().Replace(calendar, "").Trim(' ', ',');

        foreach (CultureInfo culture in ResetCultures)
        {
            if (!day.Success && yearPresent &&
                DateTimeOffset.TryParse(value, culture, DateTimeStyles.AllowWhiteSpaces, out var absolute))
                return new(absolute, Approximate: false);

            if (!TimeOnly.TryParse(clock.Value.Trim(), culture, out var time)) continue;

            bool unspecifiedDay = calendar.Length == 0;
            DateTime date;
            if (day.Success || unspecifiedDay)
            {
                date = localCheck.Date.AddDays(tomorrow ? 1 : 0).Add(time.ToTimeSpan());
                if (!day.Success && date < localCheck.AddMinutes(-1) &&
                    date.AddDays(1) <= localCheck + period + TimeSpan.FromHours(1))
                    date = date.AddDays(1);
            }
            else
            {
                if (!DateOnly.TryParse(calendar, culture, out var parsed)) continue;
                int year = yearPresent ? parsed.Year : localCheck.Year;
                if (parsed.Day > DateTime.DaysInMonth(year, parsed.Month)) continue;
                date = new DateOnly(year, parsed.Month, parsed.Day).ToDateTime(time);
                if (!yearPresent && date < localCheck.AddDays(-1) &&
                    date.AddYears(1) <= localCheck + period + TimeSpan.FromHours(1))
                    date = date.AddYears(1);
            }

            return new(new DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset(date)),
                Approximate: !day.Success && unspecifiedDay);
        }
        return null;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    private const string Continuation = @"(?=$|[\s:·|–—-]+(?:(?:剩余|已用|已使用|remaining|left|used)\s*[:·]?\s*)?\d{1,3}(?:[.,]\d+)?\s*%|[\s:·|–—-]*(?:reset(?:s)?|重置|刷新))";
    private const string EnglishSuffix = @"(?:\s*(?:usage|rate|message|shared))?(?:\s*(?:limits?|allowance|window|quota|remaining))?";
    private const string ChineseSuffix = @"(?:\s*(?:使用量?|用量|额度|剩余|限额|上限|限制|配额|共享)){0,4}";

    [GeneratedRegex(@"^(?:general\s+)?(?:5[\s‑–—−-]*(?:hours?|h)\b" + EnglishSuffix +
                    @"|(?:5|五)\s*(?:个\s*)?(?:小时|小時)" + ChineseSuffix + @")" + Continuation,
                    RegexOptions.IgnoreCase)]
    private static partial Regex FiveHourTitle();

    [GeneratedRegex(@"^(?:general\s+)?(?:(?:weekly|1[\s‑–—-]*week|7[\s‑–—-]*days?)\b" + EnglishSuffix +
                    @"|(?:每周|每週|本周|本週|一周|一週|周|週|7\s*天)" + ChineseSuffix + @")" + Continuation,
                    RegexOptions.IgnoreCase)]
    private static partial Regex WeeklyTitle();

    [GeneratedRegex(@"^(?:(?:current |shared |general )?(?:usage|usage limits?|rate limits?|plan limits?)|共享(?:使用量|用量|额度)|使用量|用量限制|计划用量)$", RegexOptions.IgnoreCase)]
    private static partial Regex SharedSection();

    [GeneratedRegex(@"^(?:credits?(?: balance| remaining)?\b|usage breakdown\b|extra usage\b|additional limits?\b|code review\b|deep research\b|(?:gpt[\s‑–—-]*\S+\s*)?codex[\s‑–—-]*spark\b|(?:剩余)?(?:积分|点数|余额|深度研究|代码审查|额外额度)(?:$|[：:\s]))", RegexOptions.IgnoreCase)]
    private static partial Regex OtherSection();

    private const string Number = @"(?<pct>\d{1,3}(?:[.,]\d+)?)\s*%";

    [GeneratedRegex(@"(?<!\d)" + Number)]
    private static partial Regex PlainPercent();

    [GeneratedRegex(@"(?<!\d)" + Number + @"\s*(?:remaining\b|left\b|剩余|剩餘|可用)|(?:remaining\b|left\b|剩余|剩餘|可用)\s*[:·]?\s*" + Number, RegexOptions.IgnoreCase)]
    private static partial Regex LeftPercent();

    [GeneratedRegex(@"(?<!\d)" + Number + @"\s*(?:used\b|已使用|已用)|(?:used\b|已使用|已用)\s*[:·]?\s*" + Number, RegexOptions.IgnoreCase)]
    private static partial Regex UsedPercent();

    [GeneratedRegex(@"(?:\b(?:resets?(?: time| date)?|replenishes)\b\s*(?:at\b|on\b|:)?|(?:重置|刷新|更新)(?:时间|時間|于|於)?\s*[:：]?)\s*(?<time>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ResetBefore();

    [GeneratedRegex(@"^(?:将于|將於|将在|將在|于|於)?\s*(?<time>[^%]{1,64}?)(?:时|時)?(?:重置|刷新|更新)$")]
    private static partial Regex ResetAfter();

    [GeneratedRegex(@"\d|tomorrow|today|after first use|first activity|下次使用|首次使用|今天|明天|星期|周[一二三四五六日天]|週[一二三四五六日天]", RegexOptions.IgnoreCase)]
    private static partial Regex TimeHint();

    [GeneratedRegex(@"^(?:in\b|after\b|还有|還有)|(?:后|後)$", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeTime();

    [GeneratedRegex(@"(?<number>\d{1,4})\s*(?<unit>minutes?\b|mins?\b|m\b|hours?\b|hrs?\b|h(?=\b|\d)|days?\b|d(?=\b|\d)|weeks?\b|w(?=\b|\d)|小时|小時|时|時|分钟|分鐘|天|日|周|週)", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPart();

    [GeneratedRegex(@"^(?:(?:in\b|after\b|and\b|还有|還有|后|後|[,，\s])*)$", RegexOptions.IgnoreCase)]
    private static partial Regex DurationWords();

    [GeneratedRegex(@"^(?:after first use|(?:首次|下次)使用[后後])$", RegexOptions.IgnoreCase)]
    private static partial Regex IsFirstUse();

    [GeneratedRegex(@"(?:(?:上午|下午|凌晨|晚上)\s*)?(?:\d{1,2}:\d{2}(?::\d{2})?(?:\s*(?:am|pm)\b)?|\d{1,2}\s*(?:am|pm)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex CalendarClock();

    [GeneratedRegex(@"^(?:on|at)\b\s*|\s*\b(?:on|at)$", RegexOptions.IgnoreCase)]
    private static partial Regex CalendarConnective();

    [GeneratedRegex(@"(?<!\d)(?:19|20)\d{2}(?!\d)")]
    private static partial Regex CalendarYear();

    [GeneratedRegex(@"^(?:today|tomorrow|今天|明天|今日|明日)(?:\s+at\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex NamedDay();
}
