using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GptQuota;

internal static class ChromeBrowser
{
    private const string UsageUrl = "https://chatgpt.com/settings/usage";
    private const string SettingsLink = "https://chatgpt.com/#settings/Usage";
    private const string AccountUrl = "https://chatgpt.com/settings/account";
    private const string AccountSettingsLink = "https://chatgpt.com/#settings/Account";
    private static readonly TimeSpan WindowLaunchTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan QueryShutdownTimeout = WindowLaunchTimeout + TimeSpan.FromSeconds(4);
    private static readonly string BackgroundHandoffFile = Path.Combine(UsageStore.Root, "refresh-window.html");

    // Keep the file path stable so Chrome reuses the same app-window placement entry.
    // The fragment identifies each individual window, even if another one is still open.
    private static readonly string BackgroundHandoffPage = $$"""
        <!doctype html><html lang="zh-CN"><meta charset="utf-8"><title>GPT 额度</title>
        <script>
            const marker = location.hash.slice(1);
            const target = new URLSearchParams(location.search).get("target");
            const pages = ["{{UsageUrl}}", "{{SettingsLink}}", "{{AccountUrl}}", "{{AccountSettingsLink}}"];
            if (/^GptQuota-[0-9a-f]{32}$/.test(marker) && pages.includes(target)) {
                document.title = marker;
                setTimeout(() => location.replace(target), 2000);
            }
        </script><main><p>正在检查 ChatGPT 额度…</p></main></html>
        """;

    public static Task<UsageReading> CheckAsync(ChromeProfile profile, CancellationToken ct,
                                                bool retryAccountName = false) => Task.Run(async () =>
    {
        await ChromeWindow.CloseStaleQueriesAsync(ChromeProfiles.FindExecutable());
        ct.ThrowIfCancellationRequested();
        var reading = await CheckPageAsync(profile, UsageUrl, TimeSpan.FromSeconds(18), ct);
        if (reading.State is not (UsageState.Ready or UsageState.SignedOut or UsageState.Challenge))
        {
            var fallback = await CheckPageAsync(profile, SettingsLink, TimeSpan.FromSeconds(12), ct);
            if (reading.State != UsageState.NoLimits || fallback.State != UsageState.Unavailable)
                reading = fallback;
        }

        if (reading.State is UsageState.Ready or UsageState.NoLimits)
        {
            var name = await CheckAccountNameAsync(profile, AccountUrl, ct);
            if (name is null && retryAccountName)
                name = await CheckAccountNameAsync(profile, AccountSettingsLink, ct);
            reading = reading with { AccountName = name };
        }
        return reading;
    }, ct);

    public static Task<ChromeWindow> OpenForUserAsync(ChromeProfile profile, CancellationToken ct) =>
        Task.Run(() => OpenWindowAsync(profile, UsageUrl, readOnly: false, ct), ct);

    public static Task<UsagePage?> ReadOpenWindowAsync(ChromeWindow window, CancellationToken ct) =>
        Task.Run(() => window.IsOpen ? ReadPage(window) : null, ct);

    public static void OpenChromeForAdding(ChromeProfile? profile) => Start(profile, "about:blank");

    public static void OpenCodexLogin(ChromeProfile profile, Uri login) => Start(profile, login.OriginalString);

    private static async Task<UsageReading> CheckPageAsync(ChromeProfile profile, string url, TimeSpan limit,
                                                          CancellationToken ct)
    {
        var window = await OpenWindowAsync(profile, url, readOnly: true, ct);
        try
        {
            var elapsed = Stopwatch.StartNew();
            UsagePage? withAllowance = null;
            DateTimeOffset? firstAllowance = null;
            TimeSpan? firstSignedOut = null;
            bool signedIn = false;
            while (elapsed.Elapsed < limit && window.IsOpen)
            {
                ct.ThrowIfCancellationRequested();
                var page = ReadPage(window);

                if (page.Challenge) return UsageReading.Now(UsageState.Challenge, "可在此账号的 Chrome 窗口中完成验证。");
                if (page.SignedOut && !signedIn && withAllowance is null)
                {
                    firstSignedOut ??= elapsed.Elapsed;
                    if (elapsed.Elapsed - firstSignedOut >= TimeSpan.FromMilliseconds(850))
                        return UsageReading.Now(UsageState.SignedOut, "打开此资料的 ChatGPT 后完成登录。");
                }
                else firstSignedOut = null;

                signedIn |= page.SignedIn;
                if (page.HasAllowance)
                {
                    firstAllowance ??= DateTimeOffset.Now;
                    withAllowance = new(SignedIn: true,
                        FiveHour: Combine(withAllowance?.FiveHour, page.FiveHour),
                        Weekly: Combine(withAllowance?.Weekly, page.Weekly));
                    if (withAllowance is { FiveHour.Reset: not null, Weekly.Reset: not null } ||
                        DateTimeOffset.Now - firstAllowance >= TimeSpan.FromMilliseconds(1600))
                        break;
                }
                await Task.Delay(410, ct);
            }
            return withAllowance is not null
                ? new UsageReading(UsageState.Ready, DateTimeOffset.Now, withAllowance.FiveHour, withAllowance.Weekly)
                : signedIn
                    ? UsageReading.Now(UsageState.NoLimits, "已识别登录，网页未提供可读取的 5 小时或每周额度。")
                    : UsageReading.Now(UsageState.Unavailable, "用量页暂时没有返回可读取的状态。可打开此账号查看网页。");
        }
        finally
        {
            await window.CloseQueryAsync();
        }
    }

