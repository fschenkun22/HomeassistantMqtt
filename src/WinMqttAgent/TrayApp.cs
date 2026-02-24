using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using FormsTimer = System.Windows.Forms.Timer;

namespace WinMqttAgent;

public sealed class TrayApp : ApplicationContext
{
    private const int TrafficBlinkMilliseconds = 450;

    private readonly NotifyIcon _notifyIcon;
    private readonly FormsTimer _statusTimer;
    private readonly Func<AgentStatusSnapshot> _getStatusSnapshot;
    private readonly Func<IReadOnlyList<SensorStatusItem>> _getSensorItems;
    private readonly Func<string> _getLogText;
    private readonly Func<string> _getConfigText;
    private readonly Func<Task> _reconnectAsync;
    private readonly Func<Task> _publishNowAsync;
    private readonly Func<string, bool, Task> _setSensorEnabledAsync;
    private readonly Func<Task> _publishDiscoveryNowAsync;
    private readonly Func<Task> _restartAsAdminAsync;
    private readonly Func<Task> _enableStartupTaskAsync;
    private readonly Func<Task> _disableStartupTaskAsync;
    private readonly Func<string> _getStartupTaskStatusText;
    private readonly Func<bool> _getStartupTaskEnabled;
    private readonly Func<Task> _exitAsync;
    private readonly Action _openConfigAction;
    private readonly Action _openLogDirectoryAction;
    private readonly Func<string> _getStatusText;
    private readonly UiText _uiText;
    private readonly Logger _logger;
    private readonly SynchronizationContext _uiContext;
    private readonly TrayIconSet _iconSet;

    private string _statusText = "starting";
    private DateTimeOffset _txBlinkUntilUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _rxBlinkUntilUtc = DateTimeOffset.MinValue;
    private readonly ToolStripMenuItem _enableStartupTaskMenuItem;
    private readonly ToolStripMenuItem _disableStartupTaskMenuItem;
    private StatusForm? _statusForm;

    public TrayApp(
        Func<AgentStatusSnapshot> getStatusSnapshot,
        Func<IReadOnlyList<SensorStatusItem>> getSensorItems,
        Func<string> getLogText,
        Func<string> getConfigText,
        Func<string> getStatusText,
        Func<Task> reconnectAsync,
        Func<Task> publishNowAsync,
        Func<string, bool, Task> setSensorEnabledAsync,
        Func<Task> publishDiscoveryNowAsync,
        Func<Task> restartAsAdminAsync,
        Func<Task> enableStartupTaskAsync,
        Func<Task> disableStartupTaskAsync,
        Func<string> getStartupTaskStatusText,
        Func<bool> getStartupTaskEnabled,
        UiText uiText,
        Action openConfigAction,
        Action openLogDirectoryAction,
        Func<Task> exitAsync,
        Logger logger)
    {
        _getStatusSnapshot = getStatusSnapshot;
        _getSensorItems = getSensorItems;
        _getLogText = getLogText;
        _getConfigText = getConfigText;
        _getStatusText = getStatusText;
        _reconnectAsync = reconnectAsync;
        _publishNowAsync = publishNowAsync;
        _setSensorEnabledAsync = setSensorEnabledAsync;
        _publishDiscoveryNowAsync = publishDiscoveryNowAsync;
        _restartAsAdminAsync = restartAsAdminAsync;
        _enableStartupTaskAsync = enableStartupTaskAsync;
        _disableStartupTaskAsync = disableStartupTaskAsync;
        _getStartupTaskStatusText = getStartupTaskStatusText;
        _getStartupTaskEnabled = getStartupTaskEnabled;
        _uiText = uiText;
        _openConfigAction = openConfigAction;
        _openLogDirectoryAction = openLogDirectoryAction;
        _exitAsync = exitAsync;
        _logger = logger;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _iconSet = TrayIconSet.Create();

        var menu = new ContextMenuStrip();
        menu.Items.Add(_uiText.TrayShowStatus, null, (_, _) => ShowStatus());
        menu.Items.Add(_uiText.TrayReconnect, null, (_, _) => _ = SafeRunAsync(_reconnectAsync));
        _enableStartupTaskMenuItem = new ToolStripMenuItem(_uiText.TrayEnableStartup, null, (_, _) => _ = SafeRunAsync(EnableStartupTaskAsync));
        _disableStartupTaskMenuItem = new ToolStripMenuItem(_uiText.TrayDisableStartup, null, (_, _) => _ = SafeRunAsync(DisableStartupTaskAsync));
        menu.Items.Add(_enableStartupTaskMenuItem);
        menu.Items.Add(_disableStartupTaskMenuItem);
        menu.Items.Add(_uiText.TrayOpenConfig, null, (_, _) => SafeRun(_openConfigAction));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_uiText.TrayExit, null, (_, _) => _ = SafeRunAsync(ExitAsync));

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconSet.Connecting,
            Text = BuildTooltipText(_statusText),
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => ShowStatus();

