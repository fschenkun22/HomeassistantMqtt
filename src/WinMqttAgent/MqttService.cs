using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Linq;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Client.Options;
using MQTTnet.Client.Receiving;
using MQTTnet.Protocol;

namespace WinMqttAgent;

public sealed class MqttService : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AgentConfig _config;
    private readonly Logger _logger;
    private readonly IMqttClient _client;
    private readonly IMqttClientOptions _options;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly CancellationTokenSource _internalCts = new();

    private readonly string _machineId;
    private readonly string _statusTopic;
    private readonly string _commandSubscriptionTopic;
    private volatile bool _isStopping;
    private Task? _reconnectLoopTask;

    public MqttService(AgentConfig config, Logger logger)
    {
        _config = config;
        _logger = logger;
        _machineId = config.MachineId;
        _statusTopic = $"pc/{_machineId}/status";
        _commandSubscriptionTopic = $"pc/{_machineId}/cmd/#";
        StatusText = "disconnected";

        var mqttFactory = new MqttFactory();
        _client = mqttFactory.CreateMqttClient();

        _client.UseConnectedHandler(OnConnectedAsync);
        _client.UseDisconnectedHandler(OnDisconnectedAsync);
        _client.UseApplicationMessageReceivedHandler(OnApplicationMessageReceivedAsync);

        var clientId = $"WinMqttAgent-{Environment.MachineName}-{Guid.NewGuid():N}";
        var optionsBuilder = new MqttClientOptionsBuilder()
            .WithClientId(clientId)
            .WithTcpServer(_config.Broker, _config.Port)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(20))
            .WithWillMessage(new MqttApplicationMessageBuilder()
                .WithTopic(_statusTopic)
                .WithPayload("offline")
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build());

        if (!string.IsNullOrWhiteSpace(_config.Username))
        {
            optionsBuilder.WithCredentials(_config.Username, _config.Password);
        }

        if (_config.UseTls)
        {
            optionsBuilder.WithTls();
        }

        _options = optionsBuilder.Build();
    }

    public event Func<Task>? ReconnectRequested;

    public event Func<Task>? PublishNowRequested;

    public event Func<int, Task>? SetIntervalRequested;

    public event Action<string>? ConnectionStatusChanged;

    public event Action? OutboundTraffic;

    public event Action? InboundTraffic;

    public string StatusText { get; private set; }

    public bool IsConnected => _client.IsConnected;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _isStopping = false;
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        if (_isStopping)
        {
            return;
        }

        _isStopping = true;
        _internalCts.Cancel();

        try
        {
            if (_client.IsConnected)
            {
                await PublishStatusAsync("offline", CancellationToken.None).ConfigureAwait(false);
                await _client.DisconnectAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Failed while stopping MQTT service.", ex);
        }
    }

    public async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"Disconnect before reconnect failed: {BuildErrorSummary(ex)}", ex);
        }

        await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishSensorAsync(string sensorName, string payload, CancellationToken cancellationToken)
    {
        if (!_client.IsConnected)
        {
            return;
        }

        var topic = $"pc/{_machineId}/sensor/{sensorName}";
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

        await PublishAsync(message, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishStatusAsync(string status, CancellationToken cancellationToken)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(_statusTopic)
            .WithPayload(status)
            .WithRetainFlag()
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

        await PublishAsync(message, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishDiscoveryAsync(
        IEnumerable<SensorDefinition> definitions,
        IEnumerable<string> removedKeys,
        Func<string, bool> isEnabled,
        CancellationToken cancellationToken)
    {
        foreach (var definition in definitions)
        {
            var topic = $"homeassistant/sensor/{_machineId}_{definition.Key}/config";
            var payload = isEnabled(definition.Key) ? BuildDiscoveryPayload(definition) : string.Empty;

            var message = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload)
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            await PublishAsync(message, cancellationToken).ConfigureAwait(false);
        }

        foreach (var key in removedKeys)
        {
            var topic = $"homeassistant/sensor/{_machineId}_{key}/config";
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(string.Empty)
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            await PublishAsync(message, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _internalCts.Dispose();
        _connectLock.Dispose();
        _publishLock.Dispose();
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client.IsConnected || _isStopping)
            {
                return;
            }

            SetStatus("connecting");
            await _client.ConnectAsync(_options).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // no-op
        }
        catch (Exception ex)
        {
            _logger.Warn($"MQTT initial connect failed: {BuildErrorSummary(ex)}", ex);
            SetStatus("disconnected");
            StartReconnectLoop();
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task PublishAsync(MqttApplicationMessage message, CancellationToken cancellationToken)
    {
        if (!_client.IsConnected)
        {
            return;
        }

        await _publishLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _client.PublishAsync(message).ConfigureAwait(false);
            OutboundTraffic?.Invoke();
            // Keep a cancellation check to allow quick shutdown if requested.
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // no-op
        }
        catch (Exception ex)
        {
            _logger.Warn($"MQTT publish failed for topic '{message.Topic}': {BuildErrorSummary(ex)}", ex);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task OnConnectedAsync(MQTTnet.Client.Connecting.MqttClientConnectedEventArgs _)
    {
        _logger.Info($"MQTT connected to {_config.Broker}:{_config.Port}.");
        SetStatus("connected");

        try
        {
            var topicFilter = new MqttTopicFilterBuilder()
                .WithTopic(_commandSubscriptionTopic)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            await _client.SubscribeAsync(topicFilter).ConfigureAwait(false);
            await PublishStatusAsync("online", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed during post-connect MQTT initialization.", ex);
        }
    }

    private Task OnDisconnectedAsync(MQTTnet.Client.Disconnecting.MqttClientDisconnectedEventArgs args)
    {
        if (_isStopping)
        {
            return Task.CompletedTask;
        }

        if (args.Exception is not null)
        {
            _logger.Warn($"MQTT disconnected: {BuildErrorSummary(args.Exception)}", args.Exception);
        }
        else
        {
            _logger.Warn("MQTT disconnected: unknown reason.");
        }

        SetStatus("disconnected");
        StartReconnectLoop();
        return Task.CompletedTask;
    }

    private async Task OnApplicationMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic ?? string.Empty;
        if (string.IsNullOrWhiteSpace(topic))
        {
            return;
        }

        InboundTraffic?.Invoke();

        var payload = args.ApplicationMessage.Payload is null
            ? string.Empty
            : Encoding.UTF8.GetString(args.ApplicationMessage.Payload).Trim();

        var command = topic.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        switch (command.ToLowerInvariant())
        {
            case "reconnect":
                await InvokeEventAsync(ReconnectRequested).ConfigureAwait(false);
                break;

            case "publish_now":
                await InvokeEventAsync(PublishNowRequested).ConfigureAwait(false);
                break;

            case "set_interval":
                if (!TryParseInterval(payload, out var intervalSeconds))
                {
                    _logger.Warn($"Ignored invalid set_interval payload: '{payload}'.");
                    break;
                }

                await InvokeEventAsync(SetIntervalRequested, intervalSeconds).ConfigureAwait(false);
                break;

            default:
                _logger.Warn($"Ignored unknown MQTT command '{command}'.");
                break;
        }
    }

    private void StartReconnectLoop()
    {
        if (_isStopping)
        {
            return;
        }

        if (_reconnectLoopTask is { IsCompleted: false })
        {
            return;
        }

        _reconnectLoopTask = Task.Run(ReconnectLoopAsync);
    }

    private async Task ReconnectLoopAsync()
    {
        var delaySeconds = 3;

        while (!_isStopping && !_internalCts.IsCancellationRequested)
        {
            if (_client.IsConnected)
            {
                return;
            }

            try
            {
                _logger.Info($"MQTT reconnect in {delaySeconds} seconds.");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _internalCts.Token).ConfigureAwait(false);
                await ConnectAsync(_internalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Warn($"MQTT reconnect attempt failed: {BuildErrorSummary(ex)}", ex);
            }

            delaySeconds = Math.Min(delaySeconds * 2, 60);
        }
    }

    private void SetStatus(string status)
    {
        StatusText = status;
        ConnectionStatusChanged?.Invoke(status);
    }

    private static string BuildErrorSummary(Exception ex)
    {
        var parts = new List<string>();
        Exception? current = ex;

        while (current is not null)
        {
            var item = $"{current.GetType().Name}: {current.Message}";
            if (current is SocketException socketEx)
            {
                item += $" (SocketError={socketEx.SocketErrorCode}, Native={socketEx.NativeErrorCode})";
            }

            parts.Add(item);
            current = current.InnerException;
        }

        return string.Join(" | ", parts.Distinct(StringComparer.Ordinal));
    }

    private string BuildDiscoveryPayload(SensorDefinition definition)
    {
        var uniqueId = $"{_machineId}_{definition.Key}";
        var machineLabel = _machineId.ToUpperInvariant();

        var payload = new Dictionary<string, object?>
        {
            ["name"] = $"{machineLabel} {definition.DisplayName}",
            ["unique_id"] = uniqueId,
            ["state_topic"] = $"pc/{_machineId}/sensor/{definition.Key}",
            ["unit_of_measurement"] = string.IsNullOrWhiteSpace(definition.Unit) ? null : definition.Unit,
            ["state_class"] = definition.StateClass,
            ["availability_topic"] = _statusTopic,
            ["payload_available"] = "online",
            ["payload_not_available"] = "offline",
            ["device_class"] = definition.DeviceClass,
            ["device"] = new Dictionary<string, object?>
            {
                ["identifiers"] = new[] { $"pc_{_machineId}" },
                ["name"] = $"PC {machineLabel}",
                ["manufacturer"] = "WinMqttAgent",
                ["model"] = "Windows 11",
                ["sw_version"] = "1.0.0"
            }
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private static bool TryParseInterval(string payload, out int intervalSeconds)
    {
        intervalSeconds = 0;

        if (int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plainValue))
        {
            intervalSeconds = plainValue;
            return plainValue is >= 1 and <= 3600;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement.TryGetProperty("seconds", out var secondsElement) &&
                secondsElement.TryGetInt32(out var jsonValue))
            {
                intervalSeconds = jsonValue;
                return jsonValue is >= 1 and <= 3600;
            }
        }
        catch
        {
            // Ignore JSON parse failures.
        }

        return false;
    }

    private static async Task InvokeEventAsync(Func<Task>? handler)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var callback in handler.GetInvocationList().Cast<Func<Task>>())
        {
            await callback().ConfigureAwait(false);
        }
    }

    private static async Task InvokeEventAsync(Func<int, Task>? handler, int value)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var callback in handler.GetInvocationList().Cast<Func<int, Task>>())
        {
            await callback(value).ConfigureAwait(false);
        }
    }
}
