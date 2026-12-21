using AmdCoTuner.Persistence;
using AmdCoTuner.Svc;
using AmdCoTuner.Stress;

namespace AmdCoTuner.Tuning;

public sealed class TuningConfig
{
    public int StartingCo { get; set; } = -20;   // 起始负压档位
    public int StepOnError { get; set; } = 2;    // 出错时回退步长
    public int CoMin { get; set; } = -50;        // 负压下限（最激进）
    public int CoMax { get; set; } = 30;         // 上限（安全正压上限）
    public List<string> Algorithms { get; set; } = new() { "BKT", "VT3" };
    public int SecondsPerRound { get; set; } = 60;
    public int MaxBackoff { get; set; } = 3;     // 某核累计冻屏超过此次数则自动跳过（体质较差）
}

/// <summary>逐核调教断点续跑的恢复上下文。</summary>
public sealed class ResumeState
{
    public int StartCore { get; set; }                 // 从哪个核心开始测
    public List<int> Results { get; set; } = new();    // 各核当前稳定值（含未测核 0）
    public int ResumeCore { get; set; } = -1;          // 需要重测的冻屏核（-1 = 无）
    public int ResumeCo { get; set; }                  // 冻屏核重测的起始 CO
    public List<int> FreezeCounts { get; set; } = new(); // 每核冻屏次数
}

/// <summary>
/// 自动分核负压引擎。全核模式：压测报错核心回退重测；逐核模式：绑定单核找各自极限。
/// 所有状态在每步都写入 Journal，供冻屏后恢复。
/// </summary>
public sealed class AutoTuner
{
    public event Action<string>? Log;
    public event Action<List<int>>? OffsetsChanged;
    public event Action<List<int>, bool>? Completed;

    private readonly CoController _co;
    private readonly int _threadsPerCore;

    public AutoTuner(CoController co)
    {
        _co = co;
        try { _threadsPerCore = (int)Math.Max(1u, CpuService.Instance.Cpu.info.topology.threadsPerCore); }
        catch { _threadsPerCore = 2; }
    }

    private void Say(string msg) => Log?.Invoke(msg);

    private int LogicalToPhysical(int logical) => logical / _threadsPerCore;

    private void Apply(List<int> offsets, string note)
    {
        if (!_co.SetAll(offsets))
        {
            Say("警告：CO 写入回读校验未完全通过，请检查 SMU 接口是否被锁。");
        }
        Journal.MarkInProgress("auto-tune", offsets, -1, offsets, note);
        OffsetsChanged?.Invoke(new List<int>(offsets));
    }

