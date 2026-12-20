using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;

namespace GptQuota;

public partial class CodexSwitchWindow : Window
{
    private const string DefaultPasteGuide = "如果 Codex 的登录页打开在别的资料里，点「复制登录链接」，再到这里打开。";

    private readonly ChromeProfile profile;
    private readonly SemaphoreSlim browserSlot;
    private readonly CancellationTokenSource windowLifetime;
    private CancellationTokenSource? automaticCancellation;
    private Task? automatic;
    private Uri? currentLink;
    private bool holdingSlot;
    private bool usingPastedLink;

    internal CodexSwitchWindow(ChromeProfile profile, string accountName, SemaphoreSlim browserSlot, CancellationToken shutdown)
    {
        InitializeComponent();
        this.profile = profile;
        this.browserSlot = browserSlot;
        ProfileName.Text = accountName;
        PasteGuide.Text = DefaultPasteGuide;
        windowLifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        ContentRendered += OnShown;
    }

    private async void OnShown(object? sender, EventArgs e)
    {
        ContentRendered -= OnShown;
        if (browserSlot.CurrentCount == 0)
            SetStatus("正在等待当前额度检查结束", "完成后会在这个 Chrome 资料中打开登录页。");
        try
        {
            await browserSlot.WaitAsync(windowLifetime.Token);
            if (windowLifetime.IsCancellationRequested)
            {
                browserSlot.Release();
                return;
            }
            holdingSlot = true;
            PasteButton.IsEnabled = true;
            StartAutomatic();
        }
        catch (OperationCanceledException) when (windowLifetime.IsCancellationRequested) { }
    }

    private void StartAutomatic()
    {
        currentLink = null;
        usingPastedLink = false;
        LoginButton.Visibility = Visibility.Collapsed;
        DesktopButton.Visibility = Visibility.Collapsed;
        LoginButton.Style = (Style)FindResource("SolidButton");
        PasteButton.Style = (Style)FindResource("OutlineButton");
        PasteGuide.Text = DefaultPasteGuide;
        PasteFeedback.Visibility = Visibility.Collapsed;
        SetStatus("正在获取 Codex 登录链接", "登录页会在所选 Chrome 资料中打开。");
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        automaticCancellation = cancellation;
        automatic = RunAutomaticAsync(cancellation);
    }

