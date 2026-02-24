using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace WinMqttAgent;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var waitForPreviousInstance = args.Any(arg =>
            string.Equals(arg, "--wait-instance", StringComparison.OrdinalIgnoreCase));
        var acquireTimeout = waitForPreviousInstance ? TimeSpan.FromSeconds(20) : TimeSpan.Zero;
        using var instanceGuard = SingleInstanceGuard.Acquire(acquireTimeout);
        if (instanceGuard is null)
        {
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var runtime = new AgentRuntime();
        runtime.StartAsync().GetAwaiter().GetResult();
        Application.Run(runtime.TrayApp);
        runtime.StopAsync().GetAwaiter().GetResult();
    }
}

internal sealed class AgentRuntime : IDisposable
{
    private readonly Logger _logger;
    private readonly ConfigManager _configManager;
    private readonly AgentConfig _config;
    private readonly UiText _uiText;
    private readonly HardwareCollector _hardwareCollector;
    private readonly MqttService _mqttService;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _stopSync = new();
    private readonly DateTime _startedAtLocal = DateTime.Now;
    private readonly object _publishStatsSync = new();
    private readonly object _sensorSync = new();
    private readonly object _startupTaskSync = new();
    private Task? _publishLoopTask;
    private bool _stopped;
    private int _publishIntervalSeconds;
    private DateTime? _lastPublishAtLocal;
    private long _totalPublishedMetricCount;
    private Dictionary<string, double> _lastCollectedMetrics = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SensorDefinition> _dynamicSensorDefinitions = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _knownDiscoverySensorKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool? _startupTaskEnabled;
    private DateTimeOffset _startupTaskCheckedAtUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan StartupTaskStatusCacheDuration = TimeSpan.FromSeconds(15);

    public AgentRuntime()
    {
        _logger = new Logger();
        _configManager = new ConfigManager(_logger);
        _config = _configManager.Load();
        _uiText = UiText.FromConfig(_config.UiLanguage);
        _publishIntervalSeconds = _config.PublishIntervalSeconds;
        _hardwareCollector = new HardwareCollector(_logger, _config);
        _mqttService = new MqttService(_config, _logger);
        _knownDiscoverySensorKeys = new HashSet<string>(
            _config.PublishedDiscoverySensorKeys,
            StringComparer.OrdinalIgnoreCase);

        TrayApp = new TrayApp(
            getStatusSnapshot: GetStatusSnapshot,
            getSensorItems: GetSensorStatusItems,
            getLogText: GetLatestLogTailText,
            getConfigText: GetConfigText,
            getStatusText: () => _mqttService.StatusText,
            reconnectAsync: () => _mqttService.ReconnectAsync(_shutdownCts.Token),
            publishNowAsync: HandlePublishNowRequestedAsync,
            setSensorEnabledAsync: SetSensorEnabledAsync,
            publishDiscoveryNowAsync: () => PublishDiscoveryAsync(_shutdownCts.Token),
            restartAsAdminAsync: RestartAsAdministratorAsync,
            enableStartupTaskAsync: EnableStartupTaskAsync,
            disableStartupTaskAsync: DisableStartupTaskAsync,
            getStartupTaskStatusText: GetStartupTaskStatusText,
            getStartupTaskEnabled: () => GetStartupTaskEnabled(),
            uiText: _uiText,
            openConfigAction: OpenConfigFile,
            openLogDirectoryAction: OpenLogDirectory,
            exitAsync: StopAsync,
            logger: _logger);

        _mqttService.ConnectionStatusChanged += OnConnectionStatusChanged;
        _mqttService.ReconnectRequested += HandleReconnectRequestedAsync;
        _mqttService.PublishNowRequested += HandlePublishNowRequestedAsync;
        _mqttService.SetIntervalRequested += HandleSetIntervalRequestedAsync;
        _mqttService.OutboundTraffic += TrayApp.NotifyOutboundTraffic;
        _mqttService.InboundTraffic += TrayApp.NotifyInboundTraffic;
    }

    public TrayApp TrayApp { get; }

    public async Task StartAsync()
    {
        try
        {
            _logger.Info("WinMqttAgent starting.");
            await _mqttService.StartAsync(_shutdownCts.Token).ConfigureAwait(false);
            _publishLoopTask = Task.Run(() => PublishLoopAsync(_shutdownCts.Token));
        }
        catch (Exception ex)
        {
            _logger.Error("Agent startup failed.", ex);
        }
    }

