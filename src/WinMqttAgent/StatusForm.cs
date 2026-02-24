using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using FormsTimer = System.Windows.Forms.Timer;

namespace WinMqttAgent;

public sealed class StatusForm : Form
{
    private readonly Func<AgentStatusSnapshot> _getSnapshot;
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
    private readonly Action _openConfigAction;
    private readonly Action _openLogDirectoryAction;
    private readonly UiText _uiText;
    private readonly Logger _logger;
    private readonly FormsTimer _refreshTimer;

    private readonly Label _machineIdValue;
    private readonly Label _brokerValue;
    private readonly Label _mqttStatusValue;
    private readonly Label _intervalValue;
    private readonly Label _uptimeValue;
    private readonly Label _startedAtValue;
    private readonly Label _lastPublishValue;
    private readonly Label _publishedCountValue;
    private readonly Label _startupTaskStatusValue;
    private readonly Label _configPathValue;
    private readonly Label _logPathValue;
    private readonly TextBox _logTextBox;
    private readonly TextBox _configTextBox;
    private readonly DataGridView _sensorGrid;
    private readonly Button _enableStartupButton;
    private readonly Button _disableStartupButton;

    private bool _sensorGridUpdating;

    public StatusForm(
        Func<AgentStatusSnapshot> getSnapshot,
        Func<IReadOnlyList<SensorStatusItem>> getSensorItems,
        Func<string> getLogText,
        Func<string> getConfigText,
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
        Logger logger)
    {
        _getSnapshot = getSnapshot;
        _getSensorItems = getSensorItems;
        _getLogText = getLogText;
        _getConfigText = getConfigText;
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
        _logger = logger;

        Text = _uiText.AppTitle;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(980, 700);
        Size = new Size(1080, 780);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10)
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        var summary = BuildSummaryTable(
            out _machineIdValue,
            out _brokerValue,
            out _mqttStatusValue,
            out _intervalValue,
            out _uptimeValue,
            out _startedAtValue,
            out _lastPublishValue,
            out _publishedCountValue,
            out _startupTaskStatusValue,
            out _configPathValue,
            out _logPathValue,
            _uiText);
        root.Controls.Add(summary, 0, 0);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        _sensorGrid = BuildSensorGrid();
        _logTextBox = CreateReadOnlyTextBox();
        _configTextBox = CreateReadOnlyTextBox();