    private async Task RunAutomaticAsync(CancellationTokenSource cancellation)
    {
        try
        {
            CancellationToken ct = cancellation.Token;
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(TimeSpan.FromSeconds(24));
            string engine = await CodexInstallation.FindEngineAsync(connect.Token);
            await using var login = CodexLoginSession.Launch(engine);
            var address = await login.BeginAsync(connect.Token);
            ct.ThrowIfCancellationRequested();
            currentLink = address;
            ChromeBrowser.OpenCodexLogin(profile, address);
            SetStatus("等待浏览器授权", "在 Chrome 确认邮箱和账号，再继续登录。");
            ShowLoginButton("重新打开登录页");

            using var approval = CancellationTokenSource.CreateLinkedTokenSource(ct);
            approval.CancelAfter(TimeSpan.FromMinutes(8));
            await login.WaitForLoginAsync(approval.Token);
            currentLink = null;
            LoginButton.Visibility = Visibility.Collapsed;
            string? email = await ReadEmailAsync(login, ct);
            if (ct.IsCancellationRequested) return;

            string identity = string.IsNullOrWhiteSpace(email) ? "" : $"已授权 {email}。";
            DesktopButton.Visibility = Visibility.Visible;
            if (CodexInstallation.IsDesktopRunning())
                SetStatus("Codex 已收到新登录", identity + "完全退出当前 Codex 应用后，点「打开 Codex」加载新账号。");
            else
            {
                SetStatus("Codex 已收到新登录", identity + "正在打开 Codex。");
                OpenDesktop(this, new RoutedEventArgs());
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            Failed("登录等待超时", "可重新获取登录链接，或使用 Codex 桌面版复制的链接。");
        }
        catch (CodexLoginInProgressException)
        {
            if (usingPastedLink || windowLifetime.IsCancellationRequested) return;
            SetStatus("接续现有 Codex 登录", "继续使用 Codex 已经打开的登录流程。");
            PasteGuide.Text = "在 Codex 登录窗口点「复制登录链接」，再用下方按钮打开。";
            PasteButton.Style = (Style)FindResource("SolidButton");
            LoginButton.Style = (Style)FindResource("TextButton");
            ShowLoginButton("重新检查");
        }
        catch (CodexSwitchException ex)
        {
            Failed("暂时无法完成登录", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                   InvalidOperationException or JsonException)
        {
            Failed("登录页暂时无法打开", "可重试，或使用 Codex 桌面版复制的登录链接。");
        }
        finally
        {
            currentLink = null;
            automaticCancellation = null;
            cancellation.Dispose();
        }
    }

    private static async Task<string?> ReadEmailAsync(CodexLoginSession login, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await login.ReadEmailAsync(timeout.Token); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    private void OpenAgain(object sender, RoutedEventArgs e)
    {
        if (usingPastedLink) return;
        if (currentLink is { } login)
        {
            try { ChromeBrowser.OpenCodexLogin(profile, login); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                SetStatus("登录页暂时无法打开", "请检查这份 Chrome 资料后重试。");
            }
        }
        else if (automatic is not { IsCompleted: false }) StartAutomatic();
    }

    private async void PasteAndOpen(object sender, RoutedEventArgs e)
    {
        string? contents;
        try { contents = Clipboard.GetText(TextDataFormat.UnicodeText); }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            ShowPasteFeedback("暂时无法读取剪贴板，可重新复制后再试。");
            return;
        }

        var login = CodexLoginLink.Read(contents);
        if (login is null)
        {
            ShowPasteFeedback("请在 Codex 登录窗口点「复制登录链接」，再回到这里打开。");
            return;
        }
        PasteFeedback.Visibility = Visibility.Collapsed;
        usingPastedLink = true;
        PasteButton.IsEnabled = false;
        LoginButton.Visibility = Visibility.Collapsed;
        DesktopButton.Visibility = Visibility.Collapsed;
        try
        {
            automaticCancellation?.Cancel();
            if (automatic is not null) await automatic;
            if (windowLifetime.IsCancellationRequested) return;
            ChromeBrowser.OpenCodexLogin(profile, login);
            SetStatus("已在所选 Chrome 资料中打开登录页", "在浏览器选择账号并授权，Codex 会接续它自己的登录流程。");
            DesktopButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            if (!windowLifetime.IsCancellationRequested)
                SetStatus("登录页暂时无法打开", "请检查这份 Chrome 资料后重试。");
        }
        finally
        {
            if (!windowLifetime.IsCancellationRequested) PasteButton.IsEnabled = true;
        }
    }

    private void OpenDesktop(object sender, RoutedEventArgs e)
    {
        try { CodexInstallation.OpenDesktop(); }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            ShowPasteFeedback("可从开始菜单打开 Codex。");
        }
    }

    private void Failed(string status, string detail)
    {
        if (usingPastedLink || windowLifetime.IsCancellationRequested) return;
        SetStatus(status, detail);
        ShowLoginButton("重新获取登录链接");
    }

    private void ShowLoginButton(string text)
    {
        LoginButton.Content = text;
        LoginButton.Visibility = Visibility.Visible;
    }

    private void ShowPasteFeedback(string text)
    {
        PasteFeedback.Text = text;
        PasteFeedback.Visibility = Visibility.Visible;
    }

    private void SetStatus(string status, string detail)
    {
        StatusText.Text = status;
        StatusDetail.Text = detail;
    }

    protected override void OnClosed(EventArgs e)
    {
        windowLifetime.Cancel();
        if (holdingSlot) browserSlot.Release();
        windowLifetime.Dispose();
        base.OnClosed(e);
    }
}
