using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace GptQuota;

internal static class CodexInstallation
{
    private const string DesktopAppId = "OpenAI.Codex_2p2nqsd0c76g0!App";

    public static async Task<string> FindEngineAsync(CancellationToken ct)
    {
        string? desktop = RunningDesktopPath();
        if (desktop is not null)
        {
            string engine = Path.Combine(Path.GetDirectoryName(desktop)!, "resources", "codex.exe");
            if (File.Exists(engine)) return engine;
        }

        string? install = await FindPackagePathAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(install))
        {
            string engine = Path.Combine(install, "app", "resources", "codex.exe");
            if (File.Exists(engine)) return engine;
        }

        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            string candidate = Path.Combine(directory, "codex.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new CodexSwitchException("未找到本机 Codex。可以使用桌面版复制的登录链接。");
    }

    public static bool IsDesktopRunning() => RunningDesktopPath() is not null;

    public static void OpenDesktop()
    {
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var request = new ProcessStartInfo(explorer) { UseShellExecute = false };
        request.ArgumentList.Add(@"shell:AppsFolder\" + DesktopAppId);
        using var process = Process.Start(request)
            ?? throw new CodexSwitchException("无法打开 Codex 桌面版。");
    }

    private static string? RunningDesktopPath()
    {
        using var self = Process.GetCurrentProcess();
        var candidates = Process.GetProcessesByName("ChatGPT");
        try
        {
            foreach (var candidate in candidates)
            {
                try
                {
                    if (candidate.SessionId == self.SessionId &&
                        candidate.MainModule?.FileName is { } executable &&
                        executable.Contains(@"\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
                        executable.EndsWith(@"\app\ChatGPT.exe", StringComparison.OrdinalIgnoreCase))
                        return executable;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
            return null;
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static async Task<string?> FindPackagePathAsync(CancellationToken ct)
    {
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) return null;
        var request = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
            "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); " +
            "Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1 -ExpandProperty InstallLocation" })
            request.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var process = Process.Start(request);
            if (process is null) return null;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var drainError = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                await Task.WhenAll(output, drainError).ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return process.ExitCode == 0 ? (await output.ConfigureAwait(false)).Trim() : null;
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }
        catch (Win32Exception) { return null; }
    }
}
