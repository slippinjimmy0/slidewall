using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SlideWall;

public static class Program
{
    static Mutex? _instanceLock;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--self-test")) return Updater.SelfTest();
        string exeDir = AppContext.BaseDirectory;
        string dataDir = Arg(args, "--data") ?? Path.Combine(exeDir, "data");
        int port = int.TryParse(Arg(args, "--port"), out var p) ? p : 8080;
        bool testMode = args.Contains("--test-windows");
        bool waitForLock = args.Contains("--wait-for-lock");

        // Only one copy may run. The scheduled task tries to start it every minute; extra copies just exit.
        _instanceLock = new Mutex(false, @"Local\SlideWall.SingleInstance");
        try
        {
            if (!_instanceLock.WaitOne(waitForLock ? TimeSpan.FromSeconds(30) : TimeSpan.Zero)) return 0;
        }
        catch (AbandonedMutexException) { /* previous copy crashed; we own it now */ }

        Log.Init(Path.Combine(dataDir, "logs"));
        Log.Info($"SlideWall {Updater.CurrentText} starting (data: {dataDir}, port: {port})");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Fatal error", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("Background task error", e.Exception); e.SetObserved(); };
        CrashCheck.Start(dataDir);

        var store = Store.Load(dataDir);
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Error("Unexpected error (recovered)", e.Exception);
            e.Handled = true;
        };
        app.SessionEnding += (_, e) =>
        {
            Log.Info($"Windows is {(e.ReasonSessionEnding == System.Windows.ReasonSessionEnding.Shutdown ? "shutting down or restarting" : "signing out")}");
            CrashCheck.MarkCleanExit();
        };

        var liveData = new LiveData(store);
        var displays = new DisplayManager(store, testMode, port, liveData);
        var converter = new Converter(store, () =>
        {
            // Export slides at the widest monitor's resolution (1280–3840 px).
            int widest = displays.Monitors.Count > 0 ? displays.Monitors.Max(m => m.Width) : 1920;
            return Math.Clamp(widest, 1280, 3840);
        });

        var updater = new Updater(store, converter, Arg(args, "--update-repo"), () => Restart(args));

        app.Startup += (_, _) =>
        {
            displays.Start();
            converter.ResumePending();
            displays.Made.ResumePending();
            WebServer.Start(store, displays, converter, updater, liveData, port, () => Restart(args));
            updater.Start();
            liveData.Start();
            StartWatchdog(displays);
        };
        app.Run();
        return 0;
    }

    /// <summary>If the screen code ever freezes, kill the process so the scheduled task starts a fresh copy.</summary>
    static void StartWatchdog(DisplayManager displays)
    {
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(TimeSpan.FromSeconds(15));
                var silent = DateTime.UtcNow - displays.LastHeartbeatUtc;
                if (silent > TimeSpan.FromSeconds(90))
                {
                    Log.Error($"Display thread has been frozen for {silent.TotalSeconds:0}s; restarting");
                    Restart(Environment.GetCommandLineArgs().Skip(1).ToArray());
                }
            }
        }) { IsBackground = true, Name = "Watchdog" }.Start();
    }

    static void Restart(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var a in args.Where(a => a != "--wait-for-lock")) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--wait-for-lock");
            Process.Start(psi);
        }
        catch (Exception ex) { Log.Error("Could not start a new copy; the scheduled task will start one", ex); }
        CrashCheck.MarkCleanExit();
        Process.GetCurrentProcess().Kill();
    }

    static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
