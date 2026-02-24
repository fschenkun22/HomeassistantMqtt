using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;

namespace WinMqttAgent;

public sealed class HardwareCollector : IDisposable
{
    private readonly Logger _logger;
    private readonly Computer _computer;
    private readonly Dictionary<string, double> _diskRatedTbwTbByModel;
    private readonly object _collectSync = new();
    private readonly object _networkSync = new();

    private bool _hasNetworkSample;
    private ulong _lastBytesSent;
    private ulong _lastBytesReceived;
    private DateTimeOffset _lastNetworkSampleTime;
    private bool _temperatureDiagnosticsLogged;
    private bool _acpiFallbackLogged;
    private bool _diskDiagnosticsLogged;
    private bool _diskMetadataQueryErrorLogged;
    private DateTimeOffset _diskMetadataLoadedAtUtc = DateTimeOffset.MinValue;
    private List<DiskWmiMetadata> _diskMetadataCache = [];
    private static readonly TimeSpan DiskMetadataCacheDuration = TimeSpan.FromMinutes(5);
    private bool _diskReliabilityQueryErrorLogged;
    private DateTimeOffset _diskReliabilityLoadedAtUtc = DateTimeOffset.MinValue;
    private Dictionary<int, DiskReliabilityCounter> _diskReliabilityCache = new();
    private static readonly TimeSpan DiskReliabilityCacheDuration = TimeSpan.FromMinutes(1);
    private bool _diskSensorDiagnosticsLogged;
    private bool _diskReliabilityDiagnosticsLogged;
    private bool _diskSmartWmiQueryErrorLogged;
    private bool _diskSmartWmiDiagnosticsLogged;
    private bool _diskTbwRuleDiagnosticsLogged;
    private DateTimeOffset _diskSmartWmiLoadedAtUtc = DateTimeOffset.MinValue;
    private Dictionary<int, DiskSmartWmiFallback> _diskSmartWmiCache = new();
    private static readonly TimeSpan DiskSmartWmiCacheDuration = TimeSpan.FromMinutes(1);

