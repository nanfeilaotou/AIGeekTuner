using System.IO;
using System.Windows;
using AIGeekTuner.Services.Diagnostics;
using AIGeekTuner.Services.Storage;

namespace AIGeekTuner.Themes;

internal static class Appearance
{
    private static string Preference => Path.Combine(ApplicationDataPaths.Default.SettingsDirectory, "theme.txt");
    private static ResourceDictionary? _override;
    public static bool IsDark { get; private set; }

    public static void Restore()
    {
        try
        {
            if (File.Exists(Preference) && File.ReadAllText(Preference).Trim() == "Dark")
                Apply(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ExceptionLogWriter.Write(error, "Theme/restore");
        }
    }

    public static void Apply(bool dark)
    {
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var next = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/AIGeekTuner;component/Themes/{(dark ? "Dark" : "Light")}.xaml")
        };
        dictionaries.Add(next);
        if (_override != null) dictionaries.Remove(_override);
        _override = next;
        IsDark = dark;
    }

    public static async Task ToggleAsync()
    {
        Apply(!IsDark);
        try { await AtomicFileWriter.WriteTextAsync(Preference, IsDark ? "Dark" : "Light"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ExceptionLogWriter.Write(error, "Theme/save");
        }
    }
}
