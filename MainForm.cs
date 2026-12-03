using System.Text;
using OmronNxEipTool.Models;
using OmronNxEipTool.Protocol;

namespace OmronNxEipTool;

public sealed class MainForm : Form
{
    // 固定对应 NX1P2 中的全局变量名（UTF-8 编码走 CIP 0x91 符号段）
    private const string NodeTag = "节点地址";
    private const string TriggerTag = "读取名称按钮";
    private const string ResultTag = "DeviceName";
    private const int DefaultSdoWaitMs = 300;

    private readonly OmronEipClient _client = new();
    private readonly AppConfig _config;

    // 连接区
    private TextBox _txtIp = null!;
    private NumericUpDown _numPort = null!;
    private ComboBox _cboMode = null!;
    private Button _btnConnect = null!;
    private Button _btnGuide = null!;
    private Label _lblStatus = null!;

    // 顶部大字号展示区
    private Label _lblHeroTag = null!;
    private TextBox _txtHeroValue = null!;
    private Button _btnCopyHero = null!;
    private Button _btnClearHero = null!;

    // 目标节点读取区
    private NumericUpDown _numTargetNode = null!;
    private Button _btnReadNodeName = null!;

    // 节点扫描地址表
    private DataGridView _nodeGrid = null!;
    private Button _btnClearNodeGrid = null!;
    private CheckBox _chkAutoClearOnFail = null!;

    private bool _isBusyIo;

    private static readonly Color BgMain = Color.FromArgb(244, 246, 249);
    private static readonly Color BgCard = Color.White;
    private static readonly Color BgControlTint = Color.FromArgb(246, 250, 255);
    private static readonly Color AccentBlue = Color.FromArgb(0, 91, 172);
    private static readonly Color SuccessGreen = Color.FromArgb(21, 128, 61);
    private static readonly Color DangerRed = Color.FromArgb(185, 28, 28);
    private static readonly Color WarnAmber = Color.FromArgb(180, 83, 9);
    private static readonly Color BorderColor = Color.FromArgb(214, 222, 232);

    public MainForm()
    {
        _config = AppConfig.Load();
        InitializeUi();
        LoadConfigToUi();
    }

    private void InitializeUi()
    {
        Text = "欧姆龙 NX1P2 EtherCAT 节点设备名称读取工具 v1.5.1";
        if (!string.IsNullOrEmpty(Environment.ProcessPath))
        {
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        }
        Size = new Size(1060, 720);
        MinimumSize = new Size(920, 580);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = BgMain;
        Font = new Font("Microsoft YaHei UI", 9.5f);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            ColumnCount = 1,
            RowCount = 4,
            BackColor = BgMain
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 0: 连接栏
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 1: 大字号结果
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 2: 目标节点号读取栏
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 3: 节点扫描地址表（占满下方全部空间）
        Controls.Add(root);

        // ================= 1. 顶部连接栏（单行不换行 + 清晰状态行） =================
        var connCard = CreateCardPanel(autoSize: true);
        connCard.Padding = new Padding(16, 12, 16, 12);
        connCard.Margin = new Padding(0, 0, 0, 12);

        var connLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2
        };
        connLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        connLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        connLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        connCard.Controls.Add(connLayout);