        _statusTimer = new FormsTimer { Interval = 200 };
        _statusTimer.Tick += (_, _) => RefreshVisualState();
        _statusTimer.Start();
        RefreshStartupTaskMenuState();
    }

    public void SetStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        PostToUi(() =>
        {
            _statusText = status.Trim();
            RefreshIconCore();
        });
    }

    public void NotifyOutboundTraffic()
    {
        SignalTraffic(TrafficDirection.Outbound);
    }

    public void NotifyInboundTraffic()
    {
        SignalTraffic(TrafficDirection.Inbound);
    }

    protected override void ExitThreadCore()
    {
        _statusTimer.Stop();
        _statusTimer.Dispose();

        var statusForm = _statusForm;
        _statusForm = null;
        if (statusForm is not null)
        {
            if (!statusForm.IsDisposed)
            {
                statusForm.Close();
            }

            if (!statusForm.IsDisposed)
            {
                statusForm.Dispose();
            }
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _iconSet.Dispose();
        base.ExitThreadCore();
    }

    private void ShowStatus()
    {
        RefreshVisualState();

        if (_statusForm is null || _statusForm.IsDisposed)
        {
            _statusForm = new StatusForm(
                getSnapshot: _getStatusSnapshot,
                getSensorItems: _getSensorItems,
                getLogText: _getLogText,
                getConfigText: _getConfigText,
                reconnectAsync: _reconnectAsync,
                publishNowAsync: _publishNowAsync,
                setSensorEnabledAsync: _setSensorEnabledAsync,
                publishDiscoveryNowAsync: _publishDiscoveryNowAsync,
                restartAsAdminAsync: _restartAsAdminAsync,
                enableStartupTaskAsync: _enableStartupTaskAsync,
                disableStartupTaskAsync: _disableStartupTaskAsync,
                getStartupTaskStatusText: _getStartupTaskStatusText,
                getStartupTaskEnabled: _getStartupTaskEnabled,
                uiText: _uiText,
                openConfigAction: _openConfigAction,
                openLogDirectoryAction: _openLogDirectoryAction,
                logger: _logger);
            _statusForm.FormClosed += (_, _) => _statusForm = null;
        }

        _statusForm.RefreshAll();
        if (!_statusForm.Visible)
        {
            _statusForm.Show();
        }

        if (_statusForm.WindowState == FormWindowState.Minimized)
        {
            _statusForm.WindowState = FormWindowState.Normal;
        }

        _statusForm.BringToFront();
        _statusForm.Activate();
    }

    private void SignalTraffic(TrafficDirection direction)
    {
        PostToUi(() =>
        {
            var until = DateTimeOffset.UtcNow.AddMilliseconds(TrafficBlinkMilliseconds);
            if (direction == TrafficDirection.Outbound)
            {
                _txBlinkUntilUtc = until;
            }
            else
            {
                _rxBlinkUntilUtc = until;
            }

            RefreshIconCore();
        });
    }

    private void PostToUi(Action action)
    {
        _uiContext.Post(_ =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.Error("Tray UI action failed.", ex);
            }
        }, null);
    }

    private void RefreshVisualState()
    {
        RefreshTooltipCore();
        RefreshIconCore();
        RefreshStartupTaskMenuState();
    }

    private void RefreshTooltipCore()
    {
        var latest = _getStatusText();
        if (!string.IsNullOrWhiteSpace(latest))
        {
            _statusText = latest.Trim();
        }

        _notifyIcon.Text = BuildTooltipText(_statusText);
    }

    private void RefreshIconCore()
    {
        var connection = ParseConnectionState(_statusText);
        var now = DateTimeOffset.UtcNow;
        var txActive = now <= _txBlinkUntilUtc;
        var rxActive = now <= _rxBlinkUntilUtc;

        Icon icon;
        if (connection == TrayConnectionState.Connected)
        {
            if (txActive && rxActive)
            {
                icon = _iconSet.ConnectedTxRx;
            }
            else if (txActive)
            {
                icon = _iconSet.ConnectedTx;
            }
            else if (rxActive)
            {
                icon = _iconSet.ConnectedRx;
            }
            else
            {
                icon = _iconSet.Connected;
            }
        }
        else if (connection == TrayConnectionState.Connecting)
        {
            icon = _iconSet.Connecting;
        }
        else
        {
            icon = _iconSet.Disconnected;
        }

        _notifyIcon.Icon = icon;
    }

    private async Task ExitAsync()
    {
        await _exitAsync().ConfigureAwait(true);
        ExitThread();
    }

    private async Task EnableStartupTaskAsync()
    {
        await _enableStartupTaskAsync().ConfigureAwait(true);
        RefreshStartupTaskMenuState();
        _notifyIcon.ShowBalloonTip(2500, "WinMqttAgent", _uiText.TrayStartupEnabled, ToolTipIcon.Info);
    }

    private async Task DisableStartupTaskAsync()
    {
        await _disableStartupTaskAsync().ConfigureAwait(true);
        RefreshStartupTaskMenuState();
        _notifyIcon.ShowBalloonTip(2500, "WinMqttAgent", _uiText.TrayStartupDisabled, ToolTipIcon.Info);
    }

    private void SafeRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.Error("Tray action failed.", ex);
        }
    }

    private async Task SafeRunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.Error("Tray async action failed.", ex);
            _notifyIcon.ShowBalloonTip(3500, "WinMqttAgent", ex.Message, ToolTipIcon.Error);
        }
    }

    private void RefreshStartupTaskMenuState()
    {
        try
        {
            var enabled = _getStartupTaskEnabled();
            _enableStartupTaskMenuItem.Checked = enabled;
            _disableStartupTaskMenuItem.Checked = !enabled;
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to refresh startup task menu state.", ex);
        }
    }

    private static TrayConnectionState ParseConnectionState(string statusText)
    {
        var value = statusText.Trim().ToLowerInvariant();
        if (value.Contains("disconnect") || value.Contains("offline"))
        {
            return TrayConnectionState.Disconnected;
        }

        if (value.Contains("connect") || value.Contains("online"))
        {
            if (value.Contains("connecting"))
            {
                return TrayConnectionState.Connecting;
            }

            return TrayConnectionState.Connected;
        }

        return TrayConnectionState.Connecting;
    }

    private static string BuildTooltipText(string status)
    {
        var text = $"WinMqttAgent: {status}";
        if (text.Length <= 63)
        {
            return text;
        }

        return text[..63];
    }

    private enum TrafficDirection
    {
        Outbound,
        Inbound
    }

    private enum TrayConnectionState
    {
        Disconnected,
        Connecting,
        Connected
    }

    private sealed class TrayIconSet : IDisposable
    {
        public required Icon Disconnected { get; init; }

        public required Icon Connecting { get; init; }

        public required Icon Connected { get; init; }

        public required Icon ConnectedTx { get; init; }

        public required Icon ConnectedRx { get; init; }

        public required Icon ConnectedTxRx { get; init; }

        public static TrayIconSet Create()
        {
            return new TrayIconSet
            {
                Disconnected = Build(TrayConnectionState.Disconnected, false, false),
                Connecting = Build(TrayConnectionState.Connecting, false, false),
                Connected = Build(TrayConnectionState.Connected, false, false),
                ConnectedTx = Build(TrayConnectionState.Connected, true, false),
                ConnectedRx = Build(TrayConnectionState.Connected, false, true),
                ConnectedTxRx = Build(TrayConnectionState.Connected, true, true)
            };
        }

        public void Dispose()
        {
            Disconnected.Dispose();
            Connecting.Dispose();
            Connected.Dispose();
            ConnectedTx.Dispose();
            ConnectedRx.Dispose();
            ConnectedTxRx.Dispose();
        }

        private static Icon Build(TrayConnectionState state, bool tx, bool rx)
        {
            using var bitmap = new Bitmap(32, 32);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            var offlineColor = Color.FromArgb(120, 120, 120);
            var connectingColor = Color.FromArgb(230, 161, 17);
            var onlineColor = Color.FromArgb(16, 124, 16);
            var idleArrowColor = Color.FromArgb(110, 110, 110);
            var txColor = Color.FromArgb(0, 120, 215);
            var rxColor = Color.FromArgb(16, 124, 16);

            var linkColor = state switch
            {
                TrayConnectionState.Connected => onlineColor,
                TrayConnectionState.Connecting => connectingColor,
                _ => offlineColor
            };

            using (var linkPen = new Pen(linkColor, 2.2f))
            using (var fillBrush = new SolidBrush(linkColor))
            {
                graphics.DrawEllipse(linkPen, 3, 9, 10, 10);
                graphics.FillEllipse(fillBrush, 6, 12, 4, 4);
            }

            if (state == TrayConnectionState.Disconnected)
            {
                using var cutPen = new Pen(offlineColor, 2.4f);
                graphics.DrawLine(cutPen, 3, 19, 13, 9);
            }

            using (var upPen = new Pen(tx ? txColor : idleArrowColor, 2f))
            using (var downPen = new Pen(rx ? rxColor : idleArrowColor, 2f))
            {
                upPen.StartCap = LineCap.Round;
                upPen.EndCap = LineCap.Round;
                downPen.StartCap = LineCap.Round;
                downPen.EndCap = LineCap.Round;

                graphics.DrawLine(upPen, 20, 22, 20, 14);
                graphics.DrawLine(upPen, 20, 14, 17, 17);
                graphics.DrawLine(upPen, 20, 14, 23, 17);

                graphics.DrawLine(downPen, 27, 10, 27, 18);
                graphics.DrawLine(downPen, 27, 18, 24, 15);
                graphics.DrawLine(downPen, 27, 18, 30, 15);
            }

            return ToIcon(bitmap);
        }

        private static Icon ToIcon(Bitmap bitmap)
        {
            var iconHandle = bitmap.GetHicon();
            try
            {
                using var icon = Icon.FromHandle(iconHandle);
                return (Icon)icon.Clone();
            }
            finally
            {
                DestroyIcon(iconHandle);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