    public async Task StopAsync()
    {
        lock (_stopSync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _shutdownCts.Cancel();
        }

        _logger.Info("WinMqttAgent stopping.");

        if (_publishLoopTask is not null)
        {
            try
            {
                await _publishLoopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // no-op
            }
            catch (Exception ex)
            {
                _logger.Error("Publish loop stopped with an exception.", ex);
            }
        }

        try
        {
            await _mqttService.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error("MQTT service stop failed.", ex);
        }
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _mqttService.DisposeAsync().GetAwaiter().GetResult();
        _hardwareCollector.Dispose();
        _shutdownCts.Dispose();
        _logger.Dispose();
    }

    private async Task PublishLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await PublishSnapshotAsync(cancellationToken).ConfigureAwait(false);

            var seconds = Math.Clamp(Volatile.Read(ref _publishIntervalSeconds), 1, 3600);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task PublishSnapshotAsync(CancellationToken cancellationToken)
    {
        HardwareSnapshot snapshot;
        try
        {
            snapshot = _hardwareCollector.Collect();
        }
        catch (Exception ex)
        {
            _logger.Error("Sensor collection failed.", ex);
            return;
        }

        var metrics = snapshot.Metrics;
        var definitions = snapshot.DynamicSensorDefinitions;
        var discoveryTopologyChanged = false;

        lock (_sensorSync)
        {
            _lastCollectedMetrics = new Dictionary<string, double>(metrics, StringComparer.OrdinalIgnoreCase);
            discoveryTopologyChanged = !_dynamicSensorDefinitions.Keys
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(
                    definitions.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
            _dynamicSensorDefinitions = new Dictionary<string, SensorDefinition>(definitions, StringComparer.OrdinalIgnoreCase);
        }

        var publishedCount = 0;
        foreach (var pair in metrics)
        {
            if (!IsSensorEnabled(pair.Key))
            {
                continue;
            }

            var payload = pair.Value.ToString("0.##", CultureInfo.InvariantCulture);
            await _mqttService.PublishSensorAsync(pair.Key, payload, cancellationToken).ConfigureAwait(false);
            publishedCount++;
        }

        if (publishedCount > 0)
        {
            lock (_publishStatsSync)
            {
                _lastPublishAtLocal = DateTime.Now;
                _totalPublishedMetricCount += publishedCount;
            }
        }

        if (discoveryTopologyChanged && _mqttService.IsConnected)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await PublishDiscoveryAsync(_shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error("Failed to publish discovery after disk topology change.", ex);
                }
            });
        }
    }

    private Task HandleSetIntervalRequestedAsync(int seconds)
    {
        if (seconds is < 1 or > 3600)
        {
            _logger.Warn($"Rejected set_interval: {seconds}");
            return Task.CompletedTask;
        }

        Interlocked.Exchange(ref _publishIntervalSeconds, seconds);
        _logger.Info($"Publish interval set to {seconds} seconds.");
        return Task.CompletedTask;
    }

    private async Task HandleReconnectRequestedAsync()
    {
        _logger.Info("MQTT reconnect command received.");
        await _mqttService.ReconnectAsync(_shutdownCts.Token).ConfigureAwait(false);
    }

    private async Task HandlePublishNowRequestedAsync()
    {
        _logger.Info("MQTT publish_now command received.");
        await PublishSnapshotAsync(_shutdownCts.Token).ConfigureAwait(false);
    }

    private async Task RestartAsAdministratorAsync()
    {
        try
        {
            var currentExe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(currentExe))
            {
                throw new InvalidOperationException("Failed to locate current executable path.");
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = currentExe,
                Arguments = "--wait-instance",
                UseShellExecute = true,
                Verb = "runas"
            });

            _logger.Info("Restarting as administrator.");
            await StopAsync().ConfigureAwait(true);
            TrayApp.ExitThread();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            _logger.Warn("Administrator restart was canceled by user.");
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to restart as administrator.", ex);
        }
    }

    private Task EnableStartupTaskAsync()
    {
        var currentExe = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(currentExe))
        {
            throw new InvalidOperationException("Failed to resolve executable path.");
        }

        StartupTaskManager.Enable(currentExe);
        lock (_startupTaskSync)
        {
            _startupTaskEnabled = true;
            _startupTaskCheckedAtUtc = DateTimeOffset.UtcNow;
        }

        _logger.Info($"Startup task enabled: {StartupTaskManager.TaskName}");
        return Task.CompletedTask;
    }

    private Task DisableStartupTaskAsync()
    {
        StartupTaskManager.Disable();
        lock (_startupTaskSync)
        {
            _startupTaskEnabled = false;
            _startupTaskCheckedAtUtc = DateTimeOffset.UtcNow;
        }

        _logger.Info($"Startup task disabled: {StartupTaskManager.TaskName}");
        return Task.CompletedTask;
    }

    private string GetStartupTaskStatusText()
    {
        return GetStartupTaskEnabled()
            ? _uiText.StartupStatusEnabled(StartupTaskManager.TaskName)
            : _uiText.StartupStatusDisabled(StartupTaskManager.TaskName);
    }

    private bool GetStartupTaskEnabled(bool forceRefresh = false)
    {
        lock (_startupTaskSync)
        {
            var now = DateTimeOffset.UtcNow;
            if (!forceRefresh &&
                _startupTaskEnabled is not null &&
                now - _startupTaskCheckedAtUtc <= StartupTaskStatusCacheDuration)
            {
                return _startupTaskEnabled.Value;
            }

            var enabled = StartupTaskManager.IsEnabled();
            _startupTaskEnabled = enabled;
            _startupTaskCheckedAtUtc = now;
            return enabled;
        }
    }

    private void OnConnectionStatusChanged(string status)
    {
        TrayApp.SetStatus(status);
        if (string.Equals(status, "connected", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await PublishDiscoveryAsync(_shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error("Failed to publish discovery after reconnect.", ex);
                }
            });
        }
    }

    private void OpenConfigFile()
    {
        try
        {
            if (!File.Exists(_configManager.ConfigFilePath))
            {
                _configManager.Save(_config);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "notepad.exe",
                Arguments = $"\"{_configManager.ConfigFilePath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to open config file.", ex);
        }
    }

    private void OpenLogDirectory()
    {
        try
        {
            var logDirectory = _logger.LogDirectory;
            Directory.CreateDirectory(logDirectory);

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{logDirectory}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to open log directory.", ex);
        }
    }

    private AgentStatusSnapshot GetStatusSnapshot()
    {
        DateTime? lastPublishAtLocal;
        long totalPublishedMetricCount;

        lock (_publishStatsSync)
        {
            lastPublishAtLocal = _lastPublishAtLocal;
            totalPublishedMetricCount = _totalPublishedMetricCount;
        }

        return new AgentStatusSnapshot
        {
            MachineId = _config.MachineId,
            BrokerEndpoint = $"{_config.Broker}:{_config.Port}",
            MqttStatus = _mqttService.StatusText,
            IsConnected = _mqttService.IsConnected,
            PublishIntervalSeconds = Volatile.Read(ref _publishIntervalSeconds),
            StartedAtLocal = _startedAtLocal,
            Uptime = DateTime.Now - _startedAtLocal,
            ConfigFilePath = _configManager.ConfigFilePath,
            LogDirectory = _logger.LogDirectory,
            LatestLogFilePath = GetLatestLogFilePath() ?? "N/A",
            LastPublishAtLocal = lastPublishAtLocal,
            TotalPublishedMetricCount = totalPublishedMetricCount
        };
    }

    private IReadOnlyList<SensorStatusItem> GetSensorStatusItems()
    {
        Dictionary<string, double> metrics;
        Dictionary<string, bool> enabledMap;
        Dictionary<string, SensorDefinition> definitions;
        lock (_sensorSync)
        {
            metrics = new Dictionary<string, double>(_lastCollectedMetrics, StringComparer.OrdinalIgnoreCase);
            enabledMap = new Dictionary<string, bool>(_config.SensorPublishEnabled, StringComparer.OrdinalIgnoreCase);
            definitions = GetAllSensorDefinitionsLocked();
        }

        var items = new List<SensorStatusItem>();
        var orderedDefinitions = SensorCatalog.All
            .Concat(definitions.Values.Where(def => SensorCatalog.Find(def.Key) is null)
                .OrderBy(def => def.DisplayName, StringComparer.OrdinalIgnoreCase))
            .ToList();

        foreach (var definition in orderedDefinitions)
        {
            var available = metrics.TryGetValue(definition.Key, out var value);
            var enabled = enabledMap.TryGetValue(definition.Key, out var flag) ? flag : definition.EnabledByDefault;

            items.Add(new SensorStatusItem
            {
                Key = definition.Key,
                DisplayName = definition.DisplayName,
                Unit = definition.Unit,
                Enabled = enabled,
                Available = available,
                ValueText = available ? value.ToString("0.##", CultureInfo.InvariantCulture) : "N/A"
            });
        }

        return items;
    }

    private async Task SetSensorEnabledAsync(string sensorKey, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(sensorKey))
        {
            return;
        }

        var changed = false;
        lock (_sensorSync)
        {
            if (!_config.SensorPublishEnabled.TryGetValue(sensorKey, out var current) || current != enabled)
            {
                _config.SensorPublishEnabled[sensorKey] = enabled;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        _configManager.Save(_config);
        _logger.Info($"Sensor publish switch updated: {sensorKey} = {enabled}");
        await PublishDiscoveryAsync(_shutdownCts.Token).ConfigureAwait(false);
    }

    private bool IsSensorEnabled(string sensorKey)
    {
        lock (_sensorSync)
        {
            if (_config.SensorPublishEnabled.TryGetValue(sensorKey, out var enabled))
            {
                return enabled;
            }

            if (_dynamicSensorDefinitions.TryGetValue(sensorKey, out var dynamicDefinition))
            {
                return dynamicDefinition.EnabledByDefault;
            }
        }

        var definition = SensorCatalog.Find(sensorKey);
        return definition?.EnabledByDefault ?? true;
    }

    private async Task PublishDiscoveryAsync(CancellationToken cancellationToken)
    {
        if (!_config.EnableDiscovery)
        {
            return;
        }

        IReadOnlyList<SensorDefinition> definitions;
        IReadOnlyList<string> removedKeys;
        List<string> publishedKeysSnapshot;
        lock (_sensorSync)
        {
            var allDefinitions = GetAllSensorDefinitionsLocked();
            definitions = allDefinitions.Values.ToList();
            removedKeys = _knownDiscoverySensorKeys
                .Except(allDefinitions.Keys, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _knownDiscoverySensorKeys = new HashSet<string>(allDefinitions.Keys, StringComparer.OrdinalIgnoreCase);
            publishedKeysSnapshot = _knownDiscoverySensorKeys
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        await _mqttService.PublishDiscoveryAsync(
                definitions,
                removedKeys,
                IsSensorEnabled,
                cancellationToken)
            .ConfigureAwait(false);

        var shouldSaveKeys = !_config.PublishedDiscoverySensorKeys.SequenceEqual(
            publishedKeysSnapshot,
            StringComparer.OrdinalIgnoreCase);
        if (shouldSaveKeys)
        {
            _config.PublishedDiscoverySensorKeys = publishedKeysSnapshot;
            _configManager.Save(_config);
        }

        _logger.Info("MQTT discovery published.");
    }

    private Dictionary<string, SensorDefinition> GetAllSensorDefinitionsLocked()
    {
        var definitions = SensorCatalog.All.ToDictionary(def => def.Key, def => def, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _dynamicSensorDefinitions)
        {
            definitions[pair.Key] = pair.Value;
        }

        return definitions;
    }

    private string GetConfigText()
    {
        try
        {
            if (!File.Exists(_configManager.ConfigFilePath))
            {
                return _uiText.ConfigFileMissing(_configManager.ConfigFilePath);
            }

            return ReadAllTextShared(_configManager.ConfigFilePath);
        }
        catch (Exception ex)
        {
            return _uiText.ConfigReadFailed(ex.Message);
        }
    }

    private string GetLatestLogTailText()
    {
        try
        {
            var latest = GetLatestLogFilePath();
            if (latest is null)
            {
                return _uiText.NoLogsYet;
            }

            var tailLines = ReadTailLinesShared(latest, 300)
                .Reverse()
                .ToArray();
            return string.Join(Environment.NewLine, tailLines);
        }
        catch (Exception ex)
        {
            return _uiText.LogReadFailed(ex.Message);
        }
    }

    private string? GetLatestLogFilePath()
    {
        if (!Directory.Exists(_logger.LogDirectory))
        {
            return null;
        }

        return Directory.GetFiles(_logger.LogDirectory, "winmqttagent-*.log")
            .OrderByDescending(File.GetLastWriteTime)
            .FirstOrDefault();
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static IReadOnlyList<string> ReadTailLinesShared(string path, int maxLines)
    {
        var queue = new Queue<string>(Math.Max(1, maxLines));
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        while (reader.ReadLine() is { } line)
        {
            if (queue.Count == maxLines)
            {
                queue.Dequeue();
            }

            queue.Enqueue(line);
        }

        return queue.ToArray();
    }
}

