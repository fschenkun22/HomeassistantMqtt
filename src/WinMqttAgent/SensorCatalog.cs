namespace WinMqttAgent;

public sealed class SensorDefinition
{
    public required string Key { get; init; }

    public required string DisplayName { get; init; }

    public string Unit { get; init; } = string.Empty;

    public string? DeviceClass { get; init; }

    public string StateClass { get; init; } = "measurement";

    public bool EnabledByDefault { get; init; } = true;
}

public static class SensorCatalog
{
    public static IReadOnlyList<SensorDefinition> All { get; } = new List<SensorDefinition>
    {
        new() { Key = "cpu_usage", DisplayName = "CPU Usage", Unit = "%", StateClass = "measurement" },
        new() { Key = "cpu_temp", DisplayName = "CPU Temp", Unit = "°C", DeviceClass = "temperature", StateClass = "measurement" },
        new() { Key = "memory_usage", DisplayName = "Memory Usage", Unit = "%", StateClass = "measurement" },
        new() { Key = "memory_used", DisplayName = "Memory Used", Unit = "GB", StateClass = "measurement" },
        new() { Key = "net_upload", DisplayName = "Net Upload", Unit = "MB/s", StateClass = "measurement" },
        new() { Key = "net_download", DisplayName = "Net Download", Unit = "MB/s", StateClass = "measurement" },
        new() { Key = "gpu_temp", DisplayName = "GPU Temp", Unit = "°C", DeviceClass = "temperature", StateClass = "measurement" },
        new() { Key = "mb_temp", DisplayName = "Mainboard Temp", Unit = "°C", DeviceClass = "temperature", StateClass = "measurement" },
        new() { Key = "fan_rpm", DisplayName = "Fan Speed", Unit = "RPM", StateClass = "measurement" }
    };

    public static SensorDefinition? Find(string key)
    {
        return All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public static SensorDefinition CreateDiskTemperature(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Temp",
            Unit = "°C",
            DeviceClass = "temperature",
            StateClass = "measurement"
        };
    }

    public static SensorDefinition CreateDiskLife(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Life",
            Unit = "%",
            StateClass = "measurement"
        };
    }

    public static SensorDefinition CreateDiskWritten(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Written",
            Unit = "GB",
            StateClass = "measurement",
            EnabledByDefault = false
        };
    }

    public static SensorDefinition CreateDiskRead(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Read",
            Unit = "GB",
            StateClass = "measurement",
            EnabledByDefault = false
        };
    }

    public static SensorDefinition CreateDiskTbwUsed(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} TBW Used",
            Unit = "TB",
            StateClass = "measurement",
            EnabledByDefault = true
        };
    }

    public static SensorDefinition CreateDiskTbwUsedPercent(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} TBW Used %",
            Unit = "%",
            StateClass = "measurement",
            EnabledByDefault = false
        };
    }

    public static SensorDefinition CreateDiskTbwLife(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} TBW Life",
            Unit = "%",
            StateClass = "measurement",
            EnabledByDefault = true
        };
    }

    public static SensorDefinition CreateDiskSpare(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Spare",
            Unit = "%",
            StateClass = "measurement",
            EnabledByDefault = false
        };
    }

    public static SensorDefinition CreateDiskWear(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Wear",
            Unit = "%",
            StateClass = "measurement",
            EnabledByDefault = false
        };
    }

    public static SensorDefinition CreateDiskPowerOnHours(string key, string diskLabel)
    {
        return new SensorDefinition
        {
            Key = key,
            DisplayName = $"{diskLabel} Power On Hours",
            Unit = "h",
            StateClass = "measurement",
            EnabledByDefault = false
        };
    }
}

public sealed class SensorStatusItem
{
    public required string Key { get; init; }

    public required string DisplayName { get; init; }

    public string Unit { get; init; } = string.Empty;

    public bool Enabled { get; init; }

    public bool Available { get; init; }

    public string ValueText { get; init; } = "N/A";
}
