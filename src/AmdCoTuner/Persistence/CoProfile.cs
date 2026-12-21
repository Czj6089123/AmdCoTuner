using System.Text.Json;

namespace AmdCoTuner.Persistence;

/// <summary>CO 配置档的保存与加载。</summary>
public sealed class CoProfileData
{
    public int Version { get; set; } = 1;
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public string CpuName { get; set; } = "";
    public List<int> Offsets { get; set; } = new();
    public int PboScalar { get; set; } = 0;
    public uint FMax { get; set; } = 0;
    public int PptLimit { get; set; } = 0;
    public int TdcLimit { get; set; } = 0;
    public int EdcLimit { get; set; } = 0;
    public double Bclk { get; set; } = 0;
}

public static class CoProfile
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static void Save(CoProfileData data, string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(data, Opts));
    }

    public static CoProfileData? Load(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<CoProfileData>(File.ReadAllText(path), Opts);
    }
}
