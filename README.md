# WinMqttAgent

Windows 11 托盘常驻 MQTT 客户端，用于把本机硬件与系统指标稳定上报到 Home Assistant（支持 MQTT Discovery）。

## 功能特性

- 托盘常驻运行，状态窗口可查看连接状态、传感器值、日志与配置
- MQTT 自动重连（指数退避），LWT 在线状态上报，QoS1
- 周期上报硬件指标到 `pc/<machine_id>/sensor/<sensor_key>`
- 订阅命令 `pc/<machine_id>/cmd/#`：
  - `reconnect`
  - `publish_now`
  - `set_interval`（纯数字或 JSON：`{"seconds":5}`）
- Home Assistant MQTT Discovery 自动注册/反注册
- 传感器可在 UI 中按项启用/禁用发布
- 托盘图标展示连接状态，并在发送/接收时闪烁
- 支持“管理员重启”和“一键启用/禁用开机任务”
- 单实例守护，避免重复启动多个后台进程

## 运行环境

- Windows 11（建议）
- .NET 8 SDK（源码构建时需要）
- MQTT Broker（如 Home Assistant MQTT 插件）

## 快速开始（源码运行）

```powershell
dotnet restore .\src\WinMqttAgent\WinMqttAgent.csproj
dotnet run --project .\src\WinMqttAgent\WinMqttAgent.csproj -c Release
```

## 配置与日志目录

程序会按以下优先级选择数据目录：

1. 可执行文件同级目录（优先）
2. `%AppData%\WinMqttAgent`
3. `%Temp%\WinMqttAgent`（兜底）

会在该目录下自动维护：

- `config.json`
- `logs\winmqttagent-YYYYMMDD.log`

## 配置文件说明

首次运行会自动生成 `config.json`。示例：

```json
{
  "MachineId": "pc1",
  "Broker": "10.0.0.36",
  "Port": 1883,
  "Username": "",
  "Password": "",
  "UseTls": false,
  "PublishIntervalSeconds": 2,
  "EnableDiscovery": true,
  "UiLanguage": "zh-CN",
  "SensorPublishEnabled": {
    "cpu_usage": true,
    "cpu_temp": true,
    "memory_usage": true,
    "memory_used": true,
    "net_upload": true,
    "net_download": true,
    "gpu_temp": true,
    "mb_temp": true,
    "fan_rpm": true
  },
  "DiskRatedTbwTbByModel": {
    "HP SSD FX900 Pro 2TB": 1200
  },
  "PublishedDiscoverySensorKeys": []
}
```

关键字段：

- `MachineId`：设备 ID，会进入 MQTT topic
- `Broker` / `Port` / `Username` / `Password` / `UseTls`：MQTT 连接参数
- `PublishIntervalSeconds`：上报周期（1-3600 秒）
- `EnableDiscovery`：是否启用 HA Discovery
- `UiLanguage`：`zh-CN` 或 `en-US`
- `SensorPublishEnabled`：各传感器是否发布
- `DiskRatedTbwTbByModel`：磁盘额定 TBW（用于计算 TBW 使用率/寿命）

## MQTT 主题约定

- 传感器数据：`pc/<machine_id>/sensor/<sensor_key>`
- 设备状态：`pc/<machine_id>/status`
  - `online` / `offline`
  - `retain=true`，`qos=1`
- 控制命令：`pc/<machine_id>/cmd/#`
- Discovery：`homeassistant/sensor/<machine_id>_<sensor_key>/config`
  - `retain=true`，`qos=1`

## 传感器指标

内置基础指标：

- `cpu_usage`（%）
- `cpu_temp`（°C）
- `memory_usage`（%）
- `memory_used`（GB）
- `net_upload`（MB/s）
- `net_download`（MB/s）
- `gpu_temp`（°C）
- `mb_temp`（°C）
- `fan_rpm`（RPM）

动态磁盘指标（按磁盘自动扩展）：

- `disk_<id>_temp`（°C）
- `disk_<id>_life`（%）
- `disk_<id>_spare`（%）
- `disk_<id>_wear`（%）
- `disk_<id>_power_on_hours`（h）
- `disk_<id>_written`（GB）
- `disk_<id>_read`（GB）
- `disk_<id>_tbw_used`（TB）
- `disk_<id>_tbw_used_pct`（%）
- `disk_<id>_tbw_life`（%）

## 发布可执行文件（独立 EXE）

打包为单文件、自包含（无需目标机安装 .NET Runtime）：

```powershell
dotnet publish .\src\WinMqttAgent\WinMqttAgent.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true
```

产物目录：

- `src\WinMqttAgent\bin\Release\net8.0-windows\win-x64\publish\WinMqttAgent.exe`

## Home Assistant 手动配置示例（可选）

```yaml
mqtt:
  sensor:
    - name: "PC1 CPU Usage"
      state_topic: "pc/pc1/sensor/cpu_usage"
      unit_of_measurement: "%"
    - name: "PC1 CPU Temp"
      state_topic: "pc/pc1/sensor/cpu_temp"
      unit_of_measurement: "°C"
```

## 目录结构

```text
src/WinMqttAgent/
  Program.cs
  MqttService.cs
  HardwareCollector.cs
  ConfigManager.cs
  TrayApp.cs
  StatusForm.cs
  Logger.cs
  WinMqttAgent.csproj
examples/SimpleConnect/
  Program.cs
  SimpleConnect.csproj
```

## 常见问题

### 1) 开机任务启用失败（Access Denied）

请先使用“管理员重启”，再点击“启用开机任务”。

### 2) 目标机被 Windows Defender 拦截

请在目标机安全策略中为 `WinMqttAgent.exe` 添加白名单（受控文件夹访问/应用允许列表）。

### 3) 传感器显示 N/A

部分硬件读取依赖驱动、主板实现或权限，建议：

- 使用管理员权限运行
- 更新主板芯片组与存储驱动
- 确认硬件本身支持对应 SMART/温度项

## 许可证

MIT，见 [LICENSE](LICENSE)。