        var connRow1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 6)
        };

        connRow1.Controls.Add(MakeLabel("PLC IP:"));
        _txtIp = new TextBox { Width = 140, Margin = new Padding(0, 5, 14, 5) };
        connRow1.Controls.Add(_txtIp);

        connRow1.Controls.Add(MakeLabel("端口:"));
        _numPort = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Value = 44818,
            Width = 88,
            Margin = new Padding(0, 5, 14, 5)
        };
        connRow1.Controls.Add(_numPort);

        connRow1.Controls.Add(MakeLabel("模式:"));
        _cboMode = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 162,
            Margin = new Padding(0, 5, 14, 5)
        };
        _cboMode.Items.AddRange(new object[]
        {
            "自动识别 (推荐)",
            "直连 UCMM",
            "路由封装 (0x52)"
        });
        connRow1.Controls.Add(_cboMode);

        _btnConnect = MakeButton("连接 PLC", AccentBlue, Color.White);
        _btnConnect.Click += async (_, _) => await ToggleConnectAsync();
        connRow1.Controls.Add(_btnConnect);

        _btnGuide = MakeButton("配置指南", Color.FromArgb(238, 243, 249), AccentBlue);
        _btnGuide.Margin = new Padding(0, 2, 0, 4);
        _btnGuide.Click += (_, _) => ShowSetupGuide();
        connRow1.Controls.Add(_btnGuide);

        _lblStatus = new Label
        {
            AutoSize = true,
            Text = "● 未连接（请填写 NX1P2 的 IP 地址并点击“连接 PLC”）",
            ForeColor = Color.FromArgb(100, 116, 139),
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
            Padding = new Padding(2, 4, 2, 2),
            Margin = new Padding(0)
        };

        connLayout.Controls.Add(connRow1, 0, 0);
        connLayout.Controls.Add(_lblStatus, 0, 1);
        root.Controls.Add(connCard, 0, 0);

        // ================= 2. 大字号读取结果横幅 =================
        var heroCard = CreateCardPanel(autoSize: true);
        heroCard.Padding = new Padding(16, 12, 16, 12);
        heroCard.Margin = new Padding(0, 0, 0, 12);

        var heroLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 2
        };
        heroLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heroLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroCard.Controls.Add(heroLayout);

        _lblHeroTag = new Label
        {
            AutoSize = true,
            Text = $"当前设备名称 ({ResultTag})：",
            ForeColor = Color.FromArgb(71, 85, 105),
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6)
        };
        heroLayout.Controls.Add(_lblHeroTag, 0, 0);

        _txtHeroValue = new TextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Consolas", 15f, FontStyle.Bold),
            Text = "",
            PlaceholderText = "请输入目标节点号并点击查找",
            Margin = new Padding(0, 2, 12, 2)
        };
        heroLayout.Controls.Add(_txtHeroValue, 0, 1);

        _btnCopyHero = MakeButton("复制内容", Color.FromArgb(238, 243, 249), AccentBlue);
        _btnCopyHero.Margin = new Padding(0, 0, 10, 0);
        _btnCopyHero.Click += (_, _) =>
        {
            if (!_isBusyIo && !string.IsNullOrEmpty(_txtHeroValue.Text) && _txtHeroValue.Text != "查找设备中...")
            {
                Clipboard.SetText(_txtHeroValue.Text);
            }
        };
        heroLayout.Controls.Add(_btnCopyHero, 1, 1);

        _btnClearHero = MakeButton("清除显示", Color.FromArgb(255, 247, 237), WarnAmber);
        _btnClearHero.Margin = new Padding(0);
        _btnClearHero.Click += (_, _) => ClearHeroDisplay();
        heroLayout.Controls.Add(_btnClearHero, 2, 1);

        root.Controls.Add(heroCard, 0, 1);

        // ================= 3. 目标节点读取栏 =================
        var nodeCard = CreateCardPanel(autoSize: true, backColor: BgControlTint);
        nodeCard.Padding = new Padding(16, 12, 16, 12);
        nodeCard.Margin = new Padding(0, 0, 0, 12);

        var nodeRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0)
        };

        nodeRow.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "EtherCAT 节点设备名称读取",
            Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
            ForeColor = AccentBlue,
            Margin = new Padding(0, 8, 22, 4)
        });

        nodeRow.Controls.Add(MakeLabel("目标节点号:"));
        _numTargetNode = new NumericUpDown
        {
            Minimum = 0,
            Maximum = 65535,
            Value = 2,
            Width = 104,
            Margin = new Padding(0, 6, 14, 6)
        };
        _numTargetNode.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _btnReadNodeName.Enabled)
            {
                e.SuppressKeyPress = true;
                await TriggerAndReadNodeAsync((int)_numTargetNode.Value);
            }
        };
        nodeRow.Controls.Add(_numTargetNode);

        _btnReadNodeName = MakeButton("▶ 查找设备名称", AccentBlue, Color.White);
        _btnReadNodeName.Enabled = false;
        _btnReadNodeName.Click += async (_, _) => await TriggerAndReadNodeAsync((int)_numTargetNode.Value);
        nodeRow.Controls.Add(_btnReadNodeName);

        nodeCard.Controls.Add(nodeRow);
        root.Controls.Add(nodeCard, 0, 2);

        // ================= 4. 主区域：节点扫描地址表（占满下方全部空间） =================
        var tableCard = CreateCardPanel(autoSize: false);
        tableCard.Dock = DockStyle.Fill;
        tableCard.Margin = new Padding(0);
        tableCard.Padding = new Padding(16, 12, 16, 14);
        root.Controls.Add(tableCard, 0, 3);

        var nodeTabLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2
        };
        nodeTabLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        nodeTabLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        nodeTabLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        tableCard.Controls.Add(nodeTabLayout);

        var nodeResultBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        nodeResultBar.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "节点扫描地址表",
            Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 41, 59),
            Margin = new Padding(0, 8, 18, 4)
        });

        _btnClearNodeGrid = MakeButton("清空节点表", Color.FromArgb(255, 247, 237), WarnAmber);
        _btnClearNodeGrid.Click += (_, _) =>
        {
            _nodeGrid.Rows.Clear();
            ClearHeroDisplay();
        };
        nodeResultBar.Controls.Add(_btnClearNodeGrid);

        _chkAutoClearOnFail = new CheckBox
        {
            AutoSize = true,
            Text = "读不到/失败时自动清空旧值",
            Checked = true,
            ForeColor = Color.FromArgb(51, 65, 85),
            Margin = new Padding(10, 9, 0, 4)
        };
        _chkAutoClearOnFail.CheckedChanged += (_, _) => SaveUiToConfig();
        nodeResultBar.Controls.Add(_chkAutoClearOnFail);

        nodeTabLayout.Controls.Add(nodeResultBar, 0, 0);

        _nodeGrid = CreateStyledGrid();
        _nodeGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Node", HeaderText = "节点号", FillWeight = 14 });
        _nodeGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "DeviceName", HeaderText = "设备名称（双击复制）", FillWeight = 38 });
        _nodeGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Time", HeaderText = "读取时间", FillWeight = 16 });
        _nodeGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "状态", FillWeight = 32 });

        var ctxMenu = new ContextMenuStrip();
        ctxMenu.Items.Add("重新查找该节点", null, async (_, _) => await ReReadSelectedNodeAsync());
        ctxMenu.Items.Add("复制设备名称", null, (_, _) => CopySelectedNodeName());
        ctxMenu.Items.Add(new ToolStripSeparator());
        ctxMenu.Items.Add("删除该行", null, (_, _) => RemoveSelectedNodeRow());
        _nodeGrid.ContextMenuStrip = ctxMenu;

        _nodeGrid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                _nodeGrid.ClearSelection();
                _nodeGrid.Rows[e.RowIndex].Selected = true;
                _nodeGrid.CurrentCell = _nodeGrid.Rows[e.RowIndex].Cells[0];
            }
        };
        _nodeGrid.SelectionChanged += (_, _) => UpdateHeroFromSelectedNodeRow();
        _nodeGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0) CopySelectedNodeName();
        };
        nodeTabLayout.Controls.Add(_nodeGrid, 0, 1);

        FormClosing += async (_, _) =>
        {
            SaveUiToConfig();
            await _client.DisconnectAsync();
            _client.Dispose();
        };
    }

    private void LoadConfigToUi()
    {
        _txtIp.Text = _config.PlcIp;
        _numPort.Value = Math.Clamp(_config.PlcPort, 1, 65535);
        _cboMode.SelectedIndex = Math.Clamp(_config.TransportModeIndex, 0, 2);
        _chkAutoClearOnFail.Checked = _config.AutoClearOnReadFail;
        _numTargetNode.Value = Math.Clamp(_config.LastNodeNumber, 0, 65535);
    }

    private void SaveUiToConfig()
    {
        _config.PlcIp = _txtIp.Text.Trim();
        _config.PlcPort = (int)_numPort.Value;
        _config.TransportModeIndex = _cboMode.SelectedIndex;
        _config.AutoClearOnReadFail = _chkAutoClearOnFail.Checked;
        _config.LastNodeNumber = (int)_numTargetNode.Value;
        _config.Save();
    }

    private async Task ToggleConnectAsync()
    {
        if (_client.IsConnected)
        {
            await _client.DisconnectAsync();
            SetConnectedUi(false, null);
            if (_chkAutoClearOnFail.Checked)
            {
                ClearHeroDisplay();
            }
            return;
        }

        string ip = _txtIp.Text.Trim();
        int port = (int)_numPort.Value;
        if (string.IsNullOrWhiteSpace(ip))
        {
            MessageBox.Show("请先填写 NX1P2 的 IP 地址。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SaveUiToConfig();
        _btnConnect.Enabled = false;
        _lblStatus.Text = $"● 正在连接 {ip}:{port} ...";
        _lblStatus.ForeColor = AccentBlue;

        try
        {
            var identity = await _client.ConnectAsync(ip, port);
            SetConnectedUi(true, identity);

            // 连接后自动查找当前目标节点一次
            await TriggerAndReadNodeAsync((int)_numTargetNode.Value);
        }
        catch (Exception ex)
        {
            SetConnectedUi(false, null);
            if (_chkAutoClearOnFail.Checked)
            {
                ClearHeroDisplay();
            }
            MessageBox.Show(
                $"无法连接到 {ip}:{port}\n\n原因：{ex.Message}\n\n请检查：\n1. 网线是否连通、本机 IP 与 NX1P2 是否在同一网段\n2. 能否 ping 通 {ip}\n3. 防火墙是否拦截 TCP 44818 端口",
                "连接失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            _btnConnect.Enabled = true;
        }
    }

    private void SetConnectedUi(bool connected, PlcIdentityInfo? identity)
    {
        _txtIp.Enabled = !connected;
        _numPort.Enabled = !connected;
        _btnReadNodeName.Enabled = connected;

        if (connected)
        {
            _btnConnect.Text = "断开连接";
            _btnConnect.BackColor = DangerRed;
            _lblStatus.ForeColor = SuccessGreen;
            _lblStatus.Text = identity != null
                ? $"● 已连接 {_client.Host}:{_client.Port}  |  {identity.Summary}"
                : $"● 已连接 {_client.Host}:{_client.Port}";
        }
        else
        {
            _btnConnect.Text = "连接 PLC";
            _btnConnect.BackColor = AccentBlue;
            _lblStatus.ForeColor = Color.FromArgb(100, 116, 139);
            _lblStatus.Text = "● 未连接";
        }
    }

    // ================= 核心：清空旧值显示“查找设备中...” -> 写节点地址 -> 触发读取名称按钮 -> 读 DeviceName =================

    private async Task TriggerAndReadNodeAsync(int nodeNum)
    {
        if (!_client.IsConnected || _isBusyIo) return;

        SaveUiToConfig();
        _isBusyIo = true;
        _btnReadNodeName.Enabled = false;
        _btnReadNodeName.Text = "查找设备中...";

        // 每次点击查找时，立刻清空上一轮查出来的字符串，显示“查找设备中...”
        _lblHeroTag.Text = $"节点 {nodeNum} → {ResultTag}：";
        _txtHeroValue.ForeColor = AccentBlue;
        _txtHeroValue.Text = "查找设备中...";
        _txtHeroValue.Refresh();
        MarkNodeRowSearching(nodeNum);
        await Task.Yield();

        try
        {
            var mode = (CipTransportMode)_cboMode.SelectedIndex;

            // 1. 拉低触发按钮，确保产生上升沿
            var rOff1 = await _client.WriteBoolAsync(TriggerTag, false, mode);
            if (!rOff1.Success)
            {
                UpsertNodeScanRow(nodeNum, "", $"写 {TriggerTag}=OFF 失败：{rOff1.ErrorMessage}", false);
                UpdateHeroDirect($"节点 {nodeNum} → {ResultTag}", "", $"失败：{rOff1.ErrorMessage}");
                return;
            }

            // 2. 写入目标节点号
            var rNode = await _client.WriteIntegerAutoTypeAsync(NodeTag, nodeNum, mode);
            if (!rNode.Success)
            {
                UpsertNodeScanRow(nodeNum, "", $"写 {NodeTag}={nodeNum} 失败：{rNode.ErrorMessage}", false);
                UpdateHeroDirect($"节点 {nodeNum} → {ResultTag}", "", $"失败：{rNode.ErrorMessage}");
                return;
            }

            await Task.Delay(60);

            // 3. 置位触发按钮，触发 EC_CoESDORead
            var rOn = await _client.WriteBoolAsync(TriggerTag, true, mode);
            if (!rOn.Success)
            {
                UpsertNodeScanRow(nodeNum, "", $"写 {TriggerTag}=ON 失败：{rOn.ErrorMessage}", false);
                UpdateHeroDirect($"节点 {nodeNum} → {ResultTag}", "", $"失败：{rOn.ErrorMessage}");
                return;
            }

            // 4. 等待 EtherCAT SDO 完成
            await Task.Delay(DefaultSdoWaitMs);

            // 5. 读取设备名称
            var rRead = await _client.ReadTagAsync(ResultTag, mode);

            // 6. 自动复位触发按钮回 OFF
            await _client.WriteBoolAsync(TriggerTag, false, mode);

            if (rRead.Success)
            {
                string val = rRead.ValueText;
                string statusText = string.IsNullOrEmpty(val) ? "查找成功（空字符串）" : "查找成功";
                UpsertNodeScanRow(nodeNum, val, statusText, true);
                UpdateHeroDirect($"节点 {nodeNum} → {ResultTag}", val, statusText);
            }
            else
            {
                UpsertNodeScanRow(nodeNum, "", rRead.ErrorMessage, false);
                UpdateHeroDirect($"节点 {nodeNum} → {ResultTag}", "", rRead.ErrorMessage);
            }
        }
        finally
        {
            _isBusyIo = false;
            _btnReadNodeName.Text = "▶ 查找设备名称";
            if (_client.IsConnected) _btnReadNodeName.Enabled = true;
        }
    }

    private void MarkNodeRowSearching(int nodeNum)
    {
        string nodeStr = nodeNum.ToString();
        foreach (DataGridViewRow row in _nodeGrid.Rows)
        {
            if (string.Equals(Convert.ToString(row.Cells["Node"].Value), nodeStr, StringComparison.Ordinal))
            {
                row.Cells["DeviceName"].Value = "";
                row.Cells["Status"].Value = "查找设备中...";
                row.Cells["Status"].Style.ForeColor = AccentBlue;
                break;
            }
        }
    }

    private void UpsertNodeScanRow(int nodeNum, string deviceName, string status, bool ok)
    {
        string nodeStr = nodeNum.ToString();
        string now = DateTime.Now.ToString("HH:mm:ss.fff");

        DataGridViewRow? target = null;
        foreach (DataGridViewRow row in _nodeGrid.Rows)
        {
            if (string.Equals(Convert.ToString(row.Cells["Node"].Value), nodeStr, StringComparison.Ordinal))
            {
                target = row;
                break;
            }
        }

        if (target == null)
        {
            int idx = _nodeGrid.Rows.Add(nodeStr, deviceName, now, status);
            target = _nodeGrid.Rows[idx];
        }
        else
        {
            if (ok || _chkAutoClearOnFail.Checked)
            {
                target.Cells["DeviceName"].Value = deviceName;
            }
            target.Cells["Time"].Value = now;
            target.Cells["Status"].Value = status;
        }

        target.Cells["Status"].Style.ForeColor = ok ? SuccessGreen : DangerRed;
        _nodeGrid.ClearSelection();
        target.Selected = true;
        _nodeGrid.CurrentCell = target.Cells[0];
    }

    private async Task ReReadSelectedNodeAsync()
    {
        if (_nodeGrid.SelectedRows.Count == 0) return;
        string nodeText = Convert.ToString(_nodeGrid.SelectedRows[0].Cells["Node"].Value) ?? "";
        if (int.TryParse(nodeText, out int nodeNum))
        {
            _numTargetNode.Value = Math.Clamp(nodeNum, 0, 65535);
            await TriggerAndReadNodeAsync(nodeNum);
        }
    }

    private void RemoveSelectedNodeRow()
    {
        if (_nodeGrid.SelectedRows.Count == 0) return;
        int idx = _nodeGrid.SelectedRows[0].Index;
        _nodeGrid.Rows.RemoveAt(idx);
        UpdateHeroFromSelectedNodeRow();
    }

    private void CopySelectedNodeName()
    {
        if (_nodeGrid.SelectedRows.Count == 0) return;
        var row = _nodeGrid.SelectedRows[0];
        string val = Convert.ToString(row.Cells["DeviceName"].Value) ?? "";
        if (!string.IsNullOrEmpty(val))
        {
            Clipboard.SetText(val);
        }
    }

    private void ClearHeroDisplay()
    {
        _txtHeroValue.ForeColor = Color.FromArgb(15, 23, 42);
        _txtHeroValue.Text = "";
        _txtHeroValue.PlaceholderText = "已清除显示";
        if (_nodeGrid.SelectedRows.Count > 0)
        {
            var row = _nodeGrid.SelectedRows[0];
            row.Cells["DeviceName"].Value = "";
            row.Cells["Status"].Value = "已清除显示";
            row.Cells["Status"].Style.ForeColor = Color.FromArgb(100, 116, 139);
        }
    }

    private void UpdateHeroDirect(string title, string value, string status)
    {
        _lblHeroTag.Text = $"{title}：";
        _txtHeroValue.ForeColor = Color.FromArgb(15, 23, 42);
        _txtHeroValue.Text = value;
        if (string.IsNullOrEmpty(value))
        {
            _txtHeroValue.PlaceholderText = string.IsNullOrEmpty(status) ? "暂无数据" : status;
        }
    }

    private void UpdateHeroFromSelectedNodeRow()
    {
        if (_isBusyIo) return;

        if (_nodeGrid.SelectedRows.Count == 0)
        {
            _lblHeroTag.Text = $"当前设备名称 ({ResultTag})：";
            _txtHeroValue.ForeColor = Color.FromArgb(15, 23, 42);
            _txtHeroValue.Text = "";
            _txtHeroValue.PlaceholderText = "请输入目标节点号并点击查找";
            return;
        }

        var row = _nodeGrid.SelectedRows[0];
        string node = Convert.ToString(row.Cells["Node"].Value) ?? "";
        string val = Convert.ToString(row.Cells["DeviceName"].Value) ?? "";
        string status = Convert.ToString(row.Cells["Status"].Value) ?? "";
        UpdateHeroDirect($"节点 {node} → {ResultTag}", val, status);
    }

    private void ShowSetupGuide()
    {
        const string guide =
            "本工具已直接绑定你 NX1P2 中的 3 个全局变量（UTF-8 中文变量通信）：\n\n" +
            "  1. 节点地址      （UINT，接 EC_CoESDORead 的 NodeAdr）\n" +
            "  2. 读取名称按钮  （BOOL，接 EC_CoESDORead 的 Execute）\n" +
            "  3. DeviceName    （STRING，接 EC_CoESDORead 的 ReadDat）\n\n" +
            "请确认这 3 个变量均在 Sysmac Studio 的“全局变量”中，且：\n" +
            "  • 网络公开（Network Publish）均为【仅公开 (Publish Only)】\n" +
            "  • 已同步下载到 NX1P2\n\n" +
            "用法：\n" +
            "  • 连接 PLC 后，输入“目标节点号”按回车或点“▶ 查找设备名称”，即可自动切换并汇总到“节点扫描地址表”。";

        MessageBox.Show(guide, "NX1P2 配置指南", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static DataGridView CreateStyledGrid()
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            ReadOnly = true,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            GridColor = Color.FromArgb(232, 236, 242),
            EnableHeadersVisualStyles = false
        };
        g.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(241, 245, 249);
        g.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(30, 41, 59);
        g.ColumnHeadersDefaultCellStyle.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        g.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        g.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 7, 6, 7);
        g.DefaultCellStyle.Padding = new Padding(4, 3, 4, 3);
        g.RowTemplate.Height = 34;
        g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(248, 250, 252);
        return g;
    }

    private static Panel CreateCardPanel(bool autoSize, Color? backColor = null)
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoSize = autoSize,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = backColor ?? BgCard
        };
        panel.Resize += (_, _) => panel.Invalidate();
        panel.Paint += (s, e) =>
        {
            if (s is Panel p)
            {
                using var pen = new Pen(BorderColor);
                e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            }
        };
        return panel;
    }

    private static Label MakeLabel(string text) => new()
    {
        AutoSize = true,
        Text = text,
        ForeColor = Color.FromArgb(51, 65, 85),
        Margin = new Padding(0, 9, 6, 4)
    };

    private static Button MakeButton(string text, Color back, Color fore)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 34),
            Padding = new Padding(14, 5, 14, 5),
            BackColor = back,
            ForeColor = fore,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold),
            Margin = new Padding(0, 2, 10, 4)
        };
        btn.FlatAppearance.BorderColor = BorderColor;
        btn.FlatAppearance.BorderSize = back == AccentBlue || back == SuccessGreen || back == DangerRed ? 0 : 1;
        return btn;
    }
}
