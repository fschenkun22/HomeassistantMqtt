using System.Text.Json;
using System.Linq;

namespace WinMqttAgent;

public sealed class ConfigManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Logger _logger;

    public ConfigManager(Logger logger)
    {
        _logger = logger;
        BaseDirectory = AppPaths.BaseDirectory;
        ConfigFilePath = Path.Combine(BaseDirectory, "config.json");
    }

    public string BaseDirectory { get; }

    public string ConfigFilePath { get; }

    public AgentConfig Load()
    {
        Directory.CreateDirectory(BaseDirectory);

        if (!File.Exists(ConfigFilePath))
        {
            var defaultConfig = CreateDefaultConfig();
            TrySaveDefaultConfig(defaultConfig, "Config file was missing.");
            return defaultConfig;
        }

        try
        {
            var json = File.ReadAllText(ConfigFilePath);
            var config = JsonSerializer.Deserialize<AgentConfig>(json, JsonOptions) ?? CreateDefaultConfig();
            var sanitized = Sanitize(config);

            var requiresSchemaUpgrade = RequiresSchemaUpgrade(json);
            if (requiresSchemaUpgrade)
            {
                Save(sanitized);
                _logger.Info("Config schema upgraded with default sensor/discovery settings.");
            }

            return sanitized;
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to load config file. Falling back to default config.", ex);
            var fallback = CreateDefaultConfig();
            TrySaveDefaultConfig(fallback, "Config file load failed.");
            return fallback;
        }
    }

    public void Save(AgentConfig config)
    {
        Directory.CreateDirectory(BaseDirectory);
        var sanitized = Sanitize(config);
        var json = JsonSerializer.Serialize(sanitized, JsonOptions);
        File.WriteAllText(ConfigFilePath, json);
    }

    private static AgentConfig CreateDefaultConfig()
    {
        var sensorMap = SensorCatalog.All
            .ToDictionary(def => def.Key, def => def.EnabledByDefault, StringComparer.OrdinalIgnoreCase);

        return new AgentConfig
        {
            MachineId = "pc1",
            Broker = "10.0.0.36",
            Port = 1883,
            Username = string.Empty,
            Password = string.Empty,
            UseTls = false,
            PublishIntervalSeconds = 2,
            EnableDiscovery = true,
            UiLanguage = "zh-CN",
            SensorPublishEnabled = sensorMap,
            DiskRatedTbwTbByModel = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            PublishedDiscoverySensorKeys = []
        };
    }

    private static AgentConfig Sanitize(AgentConfig config)
    {
        var machineId = config.MachineId?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(machineId))
        {
            machineId = Environment.MachineName.Trim().ToLowerInvariant();
        }

        machineId = string.Concat(machineId.Select(ch =>
            char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_'));

        config.MachineId = machineId;
        config.Broker = string.IsNullOrWhiteSpace(config.Broker) ? "10.0.0.36" : config.Broker.Trim();
        config.Port = config.Port is > 0 and <= 65535 ? config.Port : 1883;
        config.PublishIntervalSeconds = Math.Clamp(config.PublishIntervalSeconds, 1, 3600);
        config.Username ??= string.Empty;
        config.Password ??= string.Empty;
        config.UiLanguage = NormalizeUiLanguage(config.UiLanguage);
        config.SensorPublishEnabled ??= new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        config.DiskRatedTbwTbByModel ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        config.PublishedDiscoverySensorKeys ??= [];

        var normalizedSensorMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in SensorCatalog.All)
        {
            if (config.SensorPublishEnabled.TryGetValue(definition.Key, out var enabled))
            {
                normalizedSensorMap[definition.Key] = enabled;
            }
            else
            {
                normalizedSensorMap[definition.Key] = definition.EnabledByDefault;
            }
        }

        foreach (var pair in config.SensorPublishEnabled)
        {
            if (!normalizedSensorMap.ContainsKey(pair.Key))
            {
                normalizedSensorMap[pair.Key] = pair.Value;
            }
        }

        config.SensorPublishEnabled = normalizedSensorMap;
        config.DiskRatedTbwTbByModel = SanitizeDiskRatedTbwMap(config.DiskRatedTbwTbByModel);
        config.PublishedDiscoverySensorKeys = SanitizePublishedDiscoveryKeys(config.PublishedDiscoverySensorKeys);

        return config;
    }

    private static bool RequiresSchemaUpgrade(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            return !doc.RootElement.TryGetProperty("EnableDiscovery", out _) ||
                   !doc.RootElement.TryGetProperty("UiLanguage", out _) ||
                   !doc.RootElement.TryGetProperty("SensorPublishEnabled", out _) ||
                   !doc.RootElement.TryGetProperty("DiskRatedTbwTbByModel", out _) ||
                   !doc.RootElement.TryGetProperty("PublishedDiscoverySensorKeys", out _);
        }
        catch
        {
            return true;
        }
    }

    private static Dictionary<string, double> SanitizeDiskRatedTbwMap(
        IDictionary<string, double> source)
    {
        var normalized = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source)
        {
            var key = pair.Key?.Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (double.IsNaN(pair.Value) || double.IsInfinity(pair.Value) || pair.Value <= 0)
            {
                continue;
            }

            normalized[key] = Math.Round(pair.Value, 2);
        }

        return normalized;
    }

    private static List<string> SanitizePublishedDiscoveryKeys(IEnumerable<string> source)
    {
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in source)
        {
            var value = key?.Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            normalized.Add(value);
        }

        return normalized
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeUiLanguage(string? value)
    {
        var language = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(language))
        {
            return "zh-CN";
        }

        if (language is "zh" or "zh-cn" or "zh-hans")
        {
            return "zh-CN";
        }

        if (language is "en" or "en-us")
        {
            return "en-US";
        }

        return "zh-CN";
    }

    private void TrySaveDefaultConfig(AgentConfig config, string reason)
    {
        try
        {
            Save(config);
            _logger.Info($"{reason} Generated a default config.");
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to persist default config file.", ex);
        }
    }
}

public sealed class AgentConfig
{
    public string MachineId { get; set; } = "pc1";

    public string Broker { get; set; } = "10.0.0.36";

    public int Port { get; set; } = 1883;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public bool UseTls { get; set; }

    public int PublishIntervalSeconds { get; set; } = 2;

    public bool EnableDiscovery { get; set; } = true;

    public string UiLanguage { get; set; } = "zh-CN";

    public Dictionary<string, bool> SensorPublishEnabled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, double> DiskRatedTbwTbByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> PublishedDiscoverySensorKeys { get; set; } = [];
}
