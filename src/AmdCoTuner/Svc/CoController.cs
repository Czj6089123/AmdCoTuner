using ZenStates.Core;

namespace AmdCoTuner.Svc;

/// <summary>
/// 逐核 Curve Optimizer 读写。处理「SMU 槽位」与「物理核」的映射：
/// SMU 的 CO 槽位按 CCD 主序、包含被融合/BIOS 关闭的核心（MakeCoreMask 寻址），
/// 而 OS 可见的物理核是连续编号的，两者在存在关闭核时下标会错位。
/// </summary>
public sealed class CoController
{
    private readonly Cpu _cpu;

    public int PhysicalCoreCount { get; }
    public int CcdCount { get; }
    public int CoresPerCcd { get; }
    public int SlotCount { get; }

    private readonly bool[] _disabled;   // 每个 SMU 槽位是否被关闭
    private readonly int[] _slotToOs;    // SMU 槽位 → OS 物理核（关闭核为 -1）

    public CoController()
    {
        var svc = CpuService.Instance;
        _cpu = svc.Cpu;

        var topo = _cpu.info.topology;
        CcdCount = (int)Math.Max(1u, topo.ccds);
        // 每 CCD 的物理槽位数（含融合核）。topo.physicalCores 在有融合核时是「总槽位数」，
        // 而非 OS 可见核数，用它除以 CCD 数才能得到正确的槽位寻址步长（=8）。
        CoresPerCcd = topo.physicalCores > 0 && topo.ccds > 0
            ? (int)(topo.physicalCores / Math.Max(1u, topo.ccds))
            : (int)Math.Max(1u, topo.coresPerCcx);
        if (CoresPerCcd <= 0) CoresPerCcd = 8;

        // OS 可见的物理核数（topo.cores），UI 与 CO 数组都按它编号。
        // 切勿用 topo.physicalCores（那是含融合核的槽位数，会导致幽灵核 + 映射错位）。
        PhysicalCoreCount = (int)(topo.cores > 0 ? topo.cores : topo.physicalCores);
        SlotCount = CcdCount * CoresPerCcd;

        _disabled = new bool[SlotCount];
        for (int s = 0; s < SlotCount; s++)
        {
            int ccd = s / CoresPerCcd;
            uint map = topo.coreDisableMap != null && ccd < topo.coreDisableMap.Length
                ? topo.coreDisableMap[ccd]
                : 0;
            _disabled[s] = ((map >> (s % CoresPerCcd)) & 1) != 0;
        }

        _slotToOs = new int[SlotCount];
        int next = 0;
        for (int s = 0; s < SlotCount; s++)
            _slotToOs[s] = _disabled[s] ? -1 : next++;
    }

    public bool IsDisabled(int slot) => slot < 0 || slot >= SlotCount || _disabled[slot];

    public int SlotToOs(int slot) => slot >= 0 && slot < SlotCount ? _slotToOs[slot] : slot;

    /// <summary>OS 物理核 → SMU 槽位。</summary>
    public int OsToSlot(int osCore)
    {
        for (int s = 0; s < SlotCount; s++)
            if (_slotToOs[s] == osCore) return s;
        return osCore;
    }

    public (uint ccd, uint core) MapIndex(int slot)
        => ((uint)(slot / CoresPerCcd), (uint)(slot % CoresPerCcd));

    private static int DecodeMargin(uint raw) => (short)(raw & 0xffff);

    /// <summary>读单个槽位的 CO 值；失败返回 null（带重试）。</summary>
    public int? TryReadMargin(int slot)
    {
        lock (CpuService.IoLock)
        {
            if (IsDisabled(slot)) return null;
            var (ccd, core) = MapIndex(slot);
            uint mask = _cpu.MakeCoreMask(core, ccd, 0);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint? raw = _cpu.GetPsmMarginSingleCore(mask);
                if (raw.HasValue) return DecodeMargin(raw.Value);
            }
            return null;
        }
    }

    /// <summary>读取全部物理核（OS 连续编号）的 CO 值；失败读取为 0。</summary>
    public List<int> ReadAll()
    {
        lock (CpuService.IoLock)
        {
            var result = new List<int>(PhysicalCoreCount);
            for (int i = 0; i < PhysicalCoreCount; i++) result.Add(0);
            for (int s = 0; s < SlotCount; s++)
            {
                if (IsDisabled(s)) continue;
                int os = _slotToOs[s];
                if (os < 0 || os >= result.Count) continue;
                result[os] = TryReadMargin(s) ?? 0;
            }
            return result;
        }
    }

    /// <summary>
    /// 把 <paramref name="offsets"/>（按 OS 物理核编号）写回 SMU，逐核写后回读校验，
    /// SMU 忙碌时带指数退避重试。任一处最终仍不匹配即返回 false。
    /// </summary>
    public bool SetAll(IReadOnlyList<int> offsets)
    {
        const int polls = 3;
        const int minWaitMs = 75;
        const int maxWaitMs = 1000;
        const int coreTimeoutMs = 20_000;

        lock (CpuService.IoLock)
        {
            bool WriteVerified(int slot, int target)
            {
                var (ccd, core) = MapIndex(slot);
                uint mask = _cpu.MakeCoreMask(core, ccd, 0);
                long deadline = Environment.TickCount64 + coreTimeoutMs;
                int wait = minWaitMs;
                while (true)
                {
                    _cpu.SetPsmMarginSingleCore(mask, target);
                    for (int poll = 0; poll < polls; poll++)
                    {
                        Thread.Sleep(wait);
                        if (TryReadMargin(slot) == target) return true;
                    }
                    if (Environment.TickCount64 >= deadline) return false;
                    wait = Math.Min(wait * 2, maxWaitMs);
                }
            }

            for (int s = 0; s < SlotCount; s++)
            {
                if (IsDisabled(s)) continue;
                int os = _slotToOs[s];
                int target = os >= 0 && os < offsets.Count ? offsets[os] : 0;
                if (TryReadMargin(s) == target) continue;
                if (!WriteVerified(s, target)) return false;
            }

            // 收尾再核对一遍，避免前序核写入期间个别核漂移
            for (int s = 0; s < SlotCount; s++)
            {
                if (IsDisabled(s)) continue;
                int os = _slotToOs[s];
                int target = os >= 0 && os < offsets.Count ? offsets[os] : 0;
                if (TryReadMargin(s) != target && !WriteVerified(s, target)) return false;
            }
            return true;
        }
    }

    /// <summary>探测 CO 接口是否可用（主板锁 SMU 时不可用）。</summary>
    public bool ProbeInterface()
    {
        lock (CpuService.IoLock)
        {
            for (int s = 0; s < SlotCount; s++)
            {
                if (IsDisabled(s)) continue;
                if (TryReadMargin(s).HasValue) return true;
            }
            return false;
        }
    }
}
