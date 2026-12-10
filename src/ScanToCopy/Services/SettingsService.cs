using System.Text.Json;

namespace ScanToCopy.Services;

/// <summary>Cấu hình do user tự chọn, lưu lại giữa các lần mở app.</summary>
public class AppSettings
{
    /// <summary>Thư mục lưu bản sao tự động (null/rỗng = chưa chọn).</summary>
    public string? AutoSaveFolderPath { get; set; }

    /// <summary>Có tự động lưu 1 bản PDF vào AutoSaveFolderPath mỗi khi Copy/In không.</summary>
    public bool AutoSaveEnabled { get; set; }
}

/// <summary>
/// Đọc/ghi AppSettings ra file JSON tại
/// ~/Library/Application Support/ScanToCopy/settings.json (macOS).
/// </summary>
public static class SettingsService
{
    private static string SettingsFilePath
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dir = Path.Combine(home, "Library", "Application Support", "ScanToCopy");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings != null) return settings;
            }
        }
        catch
        {
            // Nếu file lỗi/hỏng, bỏ qua và dùng settings mặc định
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Lỗi lưu settings không nên làm crash app - bỏ qua âm thầm
        }
    }
}
