using System.IO;
using System.Text.Json;

namespace SubGain.Audio;

public sealed class AppSettings
{
    public bool Enabled { get; set; } = true;
    public float BoostDb { get; set; } = 12.0f;
    public float CutoffHz { get; set; } = 90.0f;
    public bool LimiterEnabled { get; set; } = true;
    public string Theme { get; set; } = "dark";
    public string? SelectedDeviceId { get; set; }
    public string? LoopbackSourceDeviceId { get; set; }

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubGain", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    loaded.BoostDb = Math.Clamp(loaded.BoostDb, 0f, 30f);
                    loaded.CutoffHz = Math.Clamp(loaded.CutoffHz, 40f, 180f);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted settings file
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, options));
        }
        catch
        {
            // Ignore transient IO failures
        }
    }
}
