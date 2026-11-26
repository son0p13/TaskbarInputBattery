namespace TaskbarInputBattery.Models;

public enum InputCategory
{
    Keyboard,
    Mouse
}

public sealed class InputDeviceReading
{
    public required InputCategory Category { get; init; }
    public required string Name { get; init; }
    public required string Transport { get; init; }
    public required string DeviceKey { get; init; }
    public int? BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public bool IsConnected { get; init; } = true;
    public DateTime UpdatedAt { get; init; } = DateTime.Now;

    public bool HasBattery => BatteryPercent.HasValue;

    public string ShortDisplayText
    {
        get
        {
            if (!IsConnected)
                return "--";
            if (BatteryPercent.HasValue)
                return $"{Math.Clamp(BatteryPercent.Value, 0, 100)}%";
            return "USB";
        }
    }
}

public sealed class ScanSnapshot
{
    public InputDeviceReading? Keyboard { get; init; }
    public InputDeviceReading? Mouse { get; init; }
    public IReadOnlyList<InputDeviceReading> AllDetected { get; init; } = [];
    public DateTime Timestamp { get; init; } = DateTime.Now;
}
