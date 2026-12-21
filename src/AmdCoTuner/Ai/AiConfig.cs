using System.Text.Json;

namespace AmdCoTuner.Ai;

/// <summary>AI 助手配置，持久化到 %LOCALAPPDATA%\AmdCoTuner\ai-config.json。</summary>
public sealed class AiConfig
{
    public string BaseUrl { get; set; } = "http://localhost:11434/v1"; // Ollama 默认 OpenAI 兼容端点
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "qwen2.5:7b";

    private static readonly string Dir =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmdCoTuner");

    public static string Path => System.IO.Path.Combine(Dir, "ai-config.json");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AiConfig Load()
    {
        try
        {
            if (File.Exists(Path))
                return JsonSerializer.Deserialize<AiConfig>(File.ReadAllText(Path), Opts) ?? new AiConfig();
        }
        catch { }
        return new AiConfig();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Path, JsonSerializer.Serialize(this, Opts));
        }
        catch { }
    }
}
