namespace WinMqttAgent;

public sealed class HardwareSnapshot
{
    public required IReadOnlyDictionary<string, double> Metrics { get; init; }

    public required IReadOnlyDictionary<string, SensorDefinition> DynamicSensorDefinitions { get; init; }
}
