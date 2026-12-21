using ZenStates.Core;
using ZenStates.Core.Hardware;

namespace AmdCoTuner.Svc;

/// <summary>一次完整的实时遥测快照。</summary>
public sealed class TelemetrySnapshot
{
    public float? CpuTemp;
    public float[] CcdTemps = Array.Empty<float>();
    public double? BclkCpu;
    public double? BclkMemory;
    public string EclkMode = "-";

    public int PptLimit, TdcLimit, EdcLimit;
    public float? PptCurrent, TdcCurrent, EdcCurrent;
    public float? ThmValue, ThmLimit;
    public float? CpuVid;
    public double? FreqLimit;
    public float? SocVoltage;   // VDDCR_SOC 电压 (V)
    public float? SocCurrent;   // VDDCR_SOC 电流 (A)

    public double[] CoreFreq = Array.Empty<double>();     // MHz（实际时钟）
    public double[] CoreEffFreq = Array.Empty<double>();  // MHz（有效时钟）
    public float[] CoreVid = Array.Empty<float>();        // V
    public int[] CoOffsets = Array.Empty<int>();
}

/// <summary>
/// 实时监控读数：温度、BCLK/eCLK、PPT/TDC/EDC、VID、逐核频率/电压。
/// Power Table 布局随代际/型号略有差异，这里按 Zen4/Zen5 头部特征运行时探测。
/// </summary>
public sealed class Telemetry
{
    private sealed class PtLayout
    {
        public int PptLimitIdx, PptCurrentIdx;
        public int TdcLimitIdx, TdcCurrentIdx;
        public int ThmLimitIdx;
        public int EdcLimitIdx, EdcCurrentIdx;
        public int CpuVidIdx, CpuTelIdx;
        public int PerCoreVoltIdx = -1;
        public int PerCoreFreqIdx = -1;
        public int FreqLimitIdx = -1;
    }

    private readonly Cpu _cpu;
    private readonly CoController _co;
    private PtLayout? _layout;
    private bool _layoutProbed;

    public Telemetry(CoController co)
    {
        _cpu = CpuService.Instance.Cpu;
        _co = co;
    }

    private static bool IsVolt(float v) => v is >= 0.20f and <= 1.60f;
    private static bool IsTemp(float v) => v is >= 15f and <= 115f;
    private static bool IsFreq(float v) => v is >= 0.2f and <= 7.5f;

    public TelemetrySnapshot Snapshot()
    {
        var s = new TelemetrySnapshot();
        lock (CpuService.IoLock)
        {
            // 温度
            try { s.CpuTemp = _cpu.GetCpuTemperature(); } catch { }
            int ccds = _co.CcdCount;
            s.CcdTemps = new float[ccds];
            for (int i = 0; i < ccds; i++)
            {
                try { s.CcdTemps[i] = _cpu.GetSingleCcdTemperature((uint)i) ?? 0; } catch { }
            }

            // BCLK / eCLK
            try
            {
                var bclk = _cpu.bclk;
                s.BclkCpu = bclk.CpuBclk ?? bclk.GetBclk();
                s.BclkMemory = bclk.MemoryBclk ?? bclk.GetBclk();
                s.EclkMode = bclk.GetEclkMode() switch
                {
                    Bclk.EclkMode.SYNC => "同步 (eCLK0)",
                    Bclk.EclkMode.ASYNC => "异步 (eCLK1)",
                    _ => "-",
                };
            }
            catch { }

            // CO
            s.CoOffsets = _co.ReadAll().ToArray();

            // Power Table 遥测
            ReadPowerTable(s);
        }
        return s;
    }

