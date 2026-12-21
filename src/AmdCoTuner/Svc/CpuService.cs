using ZenStates.Core;

namespace AmdCoTuner.Svc;

/// <summary>
/// 持有唯一的 ZenStates-Core <see cref="Cpu"/> 实例（驱动初始化开销大、且 IODriver 是进程级），
/// 并提供一个串行化 SMU 访问的锁。
/// </summary>
public sealed class CpuService : IDisposable
{
    private static readonly object Sync = new();
    private static CpuService? _instance;

    private readonly Cpu _cpu;

    /// <summary>串行化监控与 CO/PBO 对共享 SMU mailbox 的访问。所有 SMU 读写都要持此锁。</summary>
    public static object IoLock { get; } = new();

    private CpuService(Cpu cpu) => _cpu = cpu;

    public Cpu Cpu => _cpu;

    /// <summary>PawnIO 驱动是否已安装（读注册表，不触碰设备）。</summary>
    public static bool IsPawnIoInstalled => ZenStates.Core.PawnIo.PawnIo.IsInstalled;

    public static string? PawnIoVersion => ZenStates.Core.PawnIo.PawnIo.Version?.ToString();

    /// <summary>获取共享实例；首次调用会初始化驱动并检测 CPU，可能耗时数秒。</summary>
    public static CpuService Instance
    {
        get
        {
            lock (Sync)
            {
                if (_instance != null) return _instance;

                if (!IsPawnIoInstalled)
                    throw new InvalidOperationException(
                        "未检测到 PawnIO 驱动。请先从 https://pawnio.eu/ 安装 PawnIO 驱动。");

                var cpu = new Cpu();
                _instance = new CpuService(cpu);
                return _instance;
            }
        }
    }

    public static bool IsInitialized
    {
        get { lock (Sync) return _instance != null; }
    }

    /// <summary>CPU 显示名称与代号。</summary>
    public static string Describe()
    {
        var info = Instance.Cpu.info;
        return $"{info.cpuName}  ({info.codeName}, family {info.family}, {info.topology.physicalCores} 物理核)";
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (!ReferenceEquals(_instance, this)) return;
            try { _cpu.Dispose(); } catch { /* ignore */ }
            _instance = null;
        }
    }
}
