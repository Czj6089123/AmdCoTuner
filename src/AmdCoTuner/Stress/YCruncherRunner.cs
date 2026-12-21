using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AmdCoTuner.Stress;

public sealed class StressResult
{
    public bool Passed;
    public bool Crashed;
    public List<int> FailedLogicalCores = new();
    public int ExitCode = -1;
    public string LogTail = "";
    public bool TimedOut;
}

/// <summary>
/// 调用 y-cruncher 做 BKT / VT3 等压力测试，并解析报错核心。
/// 全核：命令行 `stress -D:s`；指定逻辑核：写配置文件 + LogicalCores 绑定。
/// </summary>
public static class YCruncherRunner
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    private static long TotalPhysicalBytes()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? (long)m.ullTotalPhys : 8L * 1024 * 1024 * 1024;
    }

    public static string FindExe()
    {
        string appDir = AppContext.BaseDirectory;
        var dirs = new List<string>();

        void AddIfExists(string path)
        {
            if (Directory.Exists(path)) dirs.Add(path);
        }

        AddIfExists(Path.Combine(appDir, "tools"));
        AddIfExists(appDir);
        AddIfExists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop)));
        AddIfExists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        AddIfExists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop"));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in dirs)
        {
            if (!seen.Add(root)) continue;
            // 先找根目录下直接匹配
            foreach (var direct in Directory.EnumerateFiles(root, "y-cruncher.exe", SearchOption.TopDirectoryOnly))
                return direct;
            // 再找一层/两层子目录（例如 y-cruncher v0.8.7.9547b/y-cruncher.exe）
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(root, "y-cruncher*", SearchOption.TopDirectoryOnly))
                {
                    foreach (var exe in Directory.EnumerateFiles(sub, "y-cruncher.exe", SearchOption.AllDirectories))
                        return exe;
                }
            }
            catch { }
        }
        throw new FileNotFoundException(
            "未找到 y-cruncher.exe。请从 https://www.numberworld.org/y-cruncher/ 下载，\n" +
            "解压后把文件夹放到程序同级的 tools 目录（如 tools\\y-cruncher\\y-cruncher.exe），\n" +
            "或放到桌面 / 下载目录后重新检测。");
    }

    /// <summary>写一个绑定逻辑核的压测配置（y-cruncher 0.8.x 格式）。</summary>
    private static string WriteStressConfig(IReadOnlyList<string> algorithms, int seconds, IReadOnlyList<int> logicalCores)
    {
        long totalRam = TotalPhysicalBytes();
        int allLogical = Math.Max(1, Environment.ProcessorCount);
        long mem = (long)(totalRam * 0.72 * logicalCores.Count / allLogical);
        long minMem = 256L * 1024 * 1024 * logicalCores.Count;
        if (mem < minMem) mem = minMem;

        long secondsTotal = (long)seconds * Math.Max(1, algorithms.Count) + 300;

        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("    Action : \"StressTest\"");
        sb.AppendLine("    StressTest : {");
        sb.AppendLine("        AllocateLocally : false");
        sb.AppendLine($"        TotalMemory : {mem}");
        sb.AppendLine($"        SecondsPerTest : {seconds}");
        sb.AppendLine($"        SecondsTotal : {secondsTotal}");
        sb.AppendLine("        StopOnError : true");
        sb.AppendLine($"        LogicalCores : [{string.Join(' ', logicalCores)}]");
        sb.AppendLine($"        Tests : [{string.Join(' ', algorithms.Select(a => $"\"{a}\""))}]");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        string dir = Path.Combine(Path.GetTempPath(), "AmdCoTuner");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "yc-stress.cfg");
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
        return path;
    }

    public static StressResult Run(
        IReadOnlyList<string> algorithms,
        int seconds,
        IReadOnlyList<int>? logicalCores,
        CancellationToken token,
        Action<string>? onLog = null)
    {
        var result = new StressResult();
        string yc = FindExe();
        string ycDir = Path.GetDirectoryName(yc)!;

        List<string> args;
        if (logicalCores is { Count: > 0 })
        {
            string cfg = WriteStressConfig(algorithms, seconds, logicalCores);
            args = new List<string> { "skip-warnings", "config", cfg };
        }
        else
        {
            args = new List<string> { "skip-warnings", "stress", $"-D:{seconds}" };
            args.AddRange(algorithms);
        }

        onLog?.Invoke($"运行: y-cruncher {string.Join(' ', args)}");

        var log = new StringBuilder();
        var failed = new SortedSet<int>();
        bool testFinished = false, crashed = false;

        // 硬超时：单轮每算法 seconds 秒，再加缓冲
        int hardTimeoutMs = Math.Max(30_000, seconds * 1000 * Math.Max(1, algorithms.Count) + 120_000);

        using var proc = new Process();
        proc.StartInfo.FileName = yc;
        foreach (var a in args) proc.StartInfo.ArgumentList.Add(a);
        proc.StartInfo.WorkingDirectory = ycDir;
        proc.StartInfo.UseShellExecute = false;
        proc.StartInfo.CreateNoWindow = true;
        proc.StartInfo.RedirectStandardOutput = true;
        proc.StartInfo.RedirectStandardError = true;
        proc.StartInfo.StandardOutputEncoding = Encoding.UTF8;
        proc.StartInfo.StandardErrorEncoding = Encoding.UTF8;

        try
        {
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (log) log.AppendLine(e.Data);
                onLog?.Invoke(e.Data);
                if (e.Data.Contains("Test Finished") || e.Data.Contains("Test finished")) testFinished = true;
                if (e.Data.Contains("has crashed", StringComparison.OrdinalIgnoreCase)) crashed = true;
                var m = Regex.Match(e.Data, @"logical\s+core\s+(\d+)", RegexOptions.IgnoreCase);
                if (m.Success) failed.Add(int.Parse(m.Groups[1].Value));
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (log) log.AppendLine(e.Data);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var sw = Stopwatch.StartNew();
            while (true)
            {
                if (token.IsCancellationRequested) { TryKill(proc); break; }
                if (failed.Count > 0 || crashed) { TryKill(proc); break; }
                if (proc.HasExited) break;
                if (sw.ElapsedMilliseconds > hardTimeoutMs)
                {
                    result.TimedOut = true;
                    TryKill(proc);
                    break;
                }
                Thread.Sleep(100);
            }

            proc.WaitForExit(5000);
            result.ExitCode = proc.HasExited ? proc.ExitCode : -1;
        }
        catch (Exception ex)
        {
            onLog?.Invoke("y-cruncher 运行失败: " + ex.Message);
            result.ExitCode = -1;
        }

        result.FailedLogicalCores = failed.ToList();
        result.Crashed = crashed;
        result.LogTail = log.Length > 800 ? log.ToString()[^800..] : log.ToString();
        result.Passed = !crashed && failed.Count == 0 && !result.TimedOut && testFinished;

        // 有些版本在正常结束时可能没有明确的 "Test Finished"，以退出码 0 + 无报错 兜底
        if (!crashed && failed.Count == 0 && !result.TimedOut && result.ExitCode == 0)
            result.Passed = true;

        return result;
    }

    private static void TryKill(Process proc)
    {
        try { proc.Kill(entireProcessTree: true); } catch { }
    }
}
