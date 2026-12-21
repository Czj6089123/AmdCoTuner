using AmdCoTuner.Svc;
using System.Diagnostics.Eventing.Reader;
using System.Text.Json;

namespace AmdCoTuner.Alerts;

public enum AlertLevel { Info, Warning, Critical }

public sealed class HealthAlert
{
    public AlertLevel Level { get; init; }
    public string Message { get; init; } = "";
    /// <summary>去重键（固定文本，不含动态数值），同一键只提示一次，避免每秒刷屏。</summary>
    public string Key { get; init; } = "";
}

/// <summary>告警阈值（可配置、可持久化）。</summary>
public sealed class AlertSettings
{
    public double SocLimitX3d { get; set; } = 1.25;      // X3D 的 SOC 电压安全上限
    public double SocLimitNormal { get; set; } = 1.30;   // 非 X3D 的 SOC 电压上限
    public int CoAggressiveThreshold { get; set; } = -35;// CO 低于此值视为偏激进
    public double TempWarning { get; set; } = 90;        // 温度告警阈值 (°C)
    public double StretchMinFreq { get; set; } = 4000;   // 检测时钟拉伸的最低频率 (MHz)
    public double StretchMhz { get; set; } = 250;        // freq - eff 超过此值视为拉伸 (MHz)

    private static readonly string Dir =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmdCoTuner");

    public static string FilePath => System.IO.Path.Combine(Dir, "alert-settings.json");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AlertSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AlertSettings>(File.ReadAllText(FilePath), Opts) ?? new AlertSettings();
        }
        catch { }
        return new AlertSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts));
        }
        catch { }
    }
}

/// <summary>基于实时遥测做健康度评估，输出告警列表。</summary>
public static class HealthMonitor
{
    public static List<HealthAlert> Evaluate(TelemetrySnapshot tele, IReadOnlyList<int> co, bool isX3d, AlertSettings s, bool underStress = false)
    {
        var alerts = new List<HealthAlert>();

        // 1. SOC 电压告警（X3D 尤其敏感）
        if (tele.SocVoltage is > 0)
        {
            double limit = isX3d ? s.SocLimitX3d : s.SocLimitNormal;
            if (tele.SocVoltage > limit)
                alerts.Add(new HealthAlert
                {
                    Level = AlertLevel.Critical,
                    Key = "soc",
                    Message = $"SOC 电压 {tele.SocVoltage:0.000}V 超过 {(isX3d ? "X3D " : "")}安全上限 {limit:0.000}V，可能损坏 CPU/内存控制器，请立即降压！",
                });
        }

        // 2. 温度过高
        if (tele.CpuTemp is > 0 && tele.CpuTemp > s.TempWarning)
            alerts.Add(new HealthAlert
            {
                Level = AlertLevel.Warning,
                Key = "temp",
                Message = $"CPU 温度 {tele.CpuTemp:0.0}°C 超过 {s.TempWarning:0}°C，注意散热，必要时放宽负压。",
            });

        // 3. 时钟拉伸（欠压不稳信号，仅日常使用检测；压测/调教期间拉伸属正常瞬态，跳过）
        if (!underStress)
        {
            int n = Math.Min(tele.CoreFreq.Length, tele.CoreEffFreq.Length);
            for (int i = 0; i < n; i++)
            {
                double f = tele.CoreFreq[i], eff = tele.CoreEffFreq[i];
                if (f > s.StretchMinFreq && eff > 0 && f - eff > s.StretchMhz)
                {
                    alerts.Add(new HealthAlert
                    {
                        Level = AlertLevel.Warning,
                        Key = "stretch",
                        Message = $"核心 {i} 存在时钟拉伸（频率 {f:0} / 有效 {eff:0} MHz，差 {f - eff:0} MHz），负压可能过激进、稳定性不佳。",
                    });
                    break;
                }
            }
        }

        // 4. CO 过激进
        for (int i = 0; i < co.Count; i++)
        {
            if (co[i] < s.CoAggressiveThreshold)
            {
                alerts.Add(new HealthAlert
                {
                    Level = AlertLevel.Info,
                    Key = "co",
                    Message = $"核心 {i} 的 CO={co[i]} 偏激进（≤{s.CoAggressiveThreshold}），建议 BKT/VT3 长时间验证稳定性。",
                });
                break;
            }
        }

        return alerts;
    }
}

/// <summary>检测 Windows 事件日志里新出现的 WHEA 硬件错误（欠压/超频不稳的硬信号）。</summary>
public static class WheaMonitor
{
    /// <summary>返回自 <paramref name="sinceUtc"/> 之后新出现的 WHEA 错误事件描述；失败返回空列表。</summary>
    public static List<string> Check(DateTime sinceUtc)
    {
        var result = new List<string>();
        try
        {
            const string query =
                "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (Level=1 or Level=2)]]";
            var q = new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            for (EventRecord? rec = reader.ReadEvent(); rec != null; rec = reader.ReadEvent())
            {
                if (rec.TimeCreated <= sinceUtc) break;
                result.Add($"WHEA 硬件错误 (EventID {rec.Id})，时间 {rec.TimeCreated:HH:mm:ss}");
                if (result.Count >= 5) break;
            }
        }
        catch { /* 读取事件日志可能受限，静默跳过 */ }
        return result;
    }
}