        tabs.TabPages.Add(new TabPage(_uiText.TabSensors)
        {
            Controls = { _sensorGrid }
        });
        tabs.TabPages.Add(new TabPage(_uiText.TabLogs)
        {
            Controls = { _logTextBox }
        });
        tabs.TabPages.Add(new TabPage(_uiText.TabConfig)
        {
            Controls = { _configTextBox }
        });
        root.Controls.Add(tabs, 0, 1);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight
        };
        buttons.Controls.Add(CreateButton(_uiText.ButtonRefresh, (_, _) => RefreshAll()));
        buttons.Controls.Add(CreateButton(_uiText.ButtonReconnect, async (_, _) => await SafeRunAsync(_reconnectAsync).ConfigureAwait(true)));
        buttons.Controls.Add(CreateButton(_uiText.ButtonPublishNow, async (_, _) => await SafeRunAsync(_publishNowAsync).ConfigureAwait(true)));
        buttons.Controls.Add(CreateButton(_uiText.ButtonPublishDiscovery, async (_, _) => await SafeRunAsync(_publishDiscoveryNowAsync).ConfigureAwait(true)));
        buttons.Controls.Add(CreateButton(_uiText.ButtonRestartAsAdmin, async (_, _) => await SafeRunAsync(_restartAsAdminAsync).ConfigureAwait(true)));
        _enableStartupButton = CreateButton(_uiText.ButtonEnableStartup, async (_, _) => await EnableStartupTaskAsync().ConfigureAwait(true));
        _disableStartupButton = CreateButton(_uiText.ButtonDisableStartup, async (_, _) => await DisableStartupTaskAsync().ConfigureAwait(true));
        buttons.Controls.Add(_enableStartupButton);
        buttons.Controls.Add(_disableStartupButton);
        buttons.Controls.Add(CreateButton(_uiText.ButtonOpenConfig, (_, _) => SafeRun(_openConfigAction)));
        buttons.Controls.Add(CreateButton(_uiText.ButtonOpenLogFolder, (_, _) => SafeRun(_openLogDirectoryAction)));
        root.Controls.Add(buttons, 0, 2);

        _refreshTimer = new FormsTimer { Interval = 2000 };
        _refreshTimer.Tick += (_, _) => RefreshAll();
        _refreshTimer.Start();

        Shown += (_, _) => RefreshAll();
        FormClosed += (_, _) =>
        {
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
        };
    }

    public void RefreshAll()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        RefreshSummaryOnly();
        RefreshSensorGrid();

        _logTextBox.Text = _getLogText();
        _logTextBox.SelectionStart = 0;
        _logTextBox.SelectionLength = 0;
        _logTextBox.ScrollToCaret();

        _configTextBox.Text = _getConfigText();
    }

    public void RefreshSummaryOnly()
    {
        var snapshot = _getSnapshot();
        _machineIdValue.Text = snapshot.MachineId;
        _brokerValue.Text = snapshot.BrokerEndpoint;
        _mqttStatusValue.Text = $"{snapshot.MqttStatus} ({(snapshot.IsConnected ? _uiText.Online : _uiText.Offline)})";
        _intervalValue.Text = $"{snapshot.PublishIntervalSeconds}s";
        _uptimeValue.Text = $"{snapshot.Uptime:dd\\.hh\\:mm\\:ss}";
        _startedAtValue.Text = snapshot.StartedAtLocal.ToString("yyyy-MM-dd HH:mm:ss");
        _lastPublishValue.Text = snapshot.LastPublishAtLocal?.ToString("yyyy-MM-dd HH:mm:ss") ?? _uiText.NotAvailable;
        _publishedCountValue.Text = snapshot.TotalPublishedMetricCount.ToString();
        _startupTaskStatusValue.Text = _getStartupTaskStatusText();
        _configPathValue.Text = snapshot.ConfigFilePath;
        _logPathValue.Text = snapshot.LatestLogFilePath;
        RefreshStartupTaskButtons();
    }

    private void RefreshSensorGrid()
    {
        if (_sensorGrid.IsDisposed || _sensorGrid.Columns.Count == 0)
        {
            return;
        }

        var items = _getSensorItems();
        var rowsByKey = new Dictionary<string, DataGridViewRow>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in _sensorGrid.Rows)
        {
            if (row.Cells["key"].Value is string key)
            {
                rowsByKey[key] = row;
            }
        }

        _sensorGridUpdating = true;
        try
        {
            foreach (var item in items)
            {
                if (!rowsByKey.TryGetValue(item.Key, out var row))
                {
                    var rowIndex = _sensorGrid.Rows.Add();
                    row = _sensorGrid.Rows[rowIndex];
                    row.Cells["key"].Value = item.Key;
                }

                row.Cells["enabled"].Value = item.Enabled;
                row.Cells["name"].Value = item.DisplayName;
                row.Cells["value"].Value = item.ValueText;
                row.Cells["unit"].Value = item.Unit;
                row.Cells["available"].Value = item.Available ? _uiText.Yes : _uiText.No;
            }

            var toRemove = _sensorGrid.Rows.Cast<DataGridViewRow>()
                .Where(row =>
                {
                    var key = row.Cells["key"].Value as string;
                    return string.IsNullOrWhiteSpace(key) ||
                           items.All(item => !string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
                })
                .ToList();

            foreach (var row in toRemove)
            {
                _sensorGrid.Rows.Remove(row);
            }
        }
        finally
        {
            _sensorGridUpdating = false;
        }
    }

    private DataGridView BuildSensorGrid()
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };

        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "key",
            Visible = false
        });
        grid.Columns.Add(new DataGridViewCheckBoxColumn
        {
            Name = "enabled",
            HeaderText = _uiText.GridSend,
            FillWeight = 12
        });
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "name",
            HeaderText = _uiText.GridSensor,
            FillWeight = 30,
            ReadOnly = true
        });
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "value",
            HeaderText = _uiText.GridValue,
            FillWeight = 25,
            ReadOnly = true
        });
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "unit",
            HeaderText = _uiText.GridUnit,
            FillWeight = 15,
            ReadOnly = true
        });
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "available",
            HeaderText = _uiText.GridReadable,
            FillWeight = 18,
            ReadOnly = true
        });

        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.IsCurrentCellDirty)
            {
                grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };

        grid.CellValueChanged += async (_, args) =>
        {
            if (_sensorGridUpdating || args.RowIndex < 0)
            {
                return;
            }

            if (args.ColumnIndex != grid.Columns["enabled"].Index)
            {
                return;
            }

            var row = grid.Rows[args.RowIndex];
            var key = row.Cells["key"].Value as string;
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            var enabled = row.Cells["enabled"].Value as bool? ?? false;
            await SafeRunAsync(() => _setSensorEnabledAsync(key, enabled)).ConfigureAwait(true);
            RefreshSensorGrid();
        };

        return grid;
    }

    private static TableLayoutPanel BuildSummaryTable(
        out Label machineIdValue,
        out Label brokerValue,
        out Label mqttStatusValue,
        out Label intervalValue,
        out Label uptimeValue,
        out Label startedAtValue,
        out Label lastPublishValue,
        out Label publishedCountValue,
        out Label startupTaskStatusValue,
        out Label configPathValue,
        out Label logPathValue,
        UiText uiText)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 4
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));

        machineIdValue = AddRow(table, 0, uiText.SummaryMachineId);
        brokerValue = AddRow(table, 1, uiText.SummaryBroker);
        mqttStatusValue = AddRow(table, 2, uiText.SummaryMqtt);
        intervalValue = AddRow(table, 3, uiText.SummaryInterval);
        uptimeValue = AddRow(table, 4, uiText.SummaryUptime);
        startedAtValue = AddRow(table, 5, uiText.SummaryStartedAt);
        lastPublishValue = AddRow(table, 6, uiText.SummaryLastPublish);
        publishedCountValue = AddRow(table, 7, uiText.SummaryPublishedCount);
        startupTaskStatusValue = AddRow(table, 8, uiText.SummaryStartupTask);
        configPathValue = AddRow(table, 9, uiText.SummaryConfigPath);
        logPathValue = AddRow(table, 10, uiText.SummaryLogFile);

        return table;
    }

    private static Label AddRow(TableLayoutPanel table, int rowIndex, string key)
    {
        if (table.RowCount < rowIndex + 1)
        {
            table.RowCount = rowIndex + 1;
        }

        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var keyLabelLeft = new Label
        {
            AutoSize = true,
            Text = $"{key}:",
            Margin = new Padding(0, 4, 10, 4)
        };
        var valueLabelLeft = new Label
        {
            AutoSize = true,
            Text = "-",
            Margin = new Padding(0, 4, 15, 4)
        };
        var keyLabelRight = new Label
        {
            AutoSize = true,
            Text = string.Empty
        };
        var valueLabelRight = new Label
        {
            AutoSize = true,
            Text = string.Empty
        };

        var leftColumnRow = rowIndex % 6;
        var rightColumnRow = rowIndex % 6;
        var inRightColumn = rowIndex >= 6;

        if (!inRightColumn)
        {
            table.Controls.Add(keyLabelLeft, 0, leftColumnRow);
            table.Controls.Add(valueLabelLeft, 1, leftColumnRow);
            return valueLabelLeft;
        }

        keyLabelRight.Text = $"{key}:";
        valueLabelRight.Text = "-";
        keyLabelRight.Margin = new Padding(0, 4, 10, 4);
        valueLabelRight.Margin = new Padding(0, 4, 0, 4);
        table.Controls.Add(keyLabelRight, 2, rightColumnRow);
        table.Controls.Add(valueLabelRight, 3, rightColumnRow);
        return valueLabelRight;
    }

    private static TextBox CreateReadOnlyTextBox()
    {
        return new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            ReadOnly = true,
            WordWrap = false,
            Font = new Font("Consolas", 9F)
        };
    }

    private static Button CreateButton(string text, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Margin = new Padding(0, 0, 8, 0)
        };
        button.Click += onClick;
        return button;
    }

    private void SafeRun(Action action)
    {
        try
        {
            action();
            if (!IsDisposed && !Disposing)
            {
                RefreshAll();
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Status form action failed.", ex);
        }
    }

    private async Task SafeRunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
            if (!IsDisposed && !Disposing)
            {
                RefreshAll();
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Status form async action failed.", ex);
        }
    }

    private void RefreshStartupTaskButtons()
    {
        bool enabled;
        try
        {
            enabled = _getStartupTaskEnabled();
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to query startup task status.", ex);
            _enableStartupButton.Text = _uiText.ButtonEnableStartup;
            _disableStartupButton.Text = _uiText.ButtonDisableStartup;
            return;
        }

        _enableStartupButton.Text = enabled ? _uiText.StartupButtonEnabledChecked : _uiText.StartupButtonEnabledUnchecked;
        _disableStartupButton.Text = enabled ? _uiText.StartupButtonDisabledUnchecked : _uiText.StartupButtonDisabledChecked;
    }

    private async Task EnableStartupTaskAsync()
    {
        try
        {
            await _enableStartupTaskAsync().ConfigureAwait(true);
            RefreshAll();
            MessageBox.Show(this, _uiText.StartupEnabledMessage, "WinMqttAgent", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            _logger.Error("Enable startup task failed.", ex);
            MessageBox.Show(this, _uiText.StartupEnableFailed(ex.Message), "WinMqttAgent", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task DisableStartupTaskAsync()
    {
        try
        {
            await _disableStartupTaskAsync().ConfigureAwait(true);
            RefreshAll();
            MessageBox.Show(this, _uiText.StartupDisabledMessage, "WinMqttAgent", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            _logger.Error("Disable startup task failed.", ex);
            MessageBox.Show(this, _uiText.StartupDisableFailed(ex.Message), "WinMqttAgent", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