    private static async Task<string?> CheckAccountNameAsync(ChromeProfile profile, string url, CancellationToken ct)
    {
        try
        {
            var window = await OpenWindowAsync(profile, url, readOnly: true, ct);
            try { return await ReadAccountNameAsync(window, ct); }
            finally { await window.CloseQueryAsync(); }
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            // A name lookup failure still leaves a usable quota reading.
        }
        return null;
    }

    private static async Task<string?> ReadAccountNameAsync(ChromeWindow window, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12) && window.IsOpen)
        {
            ct.ThrowIfCancellationRequested();
            var page = ReadPage(window);
            if (page.AccountName is not null || page.Challenge) return page.AccountName;
            await Task.Delay(410, ct);
        }
        return null;
    }

    private static Allowance? Combine(Allowance? old, Allowance? current)
    {
        if (old is null || current is null) return current ?? old;
        return old.Remaining == current.Remaining && current.Reset is null ? old : current;
    }

    private static UsagePage ReadPage(ChromeWindow window)
    {
        try { return ChromeAccessibility.Read(window.Handle, window.IsBackground); }
        catch (Exception ex) when (ChromeAccessibility.IsTransient(ex)) { return new(); }
    }

    private static async Task<ChromeWindow> OpenWindowAsync(
        ChromeProfile profile, string url, bool readOnly, CancellationToken ct)
    {
        string marker = "GptQuota-" + Guid.NewGuid().ToString("N");
        string file = readOnly ? BackgroundHandoffFile : Path.Combine(Path.GetTempPath(), marker + ".html");
        ChromeWindow? window = null;
        bool opened = false;
        try
        {
            Uri handoff = new(file);
            if (readOnly)
            {
                Directory.CreateDirectory(UsageStore.Root);
                await File.WriteAllTextAsync(file, BackgroundHandoffPage, Encoding.UTF8, ct);
                handoff = new UriBuilder(handoff)
                {
                    Query = "target=" + Uri.EscapeDataString(url),
                    Fragment = marker
                }.Uri;
            }
            else
            {
                string target = WebUtility.HtmlEncode(url);
                string page = "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>" + marker +
                              "</title><meta http-equiv=\"refresh\" content=\"2;url=" + target +
                              "\"><main><p>正在打开 ChatGPT…</p><a href=\"" + target +
                              "\">打开 ChatGPT</a></main></html>";
                await File.WriteAllTextAsync(file, page, Encoding.UTF8, ct);
            }
            nint previousForeground = ChromeWindow.Foreground;
            ct.ThrowIfCancellationRequested();
            // A standalone Chrome app window shares the profile's session but is not a
            // tabbed browser that the Chrome profile chooser might try to activate.
            string chrome = Start(profile, handoff.AbsoluteUri, standalone: readOnly);
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < WindowLaunchTimeout)
            {
                window = ChromeWindow.Find(marker, chrome, readOnly, previousForeground);
                if (window is not null)
                {
                    if (readOnly)
                    {
                        if (!window.ClaimQuery())
                            throw new IOException("无法识别 Chrome 查询窗口，稍后会自动重试。");
                        ct.ThrowIfCancellationRequested();
                        if (!window.PrepareBackground())
                            throw new IOException("Chrome 后台用量窗口未就绪，稍后会自动重试。");
                        await window.KeepBackgroundAsync(previousForeground, ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    opened = true;
                    return window;
                }
                // After launching, locate the query window even if cancellation arrived.
                // This allows the finally block to close a window that appeared late.
                if (readOnly) await Task.Delay(15);
                else await Task.Delay(40, ct);
            }
            ct.ThrowIfCancellationRequested();
            throw new IOException("Chrome 用量窗口未就绪。请刷新重试。");
        }
        finally
        {
            if (!opened && window is not null) await window.CloseQueryAsync();
            if (!readOnly)
            {
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string Start(ChromeProfile? profile, string url, bool standalone = false)
    {
        string chrome = ChromeProfiles.FindExecutable();
        var request = new ProcessStartInfo(chrome) { UseShellExecute = false };
        if (profile is not null)
        {
            if (!ChromeProfiles.Exists(profile.Directory)) throw new IOException("这份 Chrome 资料已不可用。");
            request.ArgumentList.Add("--profile-directory=" + profile.Directory);
            request.ArgumentList.Add("--ignore-profile-directory-if-not-exists");
        }
        // Never start the shared Chrome process with SW_HIDE. On a cold launch it
        // can hide a restored, ordinary browser window containing the user's tabs.
        if (standalone) request.ArgumentList.Add("--app=" + url);
        else
        {
            request.ArgumentList.Add("--new-window");
            request.ArgumentList.Add(url);
        }
        using var started = Process.Start(request) ?? throw new Win32Exception("无法启动 Google Chrome。");
        return chrome;
    }
}

internal sealed class ChromeWindow(nint handle, uint process, string? marker, bool readOnly, nint previous, nint token = 0)
{
    private const int ExtendedStyle = -20;
    private const int TransitionsDisabled = 3;
    private const uint CloseMessage = 0x0010;
    private const uint UpdateFrame = 0x0010 | 0x0002 | 0x0001 | 0x0020 | 0x0200;
    private const string QueryWindowProperty = "GptQuota-QueryWindow";
    private nint queryToken = token;
    private long? originalStyle;
    private bool clippedForRefresh;
    private bool transitionsDisabledForRefresh;

    public nint Handle { get; } = handle;
    public bool IsBackground => readOnly;
    public bool IsOpen => GetWindowThreadProcessId(Handle, out uint owner) != 0 && owner == process;
    public static nint Foreground => GetForegroundWindow();

    public static ChromeWindow? Find(string marker, string chrome, bool readOnly, nint previous)
    {
        ChromeWindow? result = null;
        var title = new StringBuilder(180);
        EnumWindows((window, _) =>
        {
            if (GetWindowText(window, title, title.Capacity) == 0) return true;
            string caption = title.ToString();
            // The standalone app window uses the exact title set by our local page.
            // The random title and the Chrome executable identify it before UIA loads.
            if (caption != marker && (readOnly || !caption.StartsWith(marker + " - ", StringComparison.Ordinal))) return true;
            if (!IsChromeWindow(window, chrome, out uint pid)) return true;
            result = new(window, pid, marker, readOnly, previous);
            return false;
        }, nint.Zero);
        return result;
    }

    public static Task CloseStaleQueriesAsync(string chrome)
    {
        // Refresh jobs run one at a time. Any marked window here belongs to a finished
        // or interrupted query, including one from a previous instance of the app.
        List<ChromeWindow> stale = [];
        EnumWindows((window, _) =>
        {
            nint owner = GetProp(window, QueryWindowProperty);
            if (owner != 0 && IsChromeWindow(window, chrome, out uint pid))
                stale.Add(new(window, pid, marker: null, readOnly: true, previous: 0, token: owner));
            return true;
        }, nint.Zero);
        return Task.WhenAll(stale.Select(window => window.CloseQueryAsync()));
    }

    private static bool IsChromeWindow(nint window, string chrome, out uint pid)
    {
        if (GetWindowThreadProcessId(window, out pid) == 0) return false;
        var className = new StringBuilder(40);
        GetClassName(window, className, className.Capacity);
        if (className.ToString() != "Chrome_WidgetWin_1") return false;
        try
        {
            using var owner = Process.GetProcessById((int)pid);
            return string.Equals(owner.MainModule?.FileName, chrome, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private bool HasQueryTitle()
    {
        if (marker is null) return false;
        var title = new StringBuilder(180);
        return GetWindowText(Handle, title, title.Capacity) > 0 && title.ToString() == marker;
    }

    public bool ClaimQuery()
    {
        if (!readOnly || !IsOpen || !HasQueryTitle()) return false;
        nint owner = Random.Shared.Next(1, int.MaxValue);
        if (!SetProp(Handle, QueryWindowProperty, owner)) return false;
        queryToken = owner;
        return true;
    }

    private bool OwnsQueryWindow => IsOpen && queryToken != 0 && GetProp(Handle, QueryWindowProperty) == queryToken;

    public bool PrepareBackground()
    {
        if (!OwnsQueryWindow) return false;
        const long layered = 0x00080000;
        const long toolWindow = 0x00000080;
        const long appWindow = 0x00040000;
        const long noActivate = 0x08000000;
        const long clickThrough = 0x00000020;
        long original = GetWindowLongPtr(Handle, ExtendedStyle);
        long style = (original | layered | toolWindow | noActivate | clickThrough) & ~appWindow;
        originalStyle = original;
        int disableTransitions = 1;
        transitionsDisabledForRefresh = DwmSetWindowAttribute(Handle, TransitionsDisabled, ref disableTransitions, sizeof(int)) == 0;
        ClipBackgroundWindow();
        SetWindowLongPtr(Handle, ExtendedStyle, style);
        if (!SetLayeredWindowAttributes(Handle, 0, 0, 0x00000002))
        {
            RestorePresentation();
            return false;
        }

        // Keep Chrome's accessibility tree available while hiding the probe from the desktop.
        ShowWindowAsync(Handle, 4); // Show the transparent surface without activating it.
        SetWindowPos(Handle, -1, 0, 0, 0, 0, UpdateFrame);
        return true;
    }

    public async Task KeepBackgroundAsync(nint lastForeground, CancellationToken ct)
    {
        // Chrome can request activation just after showing a tab.
        var settling = Stopwatch.StartNew();
        bool minimized = false;
        while (settling.Elapsed < TimeSpan.FromMilliseconds(300) && IsOpen)
        {
            nint foreground = Foreground;
            if (foreground != Handle && foreground != 0) lastForeground = foreground;
            if (foreground == Handle && (lastForeground == 0 || !SetForegroundWindow(lastForeground)) && !minimized)
            {
                ShowWindowAsync(Handle, 6);
                minimized = true;
            }
            await Task.Delay(10, ct);
        }
        if (minimized && IsOpen) ShowWindowAsync(Handle, 4);
    }

    private void ClipBackgroundWindow()
    {
        // Preserve any region supplied by Chrome and transfer a new region only on success.
        if (GetWindowRgnBox(Handle, out _) != 0) return;
        nint region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0) return;
        clippedForRefresh = SetWindowRgn(Handle, region, false) != 0;
        if (!clippedForRefresh) DeleteObject(region);
    }

    public async Task CloseQueryAsync()
    {
        if (!readOnly) return;
        bool CanClose() => queryToken == 0 ? IsOpen && HasQueryTitle() : OwnsQueryWindow;
        for (int attempt = 0; attempt < 3 && CanClose(); attempt++)
        {
            bool restore = Foreground == Handle;
            if (PostMessage(Handle, CloseMessage, 0, 0) && restore && previous != 0 && previous != Handle)
                SetForegroundWindow(previous);

            // Chrome processes WM_CLOSE asynchronously. Wait for this particular
            // window to disappear before returning, and retry if it is still open.
            var elapsed = Stopwatch.StartNew();
            while (CanClose() && elapsed.Elapsed < TimeSpan.FromMilliseconds(900))
                await Task.Delay(40);
        }
        // If Chrome is unresponsive, the ownership property allows the next
        // refresh to retry cleanup while the temporary window remains hidden.
    }

    private void RestorePresentation()
    {
        if (originalStyle is not long style || !OwnsQueryWindow) return;
        if (clippedForRefresh && GetWindowRgnBox(Handle, out _) == 1) SetWindowRgn(Handle, 0, false);
        SetLayeredWindowAttributes(Handle, 0, 255, 0x00000002);
        SetWindowLongPtr(Handle, ExtendedStyle, style);
        SetWindowPos(Handle, (style & 0x00000008) != 0 ? -1 : -2, 0, 0, 0, 0, UpdateFrame);
        ShowWindowAsync(Handle, 4);
        if (transitionsDisabledForRefresh)
        {
            int enableTransitions = 0;
            DwmSetWindowAttribute(Handle, TransitionsDisabled, ref enableTransitions, sizeof(int));
        }
        originalStyle = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRegion { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindow(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern long GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern long SetWindowLongPtr(nint hwnd, int index, long value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowRgnBox(nint hwnd, out WindowRegion bounds);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int bytes);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(nint hwnd, string name, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint hwnd, string name);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(
        nint hwnd, uint message, nint wParam, nint lParam);
}
