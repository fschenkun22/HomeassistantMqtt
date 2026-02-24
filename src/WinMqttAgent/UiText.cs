namespace WinMqttAgent;

public sealed class UiText
{
    private UiText(bool isChinese)
    {
        IsChinese = isChinese;
    }

    public bool IsChinese { get; }

    public static UiText FromConfig(string? uiLanguage)
    {
        var value = uiLanguage?.Trim().ToLowerInvariant();
        return value is "en" or "en-us"
            ? new UiText(false)
            : new UiText(true);
    }

    public string AppTitle => IsChinese ? "WinMqttAgent 状态" : "WinMqttAgent Status";

    public string TrayShowStatus => IsChinese ? "显示状态" : "Show Status";
    public string TrayReconnect => IsChinese ? "手动重连" : "Reconnect";
    public string TrayEnableStartup => IsChinese ? "启用开机启动" : "Enable Startup Task";
    public string TrayDisableStartup => IsChinese ? "禁用开机启动" : "Disable Startup Task";
    public string TrayOpenConfig => IsChinese ? "打开配置" : "Open Config";
    public string TrayExit => IsChinese ? "退出" : "Exit";
    public string TrayStartupEnabled => IsChinese ? "开机任务已启用。" : "Startup task enabled.";
    public string TrayStartupDisabled => IsChinese ? "开机任务已禁用。" : "Startup task disabled.";

    public string TabSensors => IsChinese ? "传感器" : "Sensors";
    public string TabLogs => IsChinese ? "日志" : "Logs";
    public string TabConfig => IsChinese ? "配置" : "Config";

    public string ButtonRefresh => IsChinese ? "刷新" : "Refresh";
    public string ButtonReconnect => IsChinese ? "手动重连" : "Reconnect";
    public string ButtonPublishNow => IsChinese ? "立即上报" : "Publish Now";
    public string ButtonPublishDiscovery => IsChinese ? "发布Discovery" : "Publish Discovery";
    public string ButtonRestartAsAdmin => IsChinese ? "管理员重启" : "Restart as Admin";
    public string ButtonEnableStartup => IsChinese ? "启用开机启动" : "Enable Startup";
    public string ButtonDisableStartup => IsChinese ? "禁用开机启动" : "Disable Startup";
    public string ButtonOpenConfig => IsChinese ? "打开配置" : "Open Config";
    public string ButtonOpenLogFolder => IsChinese ? "打开日志目录" : "Open Log Folder";

    public string GridSend => IsChinese ? "发送" : "Send";
    public string GridSensor => IsChinese ? "传感器" : "Sensor";
    public string GridValue => IsChinese ? "当前值" : "Value";
    public string GridUnit => IsChinese ? "单位" : "Unit";
    public string GridReadable => IsChinese ? "可读取" : "Readable";

    public string SummaryMachineId => "MachineId";
    public string SummaryBroker => "Broker";
    public string SummaryMqtt => IsChinese ? "MQTT 状态" : "MQTT";
    public string SummaryInterval => IsChinese ? "上报间隔" : "Interval";
    public string SummaryUptime => IsChinese ? "运行时长" : "Uptime";
    public string SummaryStartedAt => IsChinese ? "启动时间" : "Started At";
    public string SummaryLastPublish => IsChinese ? "最近上报" : "Last Publish";
    public string SummaryPublishedCount => IsChinese ? "上报总数" : "Published Count";
    public string SummaryStartupTask => IsChinese ? "开机任务" : "Startup Task";
    public string SummaryConfigPath => IsChinese ? "配置路径" : "Config Path";
    public string SummaryLogFile => IsChinese ? "日志文件" : "Log File";

    public string Online => IsChinese ? "在线" : "online";
    public string Offline => IsChinese ? "离线" : "offline";
    public string Yes => IsChinese ? "是" : "yes";
    public string No => IsChinese ? "否" : "no";
    public string NotAvailable => "N/A";

    public string StartupStatusEnabled(string taskName) =>
        IsChinese ? $"开机任务: 已启用 ({taskName})" : $"Startup task: enabled ({taskName})";

    public string StartupStatusDisabled(string taskName) =>
        IsChinese ? $"开机任务: 已禁用 ({taskName})" : $"Startup task: disabled ({taskName})";

    public string StartupEnabledMessage => IsChinese ? "开机任务已启用。" : "Startup task enabled.";
    public string StartupDisabledMessage => IsChinese ? "开机任务已禁用。" : "Startup task disabled.";
    public string StartupEnableFailed(string message) =>
        IsChinese ? $"启用开机任务失败:{Environment.NewLine}{message}" : $"Enable startup task failed:{Environment.NewLine}{message}";
    public string StartupDisableFailed(string message) =>
        IsChinese ? $"禁用开机任务失败:{Environment.NewLine}{message}" : $"Disable startup task failed:{Environment.NewLine}{message}";

    public string StartupButtonEnabledChecked => $"{ButtonEnableStartup} [x]";
    public string StartupButtonEnabledUnchecked => $"{ButtonEnableStartup} [ ]";
    public string StartupButtonDisabledChecked => $"{ButtonDisableStartup} [x]";
    public string StartupButtonDisabledUnchecked => $"{ButtonDisableStartup} [ ]";

    public string ConfigFileMissing(string path) =>
        IsChinese ? $"配置文件不存在: {path}" : $"Config file does not exist: {path}";

    public string ConfigReadFailed(string message) =>
        IsChinese ? $"读取配置失败: {message}" : $"Failed to read config: {message}";

    public string NoLogsYet => IsChinese ? "暂无日志。" : "No logs yet.";

    public string LogReadFailed(string message) =>
        IsChinese ? $"读取日志失败: {message}" : $"Failed to read log: {message}";
}
