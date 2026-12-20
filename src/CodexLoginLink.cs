namespace GptQuota;

internal static class CodexLoginLink
{
    public static Uri? Read(string? value)
    {
        string? text = value?.Trim();
        if (text is not { Length: > 0 and <= 8192 } || text.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return null;

        if (uri.Host is not ("auth.openai.com" or "chatgpt.com")) return null;
        bool authorize = uri.AbsolutePath is "/oauth/authorize" or "/api/accounts/oauth/authorize" or "/authorize";
        bool login = uri.AbsolutePath is "/log-in" or "/auth/login";
        if (!authorize && !login) return null;

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string field in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = field.IndexOf('=');
            string name = Uri.UnescapeDataString(separator < 0 ? field : field[..separator]);
            string decoded = separator < 0 ? "" : Uri.UnescapeDataString(field[(separator + 1)..]);
            if (name.Equals("code", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("access_token", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("id_token", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("refresh_token", StringComparison.OrdinalIgnoreCase) ||
                !parameters.TryAdd(name, decoded))
                return null;
        }

        if (!parameters.TryGetValue("state", out string? state) || string.IsNullOrWhiteSpace(state))
            return null;
        if (authorize &&
            (!parameters.TryGetValue("response_type", out string? response) || response != "code" ||
             !parameters.TryGetValue("redirect_uri", out string? redirect) || string.IsNullOrWhiteSpace(redirect)))
            return null;
        return uri;
    }
}
