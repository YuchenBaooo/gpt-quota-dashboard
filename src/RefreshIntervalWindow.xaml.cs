using System.Globalization;
using System.IO;
using System.Windows;

namespace GptQuota;

public partial class RefreshIntervalWindow : Window
{
    private static string RangeHint => $"可设置 {RefreshSettings.MinimumMinutes}–{RefreshSettings.MaximumMinutes} 分钟。";

    internal RefreshIntervalWindow(int minutes)
    {
        InitializeComponent();
        Minutes = minutes;
        MinutesInput.Text = minutes.ToString(CultureInfo.InvariantCulture);
        InputHelp.Text = RangeHint;
        ContentRendered += (_, _) =>
        {
            MinutesInput.Focus();
            MinutesInput.SelectAll();
        };
    }

    internal int Minutes { get; private set; }

    private void RestoreDefault(object sender, RoutedEventArgs e)
    {
        MinutesInput.Text = RefreshSettings.DefaultMinutes.ToString(CultureInfo.InvariantCulture);
        InputHelp.Text = RangeHint;
        MinutesInput.Focus();
        MinutesInput.SelectAll();
    }

    private void SaveInterval(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(MinutesInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) ||
            !RefreshSettings.IsValid(minutes))
        {
            InputHelp.Text = $"请输入 {RefreshSettings.MinimumMinutes}–{RefreshSettings.MaximumMinutes} 之间的整数。";
            MinutesInput.Focus();
            MinutesInput.SelectAll();
            return;
        }

        try { RefreshSettings.Save(minutes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InputHelp.Text = "暂时无法保存设置，请重试。";
            return;
        }

        Minutes = minutes;
        DialogResult = true;
    }
}
