using System.Security.Principal;

namespace AmdCoTuner;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // SMU / PawnIO 需要管理员权限。清单里已要求提权，这里做二次兜底检查。
        if (!IsAdministrator())
        {
            MessageBox.Show(
                "本工具需要通过 SMU 写入 Curve Optimizer，必须以管理员身份运行。\n\n" +
                "请右键本程序 → 以管理员身份运行。",
                "AmdCoTuner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Application.Run(new MainForm());
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
