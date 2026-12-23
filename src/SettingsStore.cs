using System.IO;
using System.Text.Json;

namespace RavenHud;

internal static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RavenHud",
        "settings.json");

    public static UserSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                UserSettings? loaded = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(SettingsPath));
                if (loaded is not null)
                    return loaded;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Не удалось прочитать настройки ({SettingsPath}); используются значения по умолчанию.", ex);
        }
        return new UserSettings();
    }

    public static void Save(UserSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLogger.LogRateLimited("settings-save", $"Не удалось сохранить настройки ({SettingsPath}).", ex);
        }
    }
}
