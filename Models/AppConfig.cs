using System.Text.Json;

namespace OmronNxEipTool.Models;

public sealed class AppConfig
{
    public string PlcIp { get; set; } = "192.168.0.1";
    public int PlcPort { get; set; } = 44818;
    public int TransportModeIndex { get; set; } = 0; // 0=自动, 1=UCMM直连, 2=0x52路由封装
    public bool AutoClearOnReadFail { get; set; } = true;
    public int LastNodeNumber { get; set; } = 2;

    private static string ConfigPath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OmronNxEipTool");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "config.json");
        }
    }

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null)
                {
                    return cfg;
                }
            }
        }
        catch
        {
            // 配置文件损坏时使用默认值
        }

        return new AppConfig();
    }

    public void Save()
    {
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, options));
        }
        catch
        {
            // 忽略只读目录保存失败
        }
    }
}
