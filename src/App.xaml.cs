using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace GptQuota;

public partial class App : Application
{
    internal const string BackgroundArgument = "--background";
    private const string ActivationEvent = @"Local\GptQuota.ShowDashboard";

    private Mutex? instance;
    private bool firstInstance;
    private EventWaitHandle? activation;
    private RegisteredWaitHandle? activationListener;
    private Forms.NotifyIcon? tray;
    private bool exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--check-install", StringComparer.OrdinalIgnoreCase))
        {
            var dashboardCheck = new MainWindow();
            dashboardCheck.StopRefreshing();
            Shutdown();
            return;
        }

        bool startInBackground = e.Args.Contains(BackgroundArgument, StringComparer.OrdinalIgnoreCase);
        activation = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEvent);
        instance = new Mutex(true, @"Local\GptQuota.Desktop", out firstInstance);
        if (!firstInstance)
        {
            if (!startInBackground)
            {
                GiveForegroundPermission();
                activation.Set();
            }
            Shutdown();
            return;
        }

        var dashboard = new MainWindow();
        MainWindow = dashboard;
        activationListener = ThreadPool.RegisterWaitForSingleObject(activation,
            (_, _) => Dispatcher.BeginInvoke(ShowDashboard), null, Timeout.Infinite, executeOnlyOnce: false);
        CreateTray();
        if (!startInBackground) dashboard.Show();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(dashboard.LoadDashboard));
    }

    private void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 GPT 额度", null, (_, _) => ShowDashboard());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, ExitFromTray);

        tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
            Text = "GPT 额度",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) ShowDashboard();
        };
    }

    private void ShowDashboard()
    {
        if (exiting || MainWindow is not MainWindow dashboard) return;
        if (!dashboard.IsVisible) dashboard.Show();
        if (dashboard.WindowState == WindowState.Minimized) dashboard.WindowState = WindowState.Normal;
        var dialog = dashboard.OwnedWindows.Cast<Window>().LastOrDefault(window => window.IsVisible);
        (dialog ?? dashboard).Activate();
    }

    private async void ExitFromTray(object? sender, EventArgs e)
    {
        if (exiting) return;
        exiting = true;
        if (MainWindow is MainWindow dashboard)
        {
            foreach (Window dialog in dashboard.OwnedWindows.Cast<Window>().ToArray()) dialog.Close();
            await dashboard.PrepareToExitAsync();
        }
        Shutdown();
    }

    private static void GiveForegroundPermission()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var other in Process.GetProcessesByName(self.ProcessName))
        {
            using (other)
            {
                try
                {
                    if (other.Id != self.Id && other.SessionId == self.SessionId &&
                        string.Equals(other.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                        AllowSetForegroundWindow(other.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (MainWindow is MainWindow dashboard) dashboard.StopRefreshing();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        activationListener?.Unregister(null);
        activation?.Dispose();
        if (tray is not null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Icon?.Dispose();
            tray.Dispose();
        }
        if (firstInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
}
