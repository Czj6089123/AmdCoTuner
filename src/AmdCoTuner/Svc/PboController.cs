using ZenStates.Core;

namespace AmdCoTuner.Svc;

/// <summary>PBO 参数、FMax、BCLK/eCLK、Curve Shaper 的读写封装。</summary>
public sealed class PboController
{
    private readonly Cpu _cpu;

    public PboController()
    {
        _cpu = CpuService.Instance.Cpu;
    }

    public float GetPboScalar()
    {
        lock (CpuService.IoLock) return _cpu.GetPBOScalar();
    }

    public bool SetPboScalar(uint scalar)
    {
        lock (CpuService.IoLock) return _cpu.SetPBOScalar(scalar) == SMU.Status.OK;
    }

    public uint GetFMax()
    {
        lock (CpuService.IoLock) return _cpu.GetFMax();
    }

    /// <summary>OC Mode 状态（Zen4/5 上由 PBO Scalar 是否为 0 推断，仅供参考）。</summary>
    public bool GetOcMode()
    {
        lock (CpuService.IoLock) return _cpu.GetOcMode();
    }

    /// <summary>开启 OC Mode（幂等）。FMax / PPT / TDC / EDC 等超频类写入需要它，否则 SMU 会拒绝。</summary>
    public bool EnableOcMode()
    {
        lock (CpuService.IoLock) return _cpu.EnableOcMode() == SMU.Status.OK;
    }

    // FMax / 功率限制写入前确保 OC Mode 开启
    private void EnsureOcMode()
    {
        try { _cpu.EnableOcMode(); } catch { /* 忽略，写入结果会反映失败 */ }
    }

    public bool SetFMax(uint mhz)
    {
        lock (CpuService.IoLock)
        {
            EnsureOcMode();
            return _cpu.SetFMax(mhz);
        }
    }

    public bool SetPptLimit(uint watts)
    {
        lock (CpuService.IoLock)
        {
            EnsureOcMode();
            return _cpu.SetPPTLimit(watts) == SMU.Status.OK;
        }
    }

    public bool SetTdcLimit(uint amps)
    {
        lock (CpuService.IoLock)
        {
            EnsureOcMode();
            return _cpu.SetTDCVDDLimit(amps) == SMU.Status.OK;
        }
    }

    public bool SetEdcLimit(uint amps)
    {
        lock (CpuService.IoLock)
        {
            EnsureOcMode();
            return _cpu.SetEDCVDDLimit(amps) == SMU.Status.OK;
        }
    }

    public double? GetBclk()
    {
        lock (CpuService.IoLock) return _cpu.bclk.GetBclk();
    }

    /// <summary>设置 BCLK（仅内部时钟 / CG1_PLL 来源时生效）。</summary>
    public bool SetBclk(double mhz)
    {
        lock (CpuService.IoLock)
        {
            bool ok = _cpu.bclk.SetBclk(mhz);
            return ok;
        }
    }

    public string BclkLastStatus
    {
        get { lock (CpuService.IoLock) return _cpu.bclk.LastSetStatus ?? string.Empty; }
    }

    public bool IsCurveShaperSupported()
    {
        lock (CpuService.IoLock) return _cpu.smu.Rsmu.SMU_MSG_SetCurveShaperMargin != 0;
    }

    /// <summary>读 5×3 的 Curve Shaper 网格（行=频率段，列=低温/中温/高温）。</summary>
    public int[,] ReadCurveShaper()
    {
        var grid = new int[5, 3];
        lock (CpuService.IoLock)
        {
            uint[]? raw = _cpu.GetAllCurveShaperMargins();
            for (int t = 0; raw != null && t < 5 && t < raw.Length; t++)
            {
                grid[t, 0] = (sbyte)((raw[t] >> 8) & 0xFF);
                grid[t, 1] = (sbyte)((raw[t] >> 16) & 0xFF);
                grid[t, 2] = (sbyte)((raw[t] >> 24) & 0xFF);
            }
        }
        return grid;
    }

    public bool SetCurveShaper(int[,] grid)
    {
        lock (CpuService.IoLock)
        {
            bool ok = true;
            for (int t = 0; t < 5; t++)
            {
                if (t > 0) Thread.Sleep(2);
                var st = _cpu.SetCurveShaperMargin(grid[t, 2], grid[t, 1], grid[t, 0], t);
                if (st != SMU.Status.OK)
                {
                    Thread.Sleep(5);
                    st = _cpu.SetCurveShaperMargin(grid[t, 2], grid[t, 1], grid[t, 0], t);
                }
                if (st != SMU.Status.OK) ok = false;
            }
            return ok;
        }
    }
}
