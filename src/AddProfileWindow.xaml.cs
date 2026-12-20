using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace GptQuota;

public partial class AddProfileWindow : Window
{
    private readonly HashSet<string> tracked;
    private readonly ChromeProfile? guide;
    private readonly DispatcherTimer discovery = new() { Interval = TimeSpan.FromSeconds(1.4) };
    private ChromeProfile[] available = [];
    private bool reading;
    private bool closed;

    internal AddProfileWindow(ChromeProfile[] profiles)
    {
        InitializeComponent();
        tracked = profiles.Select(profile => profile.Directory).ToHashSet(StringComparer.Ordinal);
        guide = profiles.FirstOrDefault();
        ContentRendered += async (_, _) => await UpdateList();
        discovery.Tick += async (_, _) => await UpdateList();
        discovery.Start();
    }

    internal ChromeProfile? Selected { get; private set; }

    private async Task UpdateList()
    {
        if (reading || closed) return;
        reading = true;
        try
        {
            var detected = (await Task.Run(ChromeProfiles.Read))
                .Where(profile => !tracked.Contains(profile.Directory)).ToArray();
            if (closed) return;
            if (!detected.SequenceEqual(available))
            {
                available = detected;
                AvailableList.ItemsSource = available;
            }
            DiscoveryText.Text = available.Length == 0 ? "新建完成后，资料会自动出现在这里。" : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            if (!closed) DiscoveryText.Text = "暂时无法读取 Chrome 资料，正在重试。";
        }
        finally { reading = false; }
    }

    private void OpenChrome(object sender, RoutedEventArgs e)
    {
        try { ChromeBrowser.OpenChromeForAdding(guide); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            DiscoveryText.Text = ex.Message;
        }
    }

    private void SelectProfile(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChromeProfile profile }) return;
        Selected = profile;
        DialogResult = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        discovery.Stop();
        closed = true;
        base.OnClosed(e);
    }
}