    private void ReadPowerTable(TelemetrySnapshot s)
    {
        try
        {
            if (_cpu.RefreshPowerTable() != SMU.Status.OK) return;
            float[]? t = _cpu.powerTable?.Table;
            if (t == null || t.Length < 70) return;

            if (!_layoutProbed)
            {
                _layout = ProbeLayout(t, _co.PhysicalCoreCount, bclkMhz: s.BclkCpu ?? 100.0);
                _layoutProbed = true;
            }
            var lay = _layout;
            if (lay == null) return;

            if (t.Length > lay.PptLimitIdx) { s.PptLimit = (int)Math.Round(t[lay.PptLimitIdx]); s.PptCurrent = t[lay.PptCurrentIdx]; }
            if (t.Length > lay.TdcLimitIdx) { s.TdcLimit = (int)Math.Round(t[lay.TdcLimitIdx]); s.TdcCurrent = t[lay.TdcCurrentIdx]; }
            if (t.Length > lay.EdcLimitIdx) { s.EdcLimit = (int)Math.Round(t[lay.EdcLimitIdx]); s.EdcCurrent = t[lay.EdcCurrentIdx]; }
            if (t.Length > lay.ThmLimitIdx) s.ThmLimit = t[lay.ThmLimitIdx];
            if (t.Length > lay.CpuVidIdx) s.CpuVid = t[lay.CpuVidIdx];
            if (lay.FreqLimitIdx >= 0 && t.Length > lay.FreqLimitIdx)
                s.FreqLimit = t[lay.FreqLimitIdx] * 1000.0 * (_co.CcdCount > 0 ? (s.BclkCpu ?? 100.0) / 100.0 : 1.0);

            // SVI3 遥测：SOC 电压/电流（X3D 需要盯 SOC 电压）
            try
            {
                var pt = _cpu.powerTable;
                if (pt != null && pt.HasSvi3Reading(Svi3Rail.Soc, Svi3Reading.Voltage))
                    s.SocVoltage = pt.GetSvi3Reading(Svi3Rail.Soc, Svi3Reading.Voltage);
                if (pt != null && pt.HasSvi3Reading(Svi3Rail.Soc, Svi3Reading.Current))
                    s.SocCurrent = pt.GetSvi3Reading(Svi3Rail.Soc, Svi3Reading.Current);
            }
            catch { }

            int cores = _co.PhysicalCoreCount;
            double scale = s.BclkCpu is > 50 and < 200 ? (s.BclkCpu.Value / 100.0) : 1.0;

            if (lay.PerCoreVoltIdx >= 0 && lay.PerCoreVoltIdx + cores <= t.Length)
            {
                s.CoreVid = new float[cores];
                for (int k = 0; k < cores; k++)
                    if (!_co.IsDisabled(k)) s.CoreVid[k] = t[lay.PerCoreVoltIdx + k];
            }

            if (lay.PerCoreFreqIdx >= 0 && lay.PerCoreFreqIdx + 2 * cores <= t.Length)
            {
                s.CoreFreq = new double[cores];
                s.CoreEffFreq = new double[cores];
                for (int k = 0; k < cores; k++)
                {
                    if (_co.IsDisabled(k)) continue;
                    s.CoreFreq[k] = t[lay.PerCoreFreqIdx + k] * 1000.0 * scale;       // 实际时钟
                    s.CoreEffFreq[k] = t[lay.PerCoreFreqIdx + cores + k] * 1000.0;    // 有效时钟
                }
            }
        }
        catch { /* 遥测失败不影响主流程 */ }
    }

    private bool IsSlotMasked(int slot) => _co.IsDisabled(slot);

    private PtLayout? ProbeLayout(float[] t, int cores, double bclkMhz)
    {
        var lay = ProbeZen4Header(t) ?? ProbeZen3Header(t);
        if (lay == null) return null;

        float scale = bclkMhz is > 50 and < 200 ? (float)(bclkMhz / 100.0) : 1f;
        lay.PerCoreVoltIdx = ProbePerCoreVolt(t, cores, scale);
        lay.PerCoreFreqIdx = ProbePerCoreFreq(t, lay.PerCoreVoltIdx, cores, scale);
        return lay;
    }

