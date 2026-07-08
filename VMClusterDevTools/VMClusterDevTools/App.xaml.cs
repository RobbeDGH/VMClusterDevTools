using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using VMClusterDevTools.Services;

namespace VMClusterDevTools
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            if (ContainsArg(e.Args, "--deploy") || ContainsArg(e.Args, "--validate") || ContainsArg(e.Args, "--help") || ContainsArg(e.Args, "-h"))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                AttachConsoleToParent();
                _ = RunCliModeAsync(e.Args);
                return;
            }

            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();
        }

        private async Task RunCliModeAsync(string[] args)
        {
            var configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            var runner = new DeployCliRunner(Console.Out);

            try
            {
                var exitCode = await runner.RunAsync(args, configPath, CancellationToken.None);
                Shutdown(exitCode);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(1);
            }
        }

        private static bool ContainsArg(string[] args, string name)
            => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        private static void AttachConsoleToParent()
        {
            AttachConsole(AttachParentProcess);
        }

        private const uint AttachParentProcess = 0xFFFFFFFF;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);
    }

}
