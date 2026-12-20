using System.Windows;

namespace Assistant;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length != 0)
        {
            try { return Link.HoldAlias(args); }
            catch { return 1; }
        }
        using var mutex = new Mutex(true, @"Local\SBE1V1K-Assistant", out bool first);
        if (!first) { MessageBox.Show("向导已启动，请返回原窗口。"); return 1; }
        return new Application().Run(new Wizard());
    }
}
