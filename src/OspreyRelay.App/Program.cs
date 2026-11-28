using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using OspreyRelay.Core.Config;
using OspreyRelay.Core.Logging;
using OspreyRelay.App.Service;

// Elevated reinstall/uninstall triggered by the UI via runas
if (args.Contains("--installservice"))
{
    OspreyRelay.App.Services.WindowsServiceManager.Install(Environment.ProcessPath!);
    return;
}
if (args.Contains("--uninstallservice"))
{
    OspreyRelay.App.Services.WindowsServiceManager.Uninstall();
    return;
}

// Elevated start/stop triggered by the UI when it is not itself running as administrator
if (args.Contains(OspreyRelay.App.Services.WindowsServiceManager.StartArg))
{
    try { OspreyRelay.App.Services.WindowsServiceManager.TryStart(); } catch { }
    return;
}
if (args.Contains(OspreyRelay.App.Services.WindowsServiceManager.StopArg))
{
    OspreyRelay.App.Services.WindowsServiceManager.TryStop();
    return;
}

bool serviceMode = WindowsServiceHelpers.IsWindowsService() || args.Contains("--service");

if (serviceMode)
{
    var host = Host.CreateDefaultBuilder(args)
        .UseWindowsService(opts => opts.ServiceName = "OspreyRelay365")
        .ConfigureServices(services =>
        {
            services.AddSingleton<ConfigManager>();
            services.AddSingleton<RelayLogger>(provider =>
                new RelayLogger(provider.GetRequiredService<ConfigManager>().GetLogPath()));
            services.AddHostedService<RelayHostedService>();
        })
        .Build();

    await host.RunAsync();
    return;
}

// ── GUI mode — single-instance guard ─────────────────────────────────────────
// If a GUI is already open, bring it to the foreground and exit this instance.
// Named mutex survives until the process exits (or explicitly released).
// When upgrading to named-pipe IPC, send an "activate" message over the pipe here
// instead of using FindWindow.
using var mutex = new Mutex(true, @"Global\OspreyRelay365GUI", out bool isFirstInstance);
if (!isFirstInstance)
{
    var hwnd = OspreyRelay.App.NativeMethods.FindWindow(null, "Osprey Relay for M365");
    if (hwnd != IntPtr.Zero)
    {
        OspreyRelay.App.NativeMethods.ShowWindow(hwnd, OspreyRelay.App.NativeMethods.SW_RESTORE);
        OspreyRelay.App.NativeMethods.SetForegroundWindow(hwnd);
    }
    return;
}

ApplicationConfiguration.Initialize();
Application.Run(new OspreyRelay.App.Forms.MainForm());
