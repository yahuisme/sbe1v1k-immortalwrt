using System.Windows;

namespace Assistant;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Smoke-test the published WPF app and its adjacent boot files without starting services.
        if (args is ["--check-bundle"])
        {
            try
            {
                Images.Load(AppContext.BaseDirectory);
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var window = new Wizard();
                window.Measure(new Size(window.MinWidth, window.MinHeight));
                window.Arrange(new Rect(0, 0, window.MinWidth, window.MinHeight));
                window.Close();
                app.Shutdown();
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args.Length != 0) return 1;
        using var mutex = new Mutex(true, @"Local\SBE1V1K-Assistant", out bool first);
        if (!first) { MessageBox.Show("向导已启动，请返回原窗口。"); return 1; }
        return new Application().Run(new Wizard());
    }
}
