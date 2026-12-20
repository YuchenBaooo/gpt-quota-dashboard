using System.IO;
using System.Text.Json;

namespace GptQuota;

internal static class RefreshSettings
{
    public const int DefaultMinutes = 30;
    public const int MinimumMinutes = 1;
    public const int MaximumMinutes = 1440;

    private static string FilePath => Path.Combine(UsageStore.Root, "refresh-settings.json");

    public static bool IsValid(int minutes) => minutes is >= MinimumMinutes and <= MaximumMinutes;

    public static int Load()
    {
        try
        {
            if (File.Exists(FilePath) &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(FilePath)) is { } settings &&
                IsValid(settings.RefreshIntervalMinutes))
                return settings.RefreshIntervalMinutes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return DefaultMinutes;
    }

    public static void Save(int minutes)
    {
        if (!IsValid(minutes)) throw new ArgumentOutOfRangeException(nameof(minutes));

        Directory.CreateDirectory(UsageStore.Root);
        string temporary = FilePath + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new Settings(minutes)));
        File.Move(temporary, FilePath, overwrite: true);
    }

    private sealed record Settings(int RefreshIntervalMinutes);
}
