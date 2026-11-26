using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using TaskbarInputBattery.Services;
using TaskbarInputBattery.Views;

namespace TaskbarInputBattery;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // CLI check mode for instant terminal verification: TaskbarBattery.exe --check
        if (e.Args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase) ||
                            a.Equals("--status", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            RunCliCheck(e.Args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase)));
            Shutdown(0);
            return;
        }

        _singleInstanceMutex = new Mutex(true, @"Local\TaskbarInputBattery_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        var settings = AppSettings.Load();
        var widget = new TaskbarWidgetWindow(settings);
        MainWindow = widget;
        widget.Show();
    }

    private static void RunCliCheck(bool asJson)
    {
        var scanner = new DeviceBatteryScanner();
        var snapshot = scanner.Scan(hideWiredUsb: false);

        if (asJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            return;
        }

        Console.WriteLine("=== TaskbarInputBattery Live Hardware Scan ===");
        Console.WriteLine($"Primary Keyboard : {FormatSummary(snapshot.Keyboard)}");
        Console.WriteLine($"Primary Mouse    : {FormatSummary(snapshot.Mouse)}");
        Console.WriteLine("--- All Detected External Input Endpoints ---");
        foreach (var d in snapshot.AllDetected)
        {
            string state = d.IsConnected ? "ONLINE" : "OFFLINE";
            string bat = d.BatteryPercent.HasValue
                ? (d.IsCharging ? $"{d.BatteryPercent}% (Charging)" : $"{d.BatteryPercent}%")
                : "USB Bus Power";
            Console.WriteLine($"[{state}] [{d.Category,-8}] {d.Name,-28} | {bat,-18} | {d.Transport}");
        }
    }

    private static string FormatSummary(Models.InputDeviceReading? r)
    {
        if (r is null) return "None";
        string bat = r.BatteryPercent.HasValue
            ? (r.IsCharging ? $"{r.BatteryPercent}% ⚡ Charging" : $"{r.BatteryPercent}%")
            : "USB Power";
        return $"{r.Name} -> {bat} ({r.Transport})";
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