    /// <summary>全核自动负压：起始统一负压 → 压测 → 报错核回退 → 重测，直到稳定。</summary>
    public void RunAllCore(TuningConfig cfg, CancellationToken token)
    {
        try
        {
            var offsets = Enumerable.Repeat(cfg.StartingCo, _co.PhysicalCoreCount).ToList();
            Say($"全核自动调教开始：起始 CO {cfg.StartingCo}，测试项 [{string.Join("+", cfg.Algorithms)}]，每轮 {cfg.SecondsPerRound}s");
            Apply(offsets, $"起始 CO {cfg.StartingCo}");

            int round = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                round++;
                Say($"=== 第 {round} 轮压测 ===");
                Journal.MarkInProgress("auto-tune", offsets, -1, offsets, $"第 {round} 轮压测");

                var res = YCruncherRunner.Run(cfg.Algorithms, cfg.SecondsPerRound, null, token, Say);

                if (res.Passed)
                {
                    Journal.MarkClean(offsets, $"全核稳定，共 {round} 轮");
                    Say($"✓ 全部 {round} 轮通过，当前 CO 稳定：{Format(offsets)}");
                    Completed?.Invoke(offsets, true);
                    return;
                }

                // 报错核回退
                var failedPhysical = res.FailedLogicalCores
                    .Select(LogicalToPhysical)
                    .Where(p => p >= 0 && p < offsets.Count)
                    .Distinct().OrderBy(p => p).ToList();

                if (failedPhysical.Count > 0)
                {
                    var stuck = failedPhysical.Where(p => offsets[p] >= cfg.CoMax).ToList();
                    if (stuck.Count > 0)
                    {
                        Say($"错误：核心 [{string.Join(",", stuck)}] 的 CO 已达上限 +{cfg.CoMax}，无法继续回退，原因可能不是 CO。停止。");
                        Completed?.Invoke(offsets, false);
                        return;
                    }
                    foreach (int p in failedPhysical)
                        offsets[p] = Math.Min(cfg.CoMax, offsets[p] + cfg.StepOnError);
                    Say($"报错核心 [{string.Join(",", failedPhysical)}] CO +{cfg.StepOnError}，回退后：{Format(offsets)}");
                    Apply(offsets, $"报错核回退 +{cfg.StepOnError}");
                }
                else if (res.Crashed)
                {
                    // 整机崩溃，无具体核心 → 全部回退
                    bool any = false;
                    for (int i = 0; i < offsets.Count; i++)
                        if (offsets[i] < cfg.CoMax) { offsets[i] = Math.Min(cfg.CoMax, offsets[i] + cfg.StepOnError); any = true; }
                    if (!any)
                    {
                        Say("错误：y-cruncher 崩溃但所有核心已在上限，停止。");
                        Completed?.Invoke(offsets, false);
                        return;
                    }
                    Say($"y-cruncher 崩溃（无具体核心），全部核心 CO +{cfg.StepOnError}：{Format(offsets)}");
                    Apply(offsets, $"崩溃全核回退 +{cfg.StepOnError}");
                }
                else
                {
                    Say($"y-cruncher 异常退出（code={res.ExitCode}），重试…");
                }

                token.ThrowIfCancellationRequested();
                Thread.Sleep(3000);
            }
        }
        catch (OperationCanceledException)
        {
            Say("已取消自动调教。");
            Journal.MarkInProgress("idle", _co.ReadAll(), -1, _co.ReadAll(), "用户取消");
            throw;
        }
    }

    /// <summary>
    /// 逐核精细调教：逐个核心绑定压测，找各自最激进的稳定负压。
    /// 每测一个核心前都会把「正在测哪个核 + 各核 CO + 已测核进度」立即落盘，
    /// 供冻屏后精确识别冻屏核心、回退该核并断点续跑。
    /// </summary>
    public void RunPerCore(TuningConfig cfg, CancellationToken token, ResumeState? resume = null)
    {
        try
        {
            int n = _co.PhysicalCoreCount;
            var result = resume != null && resume.Results.Count == n
                ? new List<int>(resume.Results)
                : Enumerable.Repeat(0, n).ToList();
            var freezeCounts = resume != null && resume.FreezeCounts.Count == n
                ? new List<int>(resume.FreezeCounts)
                : Enumerable.Repeat(0, n).ToList();
            int startCore = resume?.StartCore ?? 0;
            int resumeCore = resume?.ResumeCore ?? -1;
            int resumeCo = resume != null ? resume.ResumeCo : cfg.StartingCo;

            Say($"逐核精细调教开始：从核心 {startCore} 起，每核从 {cfg.StartingCo} 起测，测试项 [{string.Join("+", cfg.Algorithms)}]，每轮 {cfg.SecondsPerRound}s" +
                (resumeCore >= 0 ? $"（核心 {resumeCore} 冻屏恢复，从 CO {resumeCo} 重测）" : ""));

            for (int i = startCore; i < n; i++)
            {
                token.ThrowIfCancellationRequested();
                var logical = Enumerable.Range(0, _threadsPerCore).Select(k => i * _threadsPerCore + k).ToList();
                int test = (i == resumeCore) ? resumeCo : cfg.StartingCo;
                Say($"--- 核心 {i} ---");

                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    // 隔离测试：仅被测核设为 test，其余核置 0 避免干扰
                    var offsets = Enumerable.Repeat(0, n).ToList();
                    offsets[i] = test;

                    // ★ 冻屏恢复关键：SetAll + 压测之前立即落盘（含每核冻屏次数，供全自动跳过体质差核心）
                    Journal.MarkPerCoreTesting(offsets, i, result, cfg.StartingCo, cfg.StepOnError, cfg.Algorithms, freezeCounts, cfg.MaxBackoff, $"核心 {i} 测试 CO {test}");

                    if (!_co.SetAll(offsets)) Say("警告：CO 写入校验失败。");
                    OffsetsChanged?.Invoke(new List<int>(offsets));

                    var res = YCruncherRunner.Run(cfg.Algorithms, cfg.SecondsPerRound, logical, token, Say);

                    if (res.Passed)
                    {
                        result[i] = test;
                        Say($"核心 {i}：CO {test} 稳定通过。");
                        break;
                    }

                    if (res.FailedLogicalCores.Count > 0 || res.Crashed || res.TimedOut)
                    {
                        test = Math.Min(cfg.CoMax, test + cfg.StepOnError);
                        if (test > cfg.CoMax)
                        {
                            result[i] = 0;
                            Say($"核心 {i}：无法稳定，回退到 0。");
                            break;
                        }
                        Say($"核心 {i}：CO {test} 不稳定，回退到 {Math.Min(cfg.CoMax, test)}");
                        Thread.Sleep(2000);
                        continue;
                    }

                    // 异常退出，重试一次
                    Say($"核心 {i}：y-cruncher 异常退出（code={res.ExitCode}），重试…");
                    Thread.Sleep(2000);
                }
            }

            Journal.MarkClean(result, "逐核调教完成");
            Say($"✓ 逐核调教完成：{Format(result)}");
            Completed?.Invoke(result, true);
        }
        catch (OperationCanceledException)
        {
            Say("已取消逐核调教。");
            throw;
        }
    }

    private static string Format(List<int> o) => string.Join(", ", o);
}
