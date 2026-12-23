using System.Runtime.InteropServices;
using System.Windows;
using Velopack;

namespace AndroidEmulatorPlus;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .SetArgs(args)
            .SetAppUserModelId("SysAdminDoc.AndroidEmulatorPlus")
            .Run();

        if (args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase)))
        {
            // A Windows app gets no console of its own. Unless the output goes to a file or a pipe, use the terminal's.
            if (GetFileType(GetStdHandle(StdOutput)) == 0) AttachConsole(ParentProcess);
            var code = HeadlessRunner.RunAsync(args).GetAwaiter().GetResult();
            Environment.Exit(code);
            return;
        }

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    private const int StdOutput = -11, ParentProcess = -1;

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr file);
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
}
