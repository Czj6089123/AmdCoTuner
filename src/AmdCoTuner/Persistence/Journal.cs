using System.Text.Json;

namespace AmdCoTuner.Persistence;

/// <summary>
/// 持久化日志条目，用于「冻屏恢复」：压测中系统硬冻屏是常态，
/// 每次写 CO / 每轮压测前都把当前状态落到磁盘，重启后据此判断上一次是否正常结束，
/// 并回滚到最后一次稳定配置。
/// </summary>
public sealed class JournalEntry
{
    public int Version { get; set; } = 1;
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Phase { get; set; } = "idle";   // idle / manual / auto-tune / per-core
    public int TestedCore { get; set; } = -1;     // -1 = 全部核心；>=0 = 逐核模式正在测的核心（冻屏核心）
    public List<int> Offsets { get; set; } = new();
    public List<int> LastCleanOffsets { get; set; } = new();
    public bool Clean { get; set; } = true;       // false = 上次会话未正常结束
    public string Note { get; set; } = "";

    // 逐核调教断点续跑所需参数与进度
    public int StartingCo { get; set; } = -20;
    public int StepOnError { get; set; } = 2;
    public List<string> Algorithms { get; set; } = new();
    public List<int> CompletedOffsets { get; set; } = new(); // 已测完核心的稳定结果（含冻屏核回退前的历史）
    public List<int> FreezeCounts { get; set; } = new();     // 每核冻屏次数（用于自动跳过体质差核心）
    public int MaxBackoff { get; set; } = 3;                 // 某核累计冻屏超过此次数则自动跳过
}

public static class Journal
{
    private static readonly string Dir =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmdCoTuner");

    public static string Path => System.IO.Path.Combine(Dir, "journal.json");

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
    };

    private static readonly object WriteLock = new();

    private static void AtomicWrite(JournalEntry entry)
    {
        lock (WriteLock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = Path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(entry, Opts));
                File.Move(tmp, Path, overwrite: true);
            }
            catch { /* 磁盘写失败不应拖垮主流程 */ }
        }
    }

    public static void Write(JournalEntry entry) => AtomicWrite(entry);

    /// <summary>记录一次「开始/进行中」的调教状态（Clean=false）。</summary>
    public static void MarkInProgress(string phase, List<int> offsets, int testedCore, List<int> lastClean, string note)
    {
        AtomicWrite(new JournalEntry
        {
            Phase = phase,
            Offsets = new List<int>(offsets),
            LastCleanOffsets = new List<int>(lastClean),
            TestedCore = testedCore,
            Clean = false,
            Note = note,
        });
    }

    /// <summary>记录一次「稳定」状态（Clean=true），并把当前配置作为最后稳定点。</summary>
    public static void MarkClean(List<int> offsets, string note = "")
    {
        AtomicWrite(new JournalEntry
        {
            Phase = "idle",
            Offsets = new List<int>(offsets),
            LastCleanOffsets = new List<int>(offsets),
            TestedCore = -1,
            Clean = true,
            Note = note,
        });
    }

    /// <summary>
    /// 逐核调教中「测某核心前」立即落盘，用于冻屏后精确识别冻屏核心并断点续跑。
    /// 必须在 SetAll + 压测之前调用，这样冻屏瞬间磁盘上已经是「正在测核心 X」的最新状态。
    /// </summary>
    public static void MarkPerCoreTesting(
        List<int> offsets, int testedCore, List<int> completed,
        int startingCo, int stepOnError, List<string> algorithms, string note)
    {
        AtomicWrite(new JournalEntry
        {
            Phase = "per-core",
            Offsets = new List<int>(offsets),
            TestedCore = testedCore,
            CompletedOffsets = new List<int>(completed),
            LastCleanOffsets = new List<int>(completed),
            StartingCo = startingCo,
            StepOnError = stepOnError,
            Algorithms = new List<string>(algorithms),
            Clean = false,
            Note = note,
        });
    }

    /// <summary>逐核测前落盘（含每核冻屏次数与最大回退次数，供全自动跳过体质差核心）。</summary>
    public static void MarkPerCoreTesting(
        List<int> offsets, int testedCore, List<int> completed,
        int startingCo, int stepOnError, List<string> algorithms,
        List<int> freezeCounts, int maxBackoff, string note)
    {
        AtomicWrite(new JournalEntry
        {
            Phase = "per-core",
            Offsets = new List<int>(offsets),
            TestedCore = testedCore,
            CompletedOffsets = new List<int>(completed),
            LastCleanOffsets = new List<int>(completed),
            StartingCo = startingCo,
            StepOnError = stepOnError,
            Algorithms = new List<string>(algorithms),
            FreezeCounts = new List<int>(freezeCounts),
            MaxBackoff = maxBackoff,
            Clean = false,
            Note = note,
        });
    }

    public static JournalEntry? Read()
    {
        try
        {
            if (!File.Exists(Path)) return null;
            return JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(Path), Opts);
        }
        catch
        {
            return null;
        }
    }
}
