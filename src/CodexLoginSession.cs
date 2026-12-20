using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace GptQuota;

internal sealed class CodexSwitchException(string message) : IOException(message);
internal sealed class CodexLoginInProgressException() : IOException("已有 Codex 登录等待完成。");

internal sealed class CodexLoginSession : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task drainError;
    private int requestId;
    private string? loginId;

    private CodexLoginSession(Process process)
    {
        this.process = process;
        drainError = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    public static CodexLoginSession Launch(string executable)
    {
        var request = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        request.ArgumentList.Add("app-server");
        request.ArgumentList.Add("--listen");
        request.ArgumentList.Add("stdio://");
        return new(Process.Start(request) ?? throw new CodexSwitchException("无法启动 Codex 登录服务。"));
    }

    public async Task<Uri> BeginAsync(CancellationToken ct)
    {
        EnsureCallbackAvailable();
        await RequestAsync("initialize", new
        {
            clientInfo = new { name = "gpt_quota", title = "GPT 额度", version = "1.1.0" }
        }, ct).ConfigureAwait(false);
        await SendAsync(new { method = "initialized" }, ct).ConfigureAwait(false);

        // The official helper can replace an existing callback listener.
        EnsureCallbackAvailable();
        var result = await RequestAsync("account/login/start", new { type = "chatgpt" }, ct).ConfigureAwait(false);
        loginId = GetString(result, "loginId");
        Uri? address = CodexLoginLink.Read(GetString(result, "authUrl"));
        if (string.IsNullOrEmpty(loginId) || address is null)
            throw new CodexSwitchException("Codex 没有返回可打开的官方登录链接。");
        return address;
    }

    private static void EnsureCallbackAvailable()
    {
        if (CallbackInUse())
            throw new CodexLoginInProgressException();
    }

    internal static bool CallbackInUse()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(info =>
                info.Port is 1455 or 1457 && (IPAddress.IsLoopback(info.Address) ||
                info.Address.Equals(IPAddress.Any) || info.Address.Equals(IPAddress.IPv6Any)));
        }
        catch (NetworkInformationException) { return false; }
    }

    public async Task WaitForLoginAsync(CancellationToken ct)
    {
        while (true)
        {
            using var message = await ReadAsync(ct).ConfigureAwait(false);
            var root = message.RootElement;
            if (GetString(root, "method") != "account/login/completed" ||
                !root.TryGetProperty("params", out var data) || GetString(data, "loginId") != loginId)
                continue;

            loginId = null;
            if (!data.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
                throw new CodexSwitchException("Codex 未完成登录。可重试或使用桌面版复制的登录链接。");
            return;
        }
    }

    public async Task<string?> ReadEmailAsync(CancellationToken ct)
    {
        var response = await RequestAsync("account/read", new { refreshToken = false }, ct).ConfigureAwait(false);
        return response.TryGetProperty("account", out var account) && GetString(account, "type") == "chatgpt"
            ? GetString(account, "email") : null;
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        int id = ++requestId;
        await SendAsync(new { id, method, @params = parameters }, ct).ConfigureAwait(false);
        while (true)
        {
            using var message = await ReadAsync(ct).ConfigureAwait(false);
            var root = message.RootElement;
            if (!root.TryGetProperty("id", out var reply) || reply.ValueKind != JsonValueKind.Number ||
                !reply.TryGetInt32(out int received) || received != id)
                continue;
            if (root.TryGetProperty("result", out var result)) return result.Clone();

            string error = root.TryGetProperty("error", out var payload) ? GetString(payload, "message") ?? "" : "";
            if (error.Contains("already in use", StringComparison.OrdinalIgnoreCase))
                throw new CodexLoginInProgressException();
            throw new CodexSwitchException("Codex 未能启动这次登录。可使用桌面版复制的登录链接。");
        }
    }

    private async Task<JsonDocument> ReadAsync(CancellationToken ct)
    {
        string? line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
        return line is null
            ? throw new CodexSwitchException("Codex 登录服务已结束。可重新开始。")
            : JsonDocument.Parse(line);
    }

    private async Task SendAsync(object message, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(message);
        await process.StandardInput.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string? GetString(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!process.HasExited && loginId is { } pending)
            {
                using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await RequestAsync("account/login/cancel", new { loginId = pending }, cancelTimeout.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or JsonException) { }
            }
            process.StandardInput.Close();
            using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            await drainError.WaitAsync(exitTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or Win32Exception)
        {
            // This is the short-lived helper started by the quota tool.
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception stopError) when (stopError is Win32Exception or InvalidOperationException) { }
        }
        finally { process.Dispose(); }
    }
}
