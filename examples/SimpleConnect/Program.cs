using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Client.Options;
using MQTTnet.Protocol;

var configPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    "WinMqttAgent",
    "config.json");

if (!File.Exists(configPath))
{
    throw new FileNotFoundException($"Config file not found: {configPath}");
}

var configJson = await File.ReadAllTextAsync(configPath);
var config = JsonSerializer.Deserialize<AgentConfig>(configJson, new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true
}) ?? throw new InvalidOperationException("Failed to deserialize config.json");

var topic = $"pc/{config.MachineId}/sensor/current_time";
var payload = DateTimeOffset.Now.ToString("O");

var mqttFactory = new MqttFactory();
using var client = mqttFactory.CreateMqttClient();

var optionsBuilder = new MqttClientOptionsBuilder()
    .WithClientId($"simple-connect-{Guid.NewGuid():N}")
    .WithTcpServer(config.Broker, config.Port);

if (!string.IsNullOrWhiteSpace(config.Username))
{
    optionsBuilder.WithCredentials(config.Username, config.Password);
}

if (config.UseTls)
{
    optionsBuilder.WithTls();
}

await client.ConnectAsync(optionsBuilder.Build());

var message = new MqttApplicationMessageBuilder()
    .WithTopic(topic)
    .WithPayload(payload)
    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
    .Build();

await client.PublishAsync(message);
await client.DisconnectAsync();

Console.WriteLine($"Published topic: {topic}");
Console.WriteLine($"Payload: {payload}");

public sealed class AgentConfig
{
    public string MachineId { get; set; } = "pc1";
    public string Broker { get; set; } = string.Empty;
    public int Port { get; set; } = 1883;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool UseTls { get; set; }
}
