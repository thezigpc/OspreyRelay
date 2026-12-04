using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.UI.Forms;
using OspreyRelay.UI.Service;
using OspreyRelay.UI.Services;

namespace OspreyRelay.UI;

/// <summary>Entry point shared by every edition's exe: service mode, elevated helpers, or the GUI.</summary>
public static class RelayAppHost
{
    /// <summary>
    /// Writes any unhandled error to ProgramData\&lt;product&gt;\crash.log before the process dies, so a
    /// crash is never silent (the Windows event log is the only other record). Background-task errors
    /// nobody observed are logged too; they do not end the process.
    /// </summary>
    private static void InstallCrashLog(string productId)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), productId, "crash.log");
        void Write(string kind, object? error)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{kind}] {error}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write(e.IsTerminating ? "CRASH" : "Unhandled", e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Write("Background task", e.Exception); e.SetObserved(); };
        Application.ThreadException += (_, e) =>
        {
            Write("Window error", e.Exception);
            MessageBox.Show(e.Exception.Message + "\n\nDetails were saved to " + path, "Unexpected error",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
    }

    public static async Task Run(IRelayEdition edition, string[] args)
    {
        Edition.Set(edition);
        InstallCrashLog(edition.ProductId);

        // Elevated helpers re-launched by the UI through UAC.
        if (args.Contains(WindowsServiceManager.InstallArg))
        {
            WindowsServiceManager.Install(Environment.ProcessPath!);
            return;
        }
        if (args.Contains(WindowsServiceManager.UninstallArg))
        {
            WindowsServiceManager.Uninstall();
            return;
        }
        if (args.Contains(WindowsServiceManager.StartArg))
        {
            try { WindowsServiceManager.TryStart(); } catch { }
            return;
        }
        if (args.Contains(WindowsServiceManager.StopArg))
        {
            WindowsServiceManager.TryStop();
            return;
        }

        bool serviceMode = WindowsServiceHelpers.IsWindowsService() || args.Contains("--service");
        if (serviceMode)
        {
            var host = Host.CreateDefaultBuilder(args)
                .UseWindowsService(opts => opts.ServiceName = edition.ProductId)
                .ConfigureServices(services =>
                {
                    services.AddSingleton(_ => new ConfigManager(edition.ProductId));
                    services.AddSingleton(provider =>
                        new RelayLogger(provider.GetRequiredService<ConfigManager>().GetLogPath()));
                    services.AddHostedService<RelayHostedService>();
                })
                .Build();

            await host.RunAsync();
            return;
        }

        // GUI mode: one window per edition. A second launch brings the first to the front.
        using var mutex = new Mutex(true, $@"Global\{edition.ProductId}GUI", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            var hwnd = NativeMethods.FindWindow(null, edition.ProductName);
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
                NativeMethods.SetForegroundWindow(hwnd);
            }
            return;
        }

        // ApplicationConfiguration.Initialize() is generated only in exe projects; these are its defaults.
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.Run(new MainForm());
    }
}
