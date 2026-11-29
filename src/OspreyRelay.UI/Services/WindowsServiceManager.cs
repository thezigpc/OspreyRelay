using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;

namespace OspreyRelay.UI.Services;

public static class WindowsServiceManager
{
    // Each edition installs its own service, so editions can run side by side.
    public static string ServiceName => Edition.Current.ProductId;
    private static string ServiceDisplay => Edition.Current.ProductName;
    private static string ServiceDescription => Edition.Current.ServiceDescription;

    // Command-line switches this executable accepts when relaunched elevated.
    public const string InstallArg   = "--installservice";
    public const string UninstallArg = "--uninstallservice";
    public const string StartArg     = "--startservice";
    public const string StopArg      = "--stopservice";

    public static bool IsInstalled() =>
        ServiceController.GetServices().Any(s => s.ServiceName == ServiceName);

    public static ServiceControllerStatus? GetStatus()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status;
        }
        catch { return null; }
    }

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Install the relay as a Windows Service. Relaunches elevated if needed.</summary>
    public static void Install(string serviceExePath)
    {
        if (!IsAdministrator())
        {
            RunElevated(InstallArg, wait: false);
            return;
        }

        // The executable path must stay quoted inside binPath, or a folder name containing a
        // space (C:\Program Files\...) leaves Windows guessing where the path ends.
        RunSc("create", ServiceName,
              "binPath=", $"\"{serviceExePath}\" --service",
              "start=", "auto",
              "DisplayName=", ServiceDisplay);
        RunSc("description", ServiceName, ServiceDescription);
        // Restart automatically if the service ever crashes: after 1 min, 1 min, then every 5 min.
        RunSc("failure", ServiceName, "reset=", "86400",
              "actions=", "restart/60000/restart/60000/restart/300000");
    }

    /// <summary>Remove the Windows Service. Relaunches elevated if needed.</summary>
    public static void Uninstall()
    {
        if (!IsAdministrator())
        {
            RunElevated(UninstallArg, wait: false);
            return;
        }

        TryStop();
        RunSc("delete", ServiceName);
    }

    /// <summary>
    /// Starts the service and confirms it stays up. Windows reports a start as successful even
    /// when the service hits a startup error and stops a second later, so this waits, checks
    /// again, and reports the reason the service logged.
    /// </summary>
    /// <param name="logFilePath">relay.log — read for the reason if the service does not stay running.</param>
    public static void StartAndWait(string logFilePath)
    {
        var status = GetStatus();
        if (status == ServiceControllerStatus.Running) return;

        var startedAt = DateTime.Now;

        if (IsAdministrator())
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.StartPending)
                sc.Start();
        }
        else
        {
            // Starting a service needs administrator rights — ask through a UAC prompt.
            RunElevated(StartArg, wait: true);
        }

        // The service writes "SMTP relay listening" once it is really up, or "Service failed to
        // start: <reason>" if it is not. Go by those, not by the service status alone: a service
        // that is crashing can still read as Running for several seconds.
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(300);

            var (listening, error) = ReadStartupOutcome(logFilePath, startedAt);
            if (error != null)
                throw new InvalidOperationException("The service could not start.\n\n" + error);

            var now = GetStatus();
            if (listening && now == ServiceControllerStatus.Running) return;
            if (now == ServiceControllerStatus.Stopped && DateTime.Now - startedAt > TimeSpan.FromSeconds(5))
                break;
        }

        // No verdict in the log (for example an older service build): fall back to the status.
        if (GetStatus() == ServiceControllerStatus.Running) return;

        throw new InvalidOperationException(
            "The service did not stay running, and it did not write a reason to relay.log.\n\n" +
            "Open Event Viewer → Windows Logs → Application and look for errors from " +
            $"'{ServiceName}' or '.NET Runtime'.");
    }

    /// <summary>Start the service without waiting (used by the elevated helper invocation).</summary>
    public static void TryStart()
    {
        using var sc = new ServiceController(ServiceName);
        if (sc.Status != ServiceControllerStatus.Running &&
            sc.Status != ServiceControllerStatus.StartPending)
        {
            sc.Start();
        }
    }

    public static void TryStop()
    {
        try
        {
            if (!IsAdministrator())
            {
                var status = GetStatus();
                if (status is null or ServiceControllerStatus.Stopped) return;
                RunElevated(StopArg, wait: true);
                return;
            }

            using var sc = new ServiceController(ServiceName);
            if (sc.Status == ServiceControllerStatus.Running ||
                sc.Status == ServiceControllerStatus.Paused)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
        }
        catch { }
    }

    /// <summary>
    /// Reads what the service has logged since <paramref name="since"/>: whether it reported
    /// that it is listening, and the startup error if it reported one.
    /// </summary>
    private static (bool listening, string? error) ReadStartupOutcome(string logFilePath, DateTime since)
    {
        bool listening = false;
        try
        {
            if (!File.Exists(logFilePath)) return (false, null);

            using var fs = new FileStream(logFilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 16 * 1024), SeekOrigin.Begin);
            using var reader = new StreamReader(fs);

            // Log line format: "yyyy-MM-dd HH:mm:ss [Level  ] message" — message starts at column 30.
            foreach (var raw in reader.ReadToEnd().Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length < 31 || !DateTime.TryParse(line[..19], out var stamp)) continue;
                if (stamp < since.AddSeconds(-1)) continue;   // log timestamps have 1 s resolution

                var message = line[30..];
                const string failed = "Service failed to start: ";
                if (message.StartsWith(failed)) return (listening, message[failed.Length..]);
                if (message.StartsWith("SMTP relay listening")) listening = true;
            }
        }
        catch { }
        return (listening, null);
    }

    private static void RunSc(params string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // ArgumentList quotes each value correctly, including the quotes inside binPath.
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var p = Process.Start(psi)!;
        var out_ = p.StandardOutput.ReadToEnd().Trim();
        var err  = p.StandardError.ReadToEnd().Trim();
        p.WaitForExit();

        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"sc.exe {args[0]} failed (exit {p.ExitCode}): {err}{out_}");
    }

    /// <summary>Re-runs this executable elevated (UAC prompt) with one of the switches above.</summary>
    private static void RunElevated(string arg, bool wait)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                Arguments = arg,
                Verb = "runas",
                UseShellExecute = true
            });
            if (wait) p?.WaitForExit(30_000);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // the UAC prompt was declined
        {
            throw new InvalidOperationException(
                "Administrator approval is needed to control the Windows Service.", ex);
        }
    }
}