    public HardwareCollector(Logger logger, AgentConfig config)
    {
        _logger = logger;
        _diskRatedTbwTbByModel = config.DiskRatedTbwTbByModel
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && pair.Value > 0)
            .ToDictionary(
                pair => pair.Key.Trim(),
                pair => pair.Value,
                StringComparer.OrdinalIgnoreCase);
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = true
        };

        _computer.Open();
    }

    public HardwareSnapshot Collect()
    {
        lock (_collectSync)
        {
            var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var dynamicDefinitions = new Dictionary<string, SensorDefinition>(StringComparer.OrdinalIgnoreCase);

            try
            {
                UpdateHardware();
                var allSensors = GetAllSensors();

                AddCpuUsage(metrics, allSensors);
                AddCpuTemperature(metrics, allSensors);
                AddMemoryUsage(metrics);
                AddNetworkThroughput(metrics);
                AddOptionalMetrics(metrics, allSensors);
                AddDiskMetrics(metrics, dynamicDefinitions);
                LogTemperatureDiagnosticsIfNeeded(metrics, allSensors);
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to collect sensor values.", ex);
            }

            return new HardwareSnapshot
            {
                Metrics = metrics,
                DynamicSensorDefinitions = dynamicDefinitions
            };
        }
    }

    public void Dispose()
    {
        _computer.Close();
    }

    private void UpdateHardware()
    {
        foreach (var hardware in _computer.Hardware)
        {
            UpdateHardwareRecursive(hardware);
        }
    }

    private static void UpdateHardwareRecursive(IHardware hardware)
    {
        hardware.Update();
        foreach (var subHardware in hardware.SubHardware)
        {
            UpdateHardwareRecursive(subHardware);
        }
    }

    private void AddCpuUsage(IDictionary<string, double> metrics, IReadOnlyList<(IHardware Hardware, ISensor Sensor)> allSensors)
    {
        var values = new List<float>();

        foreach (var item in allSensors.Where(item => item.Hardware.HardwareType == HardwareType.Cpu))
        {
            var sensor = item.Sensor;
            if (sensor.SensorType != SensorType.Load || sensor.Value is null)
            {
                continue;
            }

            if (sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase) ||
                sensor.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase))
            {
                values.Add(sensor.Value.Value);
            }
        }

        if (values.Count > 0)
        {
            metrics["cpu_usage"] = Math.Round(values.Average(), 2);
        }
    }

    private void AddCpuTemperature(IDictionary<string, double> metrics, IReadOnlyList<(IHardware Hardware, ISensor Sensor)> allSensors)
    {
        var temperatures = allSensors
            .Where(item => item.Sensor.SensorType == SensorType.Temperature && item.Sensor.Value is not null)
            .ToList();

        var packageCandidates = temperatures
            .Where(item =>
                item.Hardware.HardwareType == HardwareType.Cpu &&
                ContainsAny(item.Sensor.Name, "Package", "Tctl", "Tdie", "CPU"))
            .Select(item => item.Sensor.Value!.Value)
            .ToList();

        if (packageCandidates.Count > 0)
        {
            metrics["cpu_temp"] = Math.Round(packageCandidates.Average(), 2);
            return;
        }

        var cpuHardwareCandidates = temperatures
            .Where(item => item.Hardware.HardwareType == HardwareType.Cpu)
            .Select(item => item.Sensor.Value!.Value)
            .ToList();

        if (cpuHardwareCandidates.Count > 0)
        {
            metrics["cpu_temp"] = Math.Round(cpuHardwareCandidates.Average(), 2);
            return;
        }

        var fallbackCandidates = temperatures
            .Where(item =>
                !IsGpuSensor(item) &&
                ContainsAny(item.Sensor.Name, "CPU", "Package", "Tctl", "Tdie", "SYSTIN", "TMPIN"))
            .Select(item => item.Sensor.Value!.Value)
            .ToList();

        if (fallbackCandidates.Count > 0)
        {
            metrics["cpu_temp"] = Math.Round(fallbackCandidates.Average(), 2);
            return;
        }

        if (TryReadAcpiThermalZoneAverage(out var acpiTemp))
        {
            metrics["cpu_temp"] = Math.Round(acpiTemp, 2);
        }
    }

    private static void AddMemoryUsage(IDictionary<string, double> metrics)
    {
        var memory = new MemoryStatusEx();
        if (!GlobalMemoryStatusEx(memory) || memory.ullTotalPhys == 0)
        {
            return;
        }

        var usedBytes = memory.ullTotalPhys - memory.ullAvailPhys;
        var usagePercent = usedBytes * 100.0 / memory.ullTotalPhys;
        var usedGb = usedBytes / (1024.0 * 1024.0 * 1024.0);

        metrics["memory_usage"] = Math.Round(usagePercent, 2);
        metrics["memory_used"] = Math.Round(usedGb, 2);
    }

    private void AddNetworkThroughput(IDictionary<string, double> metrics)
    {
        ulong currentBytesSent = 0;
        ulong currentBytesReceived = 0;

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                networkInterface.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            try
            {
                var stats = networkInterface.GetIPv4Statistics();
                currentBytesSent += (ulong)stats.BytesSent;
                currentBytesReceived += (ulong)stats.BytesReceived;
            }
            catch
            {
                // Ignore interfaces that fail to report counters.
            }
        }

        lock (_networkSync)
        {
            var now = DateTimeOffset.UtcNow;
            if (_hasNetworkSample)
            {
                var elapsedSeconds = (now - _lastNetworkSampleTime).TotalSeconds;
                if (elapsedSeconds > 0)
                {
                    var sentDelta = currentBytesSent >= _lastBytesSent ? currentBytesSent - _lastBytesSent : 0;
                    var recvDelta = currentBytesReceived >= _lastBytesReceived ? currentBytesReceived - _lastBytesReceived : 0;
                    const double bytesPerMegabyte = 1024d * 1024d;

                    metrics["net_upload"] = Math.Round(sentDelta / elapsedSeconds / bytesPerMegabyte, 2);
                    metrics["net_download"] = Math.Round(recvDelta / elapsedSeconds / bytesPerMegabyte, 2);
                }
            }
            else
            {
                metrics["net_upload"] = 0;
                metrics["net_download"] = 0;
            }

            _lastBytesSent = currentBytesSent;
            _lastBytesReceived = currentBytesReceived;
            _lastNetworkSampleTime = now;
            _hasNetworkSample = true;
        }
    }

    private void AddOptionalMetrics(IDictionary<string, double> metrics, IReadOnlyList<(IHardware Hardware, ISensor Sensor)> allSensors)
    {
        var fanRpm = allSensors
            .Where(item => item.Sensor.SensorType == SensorType.Fan && item.Sensor.Value is not null)
            .Select(item => item.Sensor.Value!.Value)
            .ToList();

        var gpuTemps = allSensors
            .Where(item =>
                item.Sensor.SensorType == SensorType.Temperature &&
                item.Sensor.Value is not null &&
                IsGpuSensor(item))
            .Select(item => item.Sensor.Value!.Value)
            .ToList();

        var motherboardTemps = allSensors
            .Where(item =>
                item.Sensor.SensorType == SensorType.Temperature &&
                item.Sensor.Value is not null &&
                IsMainboardSensor(item))
            .Select(item => item.Sensor.Value!.Value)
            .ToList();

        if (gpuTemps.Count > 0)
        {
            metrics["gpu_temp"] = Math.Round(gpuTemps.Average(), 2);
        }

        if (motherboardTemps.Count > 0)
        {
            metrics["mb_temp"] = Math.Round(motherboardTemps.Average(), 2);
        }
        else if (TryReadAcpiThermalZoneAverage(out var acpiTemp))
        {
            metrics["mb_temp"] = Math.Round(acpiTemp, 2);
        }

        if (fanRpm.Count > 0)
        {
            metrics["fan_rpm"] = Math.Round(fanRpm.Average(), 0);
        }
    }

    private static IEnumerable<(IHardware Hardware, ISensor Sensor)> EnumerateSensors(IHardware hardware)
    {
        foreach (var sensor in hardware.Sensors)
        {
            yield return (hardware, sensor);
        }

        foreach (var sub in hardware.SubHardware)
        {
            foreach (var sensor in EnumerateSensors(sub))
            {
                yield return sensor;
            }
        }
    }

    private IReadOnlyList<(IHardware Hardware, ISensor Sensor)> GetAllSensors()
    {
        return _computer.Hardware
            .SelectMany(EnumerateSensors)
            .ToList();
    }

    private void AddDiskMetrics(
        IDictionary<string, double> metrics,
        IDictionary<string, SensorDefinition> definitions)
    {
        var diskMetadata = GetDiskMetadata();
        var diskReliability = GetDiskReliabilityCounters();
        var diskSmartWmi = GetDiskSmartWmiFallbackByDiskIndex(diskMetadata);
        var claimedMetadataIndexes = new HashSet<int>();
        var diagnostics = new List<string>();

        var storageGroups = GetStorageHardwares()
            .GroupBy(hardware => BuildDiskId(hardware), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (storageGroups.Count == 0 && diskSmartWmi.Count > 0)
        {
            AddDiskMetricsFromSmartFallback(metrics, definitions, diskMetadata, diskSmartWmi);
            return;
        }

        foreach (var group in storageGroups)
        {
            var diskHardware = group.First();
            var diskId = BuildDiskId(diskHardware);
            var hasDiskIndex = TryExtractDiskIndex(diskHardware, out var parsedIndex);
            if (hasDiskIndex)
            {
                claimedMetadataIndexes.Add(parsedIndex);
            }

            var diskLabel = BuildDiskLabel(diskHardware, diskId, diskMetadata, claimedMetadataIndexes);
            if (!hasDiskIndex &&
                TryClaimMetadataIndexByModel(diskHardware.Name, diskLabel, diskMetadata, claimedMetadataIndexes, out var matchedIndex))
            {
                claimedMetadataIndexes.Add(matchedIndex);
            }
            var sensors = EnumerateSensors(diskHardware)
                .Select(item => item.Sensor)
                .ToList();

            var tempKey = $"disk_{diskId}_temp";
            definitions[tempKey] = SensorCatalog.CreateDiskTemperature(tempKey, diskLabel);

            var temperatures = sensors
                .Where(sensor => sensor.SensorType == SensorType.Temperature && sensor.Value is not null)
                .Select(sensor => sensor.Value!.Value)
                .Where(value => value is > -30 and < 130)
                .ToList();

            if (temperatures.Count > 0)
            {
                metrics[tempKey] = Math.Round(temperatures.Average(), 2);
            }
            else if (hasDiskIndex &&
                     diskReliability.TryGetValue(parsedIndex, out var reliabilityCounter) &&
                     reliabilityCounter.Temperature is > -30 and < 130)
            {
                metrics[tempKey] = Math.Round(reliabilityCounter.Temperature.Value, 2);
            }
            else if (hasDiskIndex &&
                     diskSmartWmi.TryGetValue(parsedIndex, out var smartTemp) &&
                     smartTemp.TemperatureCelsius is > -30 and < 130)
            {
                metrics[tempKey] = Math.Round(smartTemp.TemperatureCelsius.Value, 2);
            }

            var lifeKey = $"disk_{diskId}_life";
            definitions[lifeKey] = SensorCatalog.CreateDiskLife(lifeKey, diskLabel);

            var spareKey = $"disk_{diskId}_spare";
            double? sparePercent = null;
            var hasSpareThreshold = TrySelectDiskSpareThreshold(sensors, out var spareThreshold, out _);
            if (TrySelectDiskSpare(sensors, out var selectedSparePercent, out _))
            {
                sparePercent = selectedSparePercent;
                var treatAsInvalidSpare = selectedSparePercent <= 0 &&
                                          hasSpareThreshold &&
                                          spareThreshold >= 101;
                if (!treatAsInvalidSpare)
                {
                    AddMetric(metrics, definitions, spareKey, selectedSparePercent, SensorCatalog.CreateDiskSpare(spareKey, diskLabel));
                }
                else
                {
                    sparePercent = null;
                }
            }
            if (sparePercent is null &&
                hasDiskIndex &&
                diskSmartWmi.TryGetValue(parsedIndex, out var smartSpare) &&
                smartSpare.AvailableSpare is >= 0 and <= 100)
            {
                sparePercent = smartSpare.AvailableSpare.Value;
                AddMetric(metrics, definitions, spareKey, smartSpare.AvailableSpare.Value, SensorCatalog.CreateDiskSpare(spareKey, diskLabel));
            }

            var wearKey = $"disk_{diskId}_wear";
            double? wearPercent = null;
            if (TrySelectDiskWear(sensors, out var selectedWearPercent, out _))
            {
                wearPercent = selectedWearPercent;
                AddMetric(metrics, definitions, wearKey, selectedWearPercent, SensorCatalog.CreateDiskWear(wearKey, diskLabel));
            }
            else if (hasDiskIndex &&
                     diskReliability.TryGetValue(parsedIndex, out var reliabilityWear) &&
                     reliabilityWear.Wear is >= 0 and <= 100)
            {
                wearPercent = reliabilityWear.Wear.Value;
                AddMetric(metrics, definitions, wearKey, reliabilityWear.Wear.Value, SensorCatalog.CreateDiskWear(wearKey, diskLabel));
            }
            else if (hasDiskIndex &&
                     diskSmartWmi.TryGetValue(parsedIndex, out var smartWear) &&
                     smartWear.PercentageUsed is >= 0 and <= 100)
            {
                wearPercent = smartWear.PercentageUsed.Value;
                AddMetric(metrics, definitions, wearKey, smartWear.PercentageUsed.Value, SensorCatalog.CreateDiskWear(wearKey, diskLabel));
            }

            var powerOnHoursKey = $"disk_{diskId}_power_on_hours";
            double? selectedPowerOnHours = null;
            if (TrySelectPowerOnHours(sensors, out var powerOnHours, out _))
            {
                selectedPowerOnHours = powerOnHours;
            }
            if (hasDiskIndex &&
                diskReliability.TryGetValue(parsedIndex, out var reliabilityPoh) &&
                reliabilityPoh.PowerOnHours is >= 0 &&
                (selectedPowerOnHours is null || selectedPowerOnHours <= 0))
            {
                selectedPowerOnHours = reliabilityPoh.PowerOnHours.Value;
            }
            if (hasDiskIndex &&
                diskSmartWmi.TryGetValue(parsedIndex, out var smartPoh) &&
                smartPoh.PowerOnHours is >= 0 &&
                (selectedPowerOnHours is null || selectedPowerOnHours <= 0))
            {
                selectedPowerOnHours = smartPoh.PowerOnHours.Value;
            }

            if (selectedPowerOnHours is not null)
            {
                AddMetric(metrics, definitions, powerOnHoursKey, selectedPowerOnHours.Value, SensorCatalog.CreateDiskPowerOnHours(powerOnHoursKey, diskLabel));
            }

            string? lifeSource = null;
            if (TrySelectDiskLife(sensors, out var lifePercent, out lifeSource))
            {
                metrics[lifeKey] = Math.Round(lifePercent, 2);
            }
            else if (wearPercent is >= 0 and <= 100)
            {
                metrics[lifeKey] = Math.Round(100 - wearPercent.Value, 2);
                lifeSource = "Derived from Wear";
            }
            else if (hasDiskIndex &&
                     diskReliability.TryGetValue(parsedIndex, out var reliabilityLife) &&
                     reliabilityLife.Wear is >= 0 and <= 100)
            {
                // MSFT_StorageReliabilityCounter.Wear is used percentage.
                metrics[lifeKey] = Math.Round(100 - reliabilityLife.Wear!.Value, 2);
                lifeSource = "MSFT_StorageReliabilityCounter.Wear";
            }
            else if (hasDiskIndex &&
                     diskSmartWmi.TryGetValue(parsedIndex, out var smartLife) &&
                     smartLife.LifeRemaining is >= 0 and <= 100)
            {
                metrics[lifeKey] = Math.Round(smartLife.LifeRemaining.Value, 2);
                lifeSource = "MSStorageDriver_FailurePredictData";
            }
            else if (sparePercent is > 0 and <= 100)
            {
                // Last fallback: some NVMe devices expose only spare/health percentage.
                metrics[lifeKey] = Math.Round(sparePercent.Value, 2);
                lifeSource = "Derived from Available Spare";
            }

            var totalWrittenValues = sensors
                .Where(sensor =>
                    sensor.Value is not null &&
                    sensor.SensorType == SensorType.Data &&
                    ContainsAny(sensor.Name, "Total Bytes Written", "Host Writes", "Data Units Written", "NAND Writes"))
                .Select(sensor => sensor.Value!.Value)
                .ToList();

            double? writtenGb = null;
            if (totalWrittenValues.Count > 0)
            {
                writtenGb = totalWrittenValues.Max();
            }
            else if (hasDiskIndex &&
                     diskSmartWmi.TryGetValue(parsedIndex, out var smartWritten) &&
                     smartWritten.DataUnitsWritten is > 0)
            {
                writtenGb = ConvertNvmeDataUnitsToGigabytes(smartWritten.DataUnitsWritten.Value);
            }

            if (writtenGb is not null)
            {
                var key = $"disk_{diskId}_written";
                AddMetric(metrics, definitions, key, writtenGb.Value, SensorCatalog.CreateDiskWritten(key, diskLabel));

                var tbwKey = $"disk_{diskId}_tbw_used";
                var tbwUsedTb = writtenGb.Value / 1024.0;
                AddMetric(
                    metrics,
                    definitions,
                    tbwKey,
                    tbwUsedTb,
                    SensorCatalog.CreateDiskTbwUsed(tbwKey, diskLabel));

                var ratedTbwTb = ResolveDiskRatedTbwTb(diskLabel, diskHardware.Name);
                if (ratedTbwTb is > 0)
                {
                    var usedPercent = tbwUsedTb * 100.0 / ratedTbwTb.Value;

                    var tbwUsedPercentKey = $"disk_{diskId}_tbw_used_pct";
                    AddMetric(
                        metrics,
                        definitions,
                        tbwUsedPercentKey,
                        usedPercent,
                        SensorCatalog.CreateDiskTbwUsedPercent(tbwUsedPercentKey, diskLabel));

                    var tbwLifeKey = $"disk_{diskId}_tbw_life";
                    AddMetric(
                        metrics,
                        definitions,
                        tbwLifeKey,
                        Math.Clamp(100.0 - usedPercent, 0.0, 100.0),
                        SensorCatalog.CreateDiskTbwLife(tbwLifeKey, diskLabel));
                }
            }

            var totalReadValues = sensors
                .Where(sensor =>
                    sensor.Value is not null &&
                    sensor.SensorType == SensorType.Data &&
                    ContainsAny(sensor.Name, "Total Bytes Read", "Host Reads", "Data Units Read"))
                .Select(sensor => sensor.Value!.Value)
                .ToList();

            if (totalReadValues.Count > 0)
            {
                var key = $"disk_{diskId}_read";
                AddMetric(metrics, definitions, key, totalReadValues.Max(), SensorCatalog.CreateDiskRead(key, diskLabel));
            }

            if (!_diskDiagnosticsLogged)
            {
                var lifeText = metrics.TryGetValue(lifeKey, out var lifeValue)
                    ? lifeValue.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                    : "N/A";
                var tempText = metrics.TryGetValue(tempKey, out var tempValue)
                    ? tempValue.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                    : "N/A";
                var safeName = NormalizeDiskName(diskHardware.Name);
                diagnostics.Add($"{diskId}: name='{safeName}', label='{diskLabel}', temp={tempText}, life={lifeText}, life_src='{lifeSource ?? "none"}'");
            }

            if (!_diskSensorDiagnosticsLogged)
            {
                var sensorDump = sensors
                    .Select(sensor =>
                    {
                        var value = sensor.Value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null";
                        return $"{sensor.Name}<{sensor.SensorType}>={value}";
                    })
                    .ToList();
                _logger.Info($"Disk sensor dump [{diskId}]: {string.Join(" | ", sensorDump)}");
            }
        }

        if (!_diskDiagnosticsLogged && diagnostics.Count > 0)
        {
            _logger.Info($"Disk diagnostics: {string.Join(" | ", diagnostics)}");
            _diskDiagnosticsLogged = true;
        }

        if (!_diskSensorDiagnosticsLogged && diagnostics.Count > 0)
        {
            _diskSensorDiagnosticsLogged = true;
        }

        if (diskSmartWmi.Count > 0)
        {
            var missingSmartDisks = diskSmartWmi
                .Where(pair => !claimedMetadataIndexes.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            if (missingSmartDisks.Count > 0)
            {
                _logger.Info($"Disk fallback supplement from WMI SMART: {string.Join(",", missingSmartDisks.Keys.OrderBy(index => index))}");
                AddDiskMetricsFromSmartFallback(metrics, definitions, diskMetadata, missingSmartDisks);
            }
        }
    }

    private void AddDiskMetricsFromSmartFallback(
        IDictionary<string, double> metrics,
        IDictionary<string, SensorDefinition> definitions,
        IReadOnlyList<DiskWmiMetadata> diskMetadata,
        IReadOnlyDictionary<int, DiskSmartWmiFallback> diskSmartWmi)
    {
        foreach (var pair in diskSmartWmi.OrderBy(item => item.Key))
        {
            var diskIndex = pair.Key;
            var smart = pair.Value;

            var diskId = $"wmi_{diskIndex}";
            var model = diskMetadata.FirstOrDefault(item => item.Index == diskIndex)?.Model;
            var diskLabel = string.IsNullOrWhiteSpace(model) ? $"Disk #{diskIndex}" : $"Disk {model}";

            var tempKey = $"disk_{diskId}_temp";
            definitions[tempKey] = SensorCatalog.CreateDiskTemperature(tempKey, diskLabel);
            if (smart.TemperatureCelsius is > -30 and < 130)
            {
                metrics[tempKey] = Math.Round(smart.TemperatureCelsius.Value, 2);
            }

            var lifeKey = $"disk_{diskId}_life";
            definitions[lifeKey] = SensorCatalog.CreateDiskLife(lifeKey, diskLabel);

            if (smart.LifeRemaining is >= 0 and <= 100)
            {
                metrics[lifeKey] = Math.Round(smart.LifeRemaining.Value, 2);
            }
            else if (smart.PercentageUsed is >= 0 and <= 100)
            {
                metrics[lifeKey] = Math.Round(100.0 - smart.PercentageUsed.Value, 2);
            }
            else if (smart.AvailableSpare is >= 0 and <= 100)
            {
                metrics[lifeKey] = Math.Round(smart.AvailableSpare.Value, 2);
            }

            if (smart.AvailableSpare is >= 0 and <= 100)
            {
                var spareKey = $"disk_{diskId}_spare";
                AddMetric(metrics, definitions, spareKey, smart.AvailableSpare.Value, SensorCatalog.CreateDiskSpare(spareKey, diskLabel));
            }

            if (smart.PercentageUsed is >= 0 and <= 100)
            {
                var wearKey = $"disk_{diskId}_wear";
                AddMetric(metrics, definitions, wearKey, smart.PercentageUsed.Value, SensorCatalog.CreateDiskWear(wearKey, diskLabel));
            }

            if (smart.PowerOnHours is >= 0)
            {
                var powerOnHoursKey = $"disk_{diskId}_power_on_hours";
                AddMetric(metrics, definitions, powerOnHoursKey, smart.PowerOnHours.Value, SensorCatalog.CreateDiskPowerOnHours(powerOnHoursKey, diskLabel));
            }

            if (smart.DataUnitsWritten is > 0)
            {
                var writtenGb = ConvertNvmeDataUnitsToGigabytes(smart.DataUnitsWritten.Value);

                var writtenKey = $"disk_{diskId}_written";
                AddMetric(metrics, definitions, writtenKey, writtenGb, SensorCatalog.CreateDiskWritten(writtenKey, diskLabel));

                var tbwKey = $"disk_{diskId}_tbw_used";
                var tbwUsedTb = writtenGb / 1024.0;
                AddMetric(metrics, definitions, tbwKey, tbwUsedTb, SensorCatalog.CreateDiskTbwUsed(tbwKey, diskLabel));

                var ratedTbwTb = ResolveDiskRatedTbwTb(diskLabel, model ?? string.Empty);
                if (ratedTbwTb is > 0)
                {
                    var usedPercent = tbwUsedTb * 100.0 / ratedTbwTb.Value;

                    var tbwUsedPercentKey = $"disk_{diskId}_tbw_used_pct";
                    AddMetric(
                        metrics,
                        definitions,
                        tbwUsedPercentKey,
                        usedPercent,
                        SensorCatalog.CreateDiskTbwUsedPercent(tbwUsedPercentKey, diskLabel));

                    var tbwLifeKey = $"disk_{diskId}_tbw_life";
                    AddMetric(
                        metrics,
                        definitions,
                        tbwLifeKey,
                        Math.Clamp(100.0 - usedPercent, 0.0, 100.0),
                        SensorCatalog.CreateDiskTbwLife(tbwLifeKey, diskLabel));
                }
            }
        }
    }

    private static void AddMetric(
        IDictionary<string, double> metrics,
        IDictionary<string, SensorDefinition> definitions,
        string key,
        double value,
        SensorDefinition definition)
    {
        metrics[key] = Math.Round(value, 2);
        definitions[key] = definition;
    }

    private IReadOnlyList<IHardware> GetStorageHardwares()
    {
        var allStorage = _computer.Hardware
            .SelectMany(EnumerateHardwares)
            .Where(hardware => hardware.HardwareType == HardwareType.Storage)
            .ToList();

        var indexedCandidates = allStorage
            .Where(hardware => TryExtractDiskIndex(hardware, out _))
            .ToList();

        var leafCandidates = allStorage
            .Where(hardware => !hardware.SubHardware.Any(sub => sub.HardwareType == HardwareType.Storage))
            .ToList();

        if (indexedCandidates.Count > 0)
        {
            return indexedCandidates
                .Concat(leafCandidates)
                .DistinctBy(hardware => hardware.Identifier?.ToString() ?? hardware.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (leafCandidates.Count > 0)
        {
            return leafCandidates;
        }

        return allStorage;
    }

    private static IEnumerable<IHardware> EnumerateHardwares(IHardware hardware)
    {
        yield return hardware;
        foreach (var sub in hardware.SubHardware)
        {
            foreach (var nested in EnumerateHardwares(sub))
            {
                yield return nested;
            }
        }
    }

    private static string BuildDiskId(IHardware hardware)
    {
        var rawIdentifier = hardware.Identifier?.ToString() ?? hardware.Name;
        var normalized = NormalizeKeyToken(rawIdentifier);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            normalized = "unknown";
        }

        return normalized;
    }

    private static bool TrySelectDiskLife(
        IReadOnlyList<ISensor> sensors,
        out double lifePercent,
        out string? source)
    {
        lifePercent = 0;
        source = null;

        var candidates = new List<DiskLifeCandidate>();
        foreach (var sensor in sensors)
        {
            if (sensor.Value is null)
            {
                continue;
            }

            if (sensor.SensorType != SensorType.Level && sensor.SensorType != SensorType.Load)
            {
                continue;
            }

            var rawValue = sensor.Value.Value;
            if (rawValue is < 0 or > 255)
            {
                continue;
            }

            if (!TryClassifyLifeSensor(sensor.Name, out var metricType, out var confidence))
            {
                continue;
            }

            double remaining;
            if (metricType == DiskLifeMetricType.Used)
            {
                if (rawValue > 100)
                {
                    continue;
                }

                remaining = 100 - rawValue;
            }
            else
            {
                if (rawValue <= 100)
                {
                    remaining = rawValue;
                }
                else if (rawValue <= 110)
                {
                    // Some controllers report slightly above 100 for fresh disks.
                    remaining = 100;
                }
                else
                {
                    continue;
                }
            }

            remaining = Math.Clamp(remaining, 0, 100);
            candidates.Add(new DiskLifeCandidate(sensor.Name, remaining, confidence));
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        var bestConfidence = candidates.Max(item => item.Confidence);
        var best = candidates
            .Where(item => item.Confidence == bestConfidence)
            .OrderByDescending(item => item.RemainingPercent)
            .First();

        if (best.RemainingPercent <= 0 && best.Confidence < 90)
        {
            return false;
        }

        lifePercent = best.RemainingPercent;
        source = best.SensorName;
        return true;
    }

    private static bool TryClassifyLifeSensor(
        string sensorName,
        out DiskLifeMetricType metricType,
        out int confidence)
    {
        metricType = DiskLifeMetricType.Remaining;
        confidence = 0;

        if (ContainsAny(sensorName, "Percentage Used", "Percent Used", "Life Used", "Used Endurance", "Media Wearout", "Wearout"))
        {
            metricType = DiskLifeMetricType.Used;
            confidence = 100;
            return true;
        }

        if (ContainsAny(sensorName, "Wear Leveling", "Wear Level", "Wear"))
        {
            metricType = DiskLifeMetricType.Used;
            confidence = 85;
            return true;
        }

        if (ContainsAny(sensorName, "Remaining Life", "Life Remaining", "SSD Life Left"))
        {
            metricType = DiskLifeMetricType.Remaining;
            confidence = 95;
            return true;
        }

        if (ContainsAny(sensorName, "Health"))
        {
            metricType = DiskLifeMetricType.Remaining;
            confidence = 80;
            return true;
        }

        if (ContainsAny(sensorName, "Life", "Remaining"))
        {
            metricType = DiskLifeMetricType.Remaining;
            confidence = 70;
            return true;
        }

        return false;
    }

    private static string BuildDiskLabel(
        IHardware hardware,
        string fallbackId,
        IReadOnlyList<DiskWmiMetadata> diskMetadata,
        ISet<int> claimedMetadataIndexes)
    {
        var hardwareName = NormalizeDiskName(hardware.Name);
        if (!IsGenericDiskName(hardwareName))
        {
            return $"Disk {hardwareName}";
        }

        if (TryExtractDiskIndex(hardware, out var diskIndex))
        {
            var indexMatch = diskMetadata.FirstOrDefault(item => item.Index == diskIndex && !string.IsNullOrWhiteSpace(item.Model));
            if (indexMatch is not null)
            {
                claimedMetadataIndexes.Add(indexMatch.Index);
                return $"Disk {indexMatch.Model}";
            }
        }

        var firstUnclaimed = diskMetadata
            .FirstOrDefault(item => !claimedMetadataIndexes.Contains(item.Index) && !string.IsNullOrWhiteSpace(item.Model));
        if (firstUnclaimed is not null)
        {
            claimedMetadataIndexes.Add(firstUnclaimed.Index);
            return $"Disk {firstUnclaimed.Model}";
        }

        var label = TryExtractDiskIndex(hardware, out var fallbackIndex)
            ? $"#{fallbackIndex}"
            : fallbackId.ToUpperInvariant();
        return $"Disk {label}";
    }

    private static bool TryClaimMetadataIndexByModel(
        string hardwareName,
        string diskLabel,
        IReadOnlyList<DiskWmiMetadata> diskMetadata,
        ISet<int> claimedMetadataIndexes,
        out int index)
    {
        index = -1;

        var candidates = new[]
        {
            TrimDiskLabelPrefix(NormalizeDiskName(hardwareName)),
            TrimDiskLabelPrefix(NormalizeDiskName(diskLabel))
        };

        foreach (var item in diskMetadata.OrderBy(entry => entry.Index))
        {
            if (claimedMetadataIndexes.Contains(item.Index) || string.IsNullOrWhiteSpace(item.Model))
            {
                continue;
            }

            var model = TrimDiskLabelPrefix(NormalizeDiskName(item.Model));
            if (string.IsNullOrWhiteSpace(model))
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                if (candidate.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                    candidate.Contains(model, StringComparison.OrdinalIgnoreCase) ||
                    model.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    index = item.Index;
                    return true;
                }
            }
        }

        return false;
    }

    private static string TrimDiskLabelPrefix(string value)
    {
        if (value.StartsWith("Disk ", StringComparison.OrdinalIgnoreCase))
        {
            return value[5..].Trim();
        }

        return value;
    }

    private IReadOnlyList<DiskWmiMetadata> GetDiskMetadata()
    {
        var now = DateTimeOffset.UtcNow;
        if (_diskMetadataCache.Count > 0 && now - _diskMetadataLoadedAtUtc <= DiskMetadataCacheDuration)
        {
            return _diskMetadataCache;
        }

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Index, Model, PNPDeviceID FROM Win32_DiskDrive");
            var metadata = new List<DiskWmiMetadata>();

            foreach (ManagementObject item in searcher.Get())
            {
                var indexObj = item["Index"];
                var modelObj = item["Model"];
                if (indexObj is null || modelObj is null)
                {
                    continue;
                }

                if (!int.TryParse(indexObj.ToString(), out var index))
                {
                    continue;
                }

                var model = NormalizeDiskName(modelObj.ToString());
                if (string.IsNullOrWhiteSpace(model))
                {
                    continue;
                }

                var pnpDeviceId = item["PNPDeviceID"]?.ToString();
                metadata.Add(new DiskWmiMetadata(index, model, pnpDeviceId));
            }

            _diskMetadataCache = metadata
                .OrderBy(item => item.Index)
                .ToList();
            _diskMetadataLoadedAtUtc = now;
            _diskMetadataQueryErrorLogged = false;
            return _diskMetadataCache;
        }
        catch (Exception ex)
        {
            if (!_diskMetadataQueryErrorLogged)
            {
                _logger.Warn($"Failed to query Win32_DiskDrive for disk labels: {ex.Message}");
                _diskMetadataQueryErrorLogged = true;
            }

            _diskMetadataLoadedAtUtc = now;
            return _diskMetadataCache;
        }
    }

    private IReadOnlyDictionary<int, DiskReliabilityCounter> GetDiskReliabilityCounters()
    {
        var now = DateTimeOffset.UtcNow;
        if (_diskReliabilityCache.Count > 0 && now - _diskReliabilityLoadedAtUtc <= DiskReliabilityCacheDuration)
        {
            return _diskReliabilityCache;
        }

        try
        {
            var map = new Dictionary<int, DiskReliabilityCounter>();
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT DeviceId, Temperature, Wear, PowerOnHours FROM MSFT_StorageReliabilityCounter"));

            foreach (ManagementObject item in searcher.Get())
            {
                if (!TryParseDeviceId(item["DeviceId"], out var deviceId))
                {
                    continue;
                }

                map[deviceId] = new DiskReliabilityCounter(
                    ReadNullableDouble(item["Temperature"]),
                    ReadNullableDouble(item["Wear"]),
                    ReadNullableDouble(item["PowerOnHours"]));
            }

            _diskReliabilityCache = map;
            _diskReliabilityLoadedAtUtc = now;
            _diskReliabilityQueryErrorLogged = false;
            if (!_diskReliabilityDiagnosticsLogged)
            {
                var parts = map
                    .OrderBy(pair => pair.Key)
                    .Select(pair =>
                    {
                        var value = pair.Value;
                        return $"id={pair.Key},temp={value.Temperature?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null"},wear={value.Wear?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null"},poh={value.PowerOnHours?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null"}";
                    })
                    .ToList();
                _logger.Info($"Disk reliability counters: {(parts.Count == 0 ? "none" : string.Join(" | ", parts))}");
                _diskReliabilityDiagnosticsLogged = true;
            }
            return _diskReliabilityCache;
        }
        catch (Exception ex)
        {
            if (!_diskReliabilityQueryErrorLogged)
            {
                _logger.Warn($"Failed to query MSFT_StorageReliabilityCounter (admin may be required): {ex.Message}");
                _diskReliabilityQueryErrorLogged = true;
            }

            _diskReliabilityLoadedAtUtc = now;
            return _diskReliabilityCache;
        }
    }

    private IReadOnlyDictionary<int, DiskSmartWmiFallback> GetDiskSmartWmiFallbackByDiskIndex(
        IReadOnlyList<DiskWmiMetadata> diskMetadata)
    {
        var now = DateTimeOffset.UtcNow;
        if (_diskSmartWmiCache.Count > 0 && now - _diskSmartWmiLoadedAtUtc <= DiskSmartWmiCacheDuration)
        {
            return _diskSmartWmiCache;
        }

        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictData"));

            var mapByPnp = diskMetadata
                .Where(item => !string.IsNullOrWhiteSpace(item.PnpDeviceId))
                .ToDictionary(
                    item => NormalizeInstanceKey(item.PnpDeviceId!),
                    item => item.Index,
                    StringComparer.OrdinalIgnoreCase);

            var result = new Dictionary<int, DiskSmartWmiFallback>();
            foreach (ManagementObject item in searcher.Get())
            {
                var instanceName = item["InstanceName"]?.ToString();
                if (string.IsNullOrWhiteSpace(instanceName))
                {
                    continue;
                }

                var key = NormalizeInstanceKey(instanceName);
                if (!TryResolveDiskIndexByInstanceKey(key, mapByPnp, out var index))
                {
                    continue;
                }

                if (item["VendorSpecific"] is not byte[] vendorSpecific || vendorSpecific.Length < 12)
                {
                    continue;
                }

                var attributes = ParseSmartAttributes(vendorSpecific);
                if (attributes.Count == 0)
                {
                    continue;
                }

                var lifeRemaining = TryGetLifeRemainingFromSmart(attributes);
                var percentageUsed = TryGetPercentageUsedFromSmart(attributes);
                var powerOnHours = TryGetPowerOnHoursFromSmart(attributes);
                var temperature = TryGetTemperatureFromSmart(attributes);
                var availableSpare = TryGetAvailableSpareFromSmart(attributes);
                var dataUnitsWritten = TryGetDataUnitsWrittenFromSmart(attributes);

                result[index] = new DiskSmartWmiFallback(
                    lifeRemaining,
                    percentageUsed,
                    powerOnHours,
                    temperature,
                    availableSpare,
                    dataUnitsWritten);
            }

            _diskSmartWmiCache = result;
            _diskSmartWmiLoadedAtUtc = now;
            _diskSmartWmiQueryErrorLogged = false;

            if (!_diskSmartWmiDiagnosticsLogged)
            {
                var lines = result
                    .OrderBy(pair => pair.Key)
                    .Select(pair =>
                    {
                        var item = pair.Value;
                        return $"id={pair.Key},life={FormatOptional(item.LifeRemaining)},used={FormatOptional(item.PercentageUsed)},poh={FormatOptional(item.PowerOnHours)},temp={FormatOptional(item.TemperatureCelsius)},spare={FormatOptional(item.AvailableSpare)},written_units={FormatOptional(item.DataUnitsWritten)}";
                    })
                    .ToList();
                _logger.Info($"Disk SMART(WMI) fallback: {(lines.Count == 0 ? "none" : string.Join(" | ", lines))}");
                _diskSmartWmiDiagnosticsLogged = true;
            }

            return _diskSmartWmiCache;
        }
        catch (Exception ex)
        {
            if (!_diskSmartWmiQueryErrorLogged)
            {
                _logger.Warn($"Failed to query MSStorageDriver_FailurePredictData (admin may be required): {ex.Message}");
                _diskSmartWmiQueryErrorLogged = true;
            }

            _diskSmartWmiLoadedAtUtc = now;
            return _diskSmartWmiCache;
        }
    }

    private static Dictionary<int, SmartAttributeValue> ParseSmartAttributes(byte[] vendorSpecific)
    {
        var result = new Dictionary<int, SmartAttributeValue>();

        // ATA SMART structure: 30 entries, each 12 bytes starting at offset 2.
        var limit = Math.Min(vendorSpecific.Length - 11, 362);
        for (var offset = 2; offset <= limit; offset += 12)
        {
            var id = vendorSpecific[offset];
            if (id == 0)
            {
                continue;
            }

            var current = vendorSpecific[offset + 3];
            var worst = vendorSpecific[offset + 4];

            ulong raw = 0;
            for (var i = 0; i < 6; i++)
            {
                raw |= (ulong)vendorSpecific[offset + 5 + i] << (8 * i);
            }

            result[id] = new SmartAttributeValue(current, worst, raw);
        }

        return result;
    }

    private static double? TryGetLifeRemainingFromSmart(IReadOnlyDictionary<int, SmartAttributeValue> attributes)
    {
        // Common IDs for SSD lifetime/remaining.
        foreach (var id in new[] { 232, 231, 233, 202, 177, 173, 174 })
        {
            if (TryGetSmartCurrentPercent(attributes, id, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static double? TryGetPercentageUsedFromSmart(IReadOnlyDictionary<int, SmartAttributeValue> attributes)
    {
        // Used percentage / wear style IDs.
        foreach (var id in new[] { 202, 173, 174, 177, 233 })
        {
            if (TryGetSmartUsedPercent(attributes, id, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static double? TryGetPowerOnHoursFromSmart(IReadOnlyDictionary<int, SmartAttributeValue> attributes)
    {
        if (attributes.TryGetValue(9, out var attr))
        {
            return attr.Raw <= 5_000_000 ? attr.Raw : null;
        }

        return null;
    }

    private static double? TryGetTemperatureFromSmart(IReadOnlyDictionary<int, SmartAttributeValue> attributes)
    {
        foreach (var id in new[] { 194, 190 })
        {
            if (!attributes.TryGetValue(id, out var attr))
            {
                continue;
            }

            // Temperature is often stored in the lowest byte of raw value.
            var rawTemp = (int)(attr.Raw & 0xFF);
            if (rawTemp is > -30 and < 130)
            {
                return rawTemp;
            }

            if ((int)attr.Current is > -30 and < 130)
            {
                return (int)attr.Current;
            }
        }

        return null;
    }

    private static double? TryGetAvailableSpareFromSmart(IReadOnlyDictionary<int, SmartAttributeValue> attributes)
    {
        foreach (var id in new[] { 232, 231, 202 })
        {
            if (TryGetSmartCurrentPercent(attributes, id, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static double? TryGetDataUnitsWrittenFromSmart(IReadOnlyDictionary<int, SmartAttributeValue> attributes)
    {
        // In many Windows SMART bridges for NVMe, ID 241 maps to host data written.
        if (attributes.TryGetValue(241, out var attr) && attr.Raw > 0)
        {
            return attr.Raw;
        }

        return null;
    }

    private static bool TryGetSmartCurrentPercent(
        IReadOnlyDictionary<int, SmartAttributeValue> attributes,
        int attributeId,
        out double value)
    {
        value = 0;
        if (!attributes.TryGetValue(attributeId, out var attr))
        {
            return false;
        }

        if (attr.Current == 0 || attr.Current == byte.MaxValue)
        {
            return false;
        }

        value = Math.Clamp((int)attr.Current, 0, 100);
        return true;
    }

    private static bool TryGetSmartUsedPercent(
        IReadOnlyDictionary<int, SmartAttributeValue> attributes,
        int attributeId,
        out double value)
    {
        value = 0;
        if (!attributes.TryGetValue(attributeId, out var attr))
        {
            return false;
        }

        if (attr.Current == 0 || attr.Current == byte.MaxValue)
        {
            return false;
        }

        value = Math.Clamp(100 - attr.Current, 0, 100);
        return true;
    }

    private static string NormalizeInstanceKey(string input)
    {
        var upper = input.Trim().ToUpperInvariant();
        return Regex.Replace(upper, @"_\d+$", string.Empty);
    }

    private static bool TryResolveDiskIndexByInstanceKey(
        string instanceKey,
        IReadOnlyDictionary<string, int> mapByPnp,
        out int index)
    {
        if (mapByPnp.TryGetValue(instanceKey, out index))
        {
            return true;
        }

        foreach (var pair in mapByPnp)
        {
            if (instanceKey.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase) ||
                pair.Key.StartsWith(instanceKey, StringComparison.OrdinalIgnoreCase))
            {
                index = pair.Value;
                return true;
            }
        }

        index = -1;
        return false;
    }

    private static string FormatOptional(double? value)
    {
        return value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private double? ResolveDiskRatedTbwTb(string diskLabel, string hardwareName)
    {
        foreach (var pair in _diskRatedTbwTbByModel)
        {
            if (ContainsAny(diskLabel, pair.Key) || ContainsAny(hardwareName, pair.Key))
            {
                return pair.Value;
            }
        }

        // HP FX900 Pro official endurance scales at 600 TBW per 1 TB capacity.
        if ((ContainsAny(diskLabel, "FX900 Pro") || ContainsAny(hardwareName, "FX900 Pro")) &&
            TryExtractDiskCapacityTb($"{diskLabel} {hardwareName}", out var capacityTb))
        {
            var ratedTbwTb = Math.Round(capacityTb * 600.0, 2);
            if (!_diskTbwRuleDiagnosticsLogged)
            {
                _logger.Info($"Disk TBW rule applied for FX900 Pro: capacity={capacityTb:0.##}TB, rated_tbw={ratedTbwTb:0.##}TB.");
                _diskTbwRuleDiagnosticsLogged = true;
            }

            return ratedTbwTb;
        }

        return null;
    }

    private static bool TryExtractDiskCapacityTb(string source, out double capacityTb)
    {
        capacityTb = 0;

        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        var tbMatch = Regex.Match(source, @"(?<!\d)(\d+(?:\.\d+)?)\s*TB\b", RegexOptions.IgnoreCase);
        if (tbMatch.Success &&
            double.TryParse(tbMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tb) &&
            tb > 0)
        {
            capacityTb = tb;
            return true;
        }

        var gbMatch = Regex.Match(source, @"(?<!\d)(\d+(?:\.\d+)?)\s*GB\b", RegexOptions.IgnoreCase);
        if (gbMatch.Success &&
            double.TryParse(gbMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gb) &&
            gb > 0)
        {
            capacityTb = gb / 1000.0;
            return true;
        }

        return false;
    }

    private static double ConvertNvmeDataUnitsToGigabytes(double dataUnitsWritten)
    {
        const double bytesPerDataUnit = 512_000d;
        const double bytesPerGigabyte = 1024d * 1024d * 1024d;
        return dataUnitsWritten * bytesPerDataUnit / bytesPerGigabyte;
    }

    private static string NormalizeKeyToken(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        var index = 0;
        var underscore = false;

        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[index++] = ch;
                underscore = false;
            }
            else if (!underscore)
            {
                buffer[index++] = '_';
                underscore = true;
            }
        }

        var result = new string(buffer[..index]).Trim('_');
        return result;
    }

    private static bool TryExtractDiskIndex(IHardware hardware, out int index)
    {
        index = -1;
        var identifier = hardware.Identifier?.ToString();
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        var segments = identifier
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length >= 2 &&
            int.TryParse(segments[^1], out index) &&
            ContainsAny(segments[^2], "hdd", "ssd", "nvme", "storage", "disk"))
        {
            return true;
        }

        return false;
    }

    private static bool IsGenericDiskName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        return name.Equals("Disk", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Drive", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Storage", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Hard Disk", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Hard Drive", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDiskName(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(source.Length);
        foreach (var ch in source)
        {
            if (ch == '\0' || char.IsControl(ch))
            {
                continue;
            }

            builder.Append(ch);
        }

        var cleaned = builder.ToString().Trim();
        return string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool TrySelectDiskSpare(
        IReadOnlyList<ISensor> sensors,
        out double sparePercent,
        out string? source)
    {
        return TrySelectDiskPercentMetric(
            sensors,
            static sensorName =>
                ContainsAny(sensorName, "Available Spare", "Spare") &&
                !ContainsAny(sensorName, "Threshold"),
            out sparePercent,
            out source);
    }

    private static bool TrySelectDiskSpareThreshold(
        IReadOnlyList<ISensor> sensors,
        out double spareThreshold,
        out string? source)
    {
        return TrySelectDiskPercentMetric(
            sensors,
            static sensorName => ContainsAny(sensorName, "Available Spare Threshold"),
            valueRangeValidator: static value => value >= 0 && value <= 255,
            out spareThreshold,
            out source);
    }

    private static bool TrySelectDiskWear(
        IReadOnlyList<ISensor> sensors,
        out double wearPercent,
        out string? source)
    {
        return TrySelectDiskPercentMetric(
            sensors,
            static sensorName => ContainsAny(sensorName, "Percentage Used", "Percent Used", "Life Used", "Used Endurance", "Media Wearout", "Wearout", "Wear Level", "Wear Leveling"),
            out wearPercent,
            out source);
    }

    private static bool TrySelectPowerOnHours(
        IReadOnlyList<ISensor> sensors,
        out double hours,
        out string? source)
    {
        return TrySelectDiskPercentMetric(
            sensors,
            static sensorName => ContainsAny(sensorName, "Power-On Hours", "Power On Hours", "PowerOnHours"),
            valueRangeValidator: static value => value >= 0 && value <= 2_000_000,
            out hours,
            out source);
    }

    private static bool TrySelectDiskPercentMetric(
        IReadOnlyList<ISensor> sensors,
        Func<string, bool> nameMatcher,
        out double value,
        out string? source)
    {
        return TrySelectDiskPercentMetric(
            sensors,
            nameMatcher,
            static value => value >= 0 && value <= 100,
            out value,
            out source);
    }

    private static bool TrySelectDiskPercentMetric(
        IReadOnlyList<ISensor> sensors,
        Func<string, bool> nameMatcher,
        Func<double, bool> valueRangeValidator,
        out double value,
        out string? source)
    {
        value = 0;
        source = null;

        var best = sensors
            .Where(sensor => sensor.Value is not null)
            .Where(sensor => nameMatcher(sensor.Name))
            .Select(sensor => new { sensor.Name, Value = (double)sensor.Value!.Value })
            .Where(item => valueRangeValidator(item.Value))
            .OrderByDescending(item => item.Value)
            .FirstOrDefault();

        if (best is null)
        {
            return false;
        }

        value = best.Value;
        source = best.Name;
        return true;
    }

    private static double? ReadNullableDouble(object? rawValue)
    {
        if (rawValue is null)
        {
            return null;
        }

        if (double.TryParse(rawValue.ToString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool TryParseDeviceId(object? rawDeviceId, out int deviceId)
    {
        deviceId = -1;
        if (rawDeviceId is null)
        {
            return false;
        }

        var text = rawDeviceId.ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (int.TryParse(text, out deviceId))
        {
            return true;
        }

        var digits = Regex.Match(text, @"(\d+)$");
        if (digits.Success && int.TryParse(digits.Groups[1].Value, out deviceId))
        {
            return true;
        }

        return false;
    }

    private void LogTemperatureDiagnosticsIfNeeded(
        IReadOnlyDictionary<string, double> metrics,
        IReadOnlyList<(IHardware Hardware, ISensor Sensor)> allSensors)
    {
        if (_temperatureDiagnosticsLogged)
        {
            return;
        }

        var missingCpu = !metrics.ContainsKey("cpu_temp");
        var missingMainboard = !metrics.ContainsKey("mb_temp");
        if (!missingCpu && !missingMainboard)
        {
            _temperatureDiagnosticsLogged = true;
            return;
        }

        var temperatureLines = allSensors
            .Where(item => item.Sensor.SensorType == SensorType.Temperature)
            .Select(item =>
            {
                var valueText = item.Sensor.Value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "null";
                return $"{item.Hardware.HardwareType}/{item.Hardware.Name}/{item.Sensor.Name}={valueText}";
            })
            .ToList();

        _logger.Info($"Temperature diagnostics (cpu_missing={missingCpu}, mb_missing={missingMainboard}): {string.Join(" | ", temperatureLines)}");
        _temperatureDiagnosticsLogged = true;
    }

    private static bool IsGpuSensor((IHardware Hardware, ISensor Sensor) item)
    {
        var typeName = item.Hardware.HardwareType.ToString();
        return typeName.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase) ||
               item.Sensor.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMainboardSensor((IHardware Hardware, ISensor Sensor) item)
    {
        if (IsGpuSensor(item))
        {
            return false;
        }

        if (ContainsAny(item.Sensor.Name, "CPU", "Package", "Tctl", "Tdie"))
        {
            return false;
        }

        return item.Hardware.HardwareType == HardwareType.Motherboard ||
               string.Equals(item.Hardware.HardwareType.ToString(), "SuperIO", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(item.Hardware.HardwareType.ToString(), "EmbeddedController", StringComparison.OrdinalIgnoreCase) ||
               ContainsAny(item.Sensor.Name, "System", "Mainboard", "Motherboard", "SYSTIN", "TMPIN", "PCH", "Chipset");
    }

    private static bool ContainsAny(string source, params string[] keywords)
    {
        return keywords.Any(keyword => source.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record DiskWmiMetadata(int Index, string Model, string? PnpDeviceId);

    private sealed record DiskReliabilityCounter(double? Temperature, double? Wear, double? PowerOnHours);

    private sealed record DiskSmartWmiFallback(
        double? LifeRemaining,
        double? PercentageUsed,
        double? PowerOnHours,
        double? TemperatureCelsius,
        double? AvailableSpare,
        double? DataUnitsWritten);

    private sealed record SmartAttributeValue(byte Current, byte Worst, ulong Raw);

    private sealed record DiskLifeCandidate(string SensorName, double RemainingPercent, int Confidence);

    private enum DiskLifeMetricType
    {
        Remaining,
        Used
    }

    private bool TryReadAcpiThermalZoneAverage(out double celsius)
    {
        celsius = 0;
        try
        {
            var category = new PerformanceCounterCategory("Thermal Zone Information");
            var instanceNames = category.GetInstanceNames();
            if (instanceNames.Length == 0)
            {
                return false;
            }

            var samples = new List<double>();
            foreach (var instance in instanceNames)
            {
                using var counter = new PerformanceCounter("Thermal Zone Information", "Temperature", instance, true);
                var raw = counter.NextValue();
                if (raw <= 0)
                {
                    continue;
                }

                var value = NormalizeAcpiTemperature(raw);
                if (value is > -30 and < 130)
                {
                    samples.Add(value);
                }
            }

            if (samples.Count == 0)
            {
                return false;
            }

            celsius = samples.Average();
            if (!_acpiFallbackLogged)
            {
                _logger.Info("CPU/Mainboard temperature is using ACPI Thermal Zone fallback values.");
                _acpiFallbackLogged = true;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static double NormalizeAcpiTemperature(float rawValue)
    {
        if (rawValue > 1000)
        {
            return rawValue / 10.0 - 273.15;
        }

        if (rawValue > 200)
        {
            return rawValue - 273.15;
        }

        return rawValue;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx lpBuffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MemoryStatusEx
    {
        public MemoryStatusEx()
        {
            dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
        }

        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
}