    private PtLayout? ProbeZen4Header(float[] t)
    {
        float vidRef = t[19], pwrRef = t[20];
        if (vidRef is not (> 0.3f and < 2.0f) || pwrRef <= 0) return null;

        int baseIdx = -1;
        for (int i = 24; i + 4 < t.Length && i < 200; i++)
        {
            if (t[i] == vidRef && t[i + 3] == pwrRef && t[i + 2] > 0) { baseIdx = i; break; }
        }
        if (baseIdx < 0 || baseIdx + 16 >= t.Length) return null;

        return new PtLayout
        {
            PptLimitIdx = 2, PptCurrentIdx = 3,
            TdcLimitIdx = 8, TdcCurrentIdx = 9,
            ThmLimitIdx = 10,
            EdcLimitIdx = baseIdx + 15, EdcCurrentIdx = baseIdx + 16,
            CpuVidIdx = baseIdx, CpuTelIdx = baseIdx + 1,
            FreqLimitIdx = ProbeFreqLimit(t),
        };
    }

    private int ProbeFreqLimit(float[] t)
    {
        const int idx = 274;
        if (t.Length <= idx || t[idx] is not (>= 0.2f and <= 7.5f)) return -1;
        float capMax = 0;
        for (int i = 27; i <= 38; i++) capMax = Math.Max(capMax, t[i]);
        return capMax is >= 0.2f and <= 7.5f && t[idx] <= capMax * 1.01f ? idx : -1;
    }

    private PtLayout? ProbeZen3Header(float[] t)
    {
        if (!IsTemp(t[4]) || !IsTemp(t[5])) return null;
        if (t[10] is not (> 0.3f and < 2.0f) || t[11] is not (> 0.3f and < 2.0f)) return null;
        if (t[1] <= 0 || t[3] <= 0 || t[9] <= 0) return null;

        float vidRef = t[11];
        int baseIdx = -1;
        for (int i = 12; i + 3 < t.Length && i < 200; i++)
        {
            if (t[i] != vidRef) continue;
            float tel = t[i + 1], cur = t[i + 2], pwr = t[i + 3];
            if (tel is not (> 0.3f and < 2.0f) || cur <= 0 || pwr <= 0) continue;
            if (Math.Abs(tel * cur - pwr) <= pwr * 0.005f) { baseIdx = i; break; }
        }
        if (baseIdx < 0) return null;

        return new PtLayout
        {
            PptLimitIdx = 0, PptCurrentIdx = 1,
            TdcLimitIdx = 2, TdcCurrentIdx = 3,
            ThmLimitIdx = 4,
            EdcLimitIdx = 8, EdcCurrentIdx = 9,
            CpuVidIdx = baseIdx, CpuTelIdx = baseIdx + 1,
        };
    }

    private int ProbePerCoreVolt(float[] t, int cores, float bclkScale)
    {
        int voltOnly = -1;
        for (int i = 24; i + 2 * cores <= t.Length; i++)
        {
            bool ok = true;
            for (int k = 0; k < cores && ok; k++) ok = IsSlotMasked(k) || IsVolt(t[i + k]);
            for (int k = 0; k < cores && ok; k++) ok = IsSlotMasked(k) || IsTemp(t[i + cores + k]);
            if (!ok) continue;
            if (ProbePerCoreFreq(t, i, cores, bclkScale) >= 0) return i;
            if (voltOnly < 0 && !IsVolt(t[i - 1])) voltOnly = i;
        }
        return voltOnly;
    }

    private int ProbePerCoreFreq(float[] t, int voltIdx, int cores, float bclkScale)
    {
        if (voltIdx < 0) return -1;
        for (int seg = 2; seg <= 6; seg++)
        {
            int f = voltIdx + seg * cores;
            if (f + 2 * cores > t.Length) break;
            bool ok = true;
            for (int k = 0; k < cores && ok; k++)
            {
                if (IsSlotMasked(k)) continue;
                float freq = t[f + k], eff = t[f + cores + k];
                ok = IsFreq(freq) && eff >= -0.01f && eff <= freq * bclkScale * 1.10f;
            }
            if (ok) return f;
        }
        return -1;
    }
}
