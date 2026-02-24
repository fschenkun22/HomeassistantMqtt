namespace WinMqttAgent;

public sealed class AgentStatusSnapshot
{
    public string MachineId { get; init; } = string.Empty;

    public string BrokerEndpoint { get; init; } = string.Empty;

    public string MqttStatus { get; init; } = string.Empty;

    public bool IsConnected { get; init; }

    public int PublishIntervalSeconds { get; init; }

    public DateTime StartedAtLocal { get; init; }

    public TimeSpan Uptime { get; init; }

    public string ConfigFilePath { get; init; } = string.Empty;

    public string LogDirectory { get; init; } = string.Empty;

    public string LatestLogFilePath { get; init; } = string.Empty;

    public long TotalPublishedMetricCount { get; init; }

    public DateTime? LastPublishAtLocal { get; init; }
}
