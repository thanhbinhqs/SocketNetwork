using Serilog.Events;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Core.Models;
using SocketNetwork.Infrastructure.Logging;

namespace SocketNetwork.UI;

/// <summary>
/// Main form của ứng dụng SocketNetwork.
/// Xây dựng UI programmatically do WinForms Designer không khả dụng trên Linux.
/// 
/// Layout:
///   ┌─────────────────────────────────────────────┐
///   │  Node List  │       Log Console              │
///   │  ┌────────┐ │  ┌──────────────────────────┐ │
///   │  │Node 1  │ │  │[12:00:01 INF] Connected │ │
///   │  │Node 2  │ │  │[12:00:02 INF] Data recv│ │
///   │  │Node 3  │ │  │                         │ │
///   │  └────────┘ │  └──────────────────────────┘ │
///   ├─────────────────────────────────────────────┤
///   │  Node ID: [______]  [Start] [Stop]          │
///   └─────────────────────────────────────────────┘
/// </summary>
public class MainForm : Form
{
    // ---- Services (injected via DI) ----
    private readonly IDiscoveryService _discoveryService;
    private readonly ISocketService _socketService;
    private readonly IConfigService _configService;
    private readonly INodePersistenceService _nodePersistenceService;

    // ---- UI Controls ----
    private ListBox _nodeListBox = null!;
    private RichTextBox _logConsole = null!;
    private TextBox _nodeIdTextBox = null!;
    private TextBox _tcpPortTextBox = null!;
    private Button _startButton = null!;
    private Button _stopButton = null!;
    private Label _statusLabel = null!;
    private System.Windows.Forms.Timer _uiTimer = null!;

    // ---- Log Sink (injected sau khi host khởi tạo) ----
    private UILogSink? _uiLogSink;

    // ---- State ----
    private CancellationTokenSource? _cts;
    private bool _isRunning;

    public MainForm(
        IDiscoveryService discoveryService,
        ISocketService socketService,
        IConfigService configService,
        INodePersistenceService nodePersistenceService)
    {
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _socketService = socketService ?? throw new ArgumentNullException(nameof(socketService));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _nodePersistenceService = nodePersistenceService ?? throw new ArgumentNullException(nameof(nodePersistenceService));

        InitializeCustomComponents();
        WireEvents();
    }

    /// <summary>
    /// Inject UILogSink sau khi host đã build (vì Serilog cần config từ DI).
    /// </summary>
    public void SetLogSink(UILogSink sink)
    {
        _uiLogSink = sink;
    }

    // ===================================================================
    // Form Lifecycle — Start/Stop services
    // ===================================================================
    private async void MainForm_Load(object? sender, EventArgs e)
    {
        LogInfo("SocketNetwork ready. Click [Start] to begin discovery.");

        // Cập nhật UI từ config
        _nodeIdTextBox.Text = _configService.GetNodeId();
        _tcpPortTextBox.Text = _configService.GetTcpPort().ToString();

        // Load persisted nodes từ file
        try
        {
            var savedNodes = await _nodePersistenceService.LoadNodesAsync();
            if (savedNodes.Count > 0)
            {
                LogInfo($"Loaded {savedNodes.Count} nodes from persistence file.");
            }
        }
        catch (Exception ex)
        {
            LogWarn($"Failed to load persisted nodes: {ex.Message}");
        }
    }

    private async void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        await StopServicesAsync();
    }

    // ===================================================================
    // Start / Stop
    // ===================================================================
    private async void StartButton_Click(object? sender, EventArgs e)
    {
        if (_isRunning) return;

        try
        {
            _cts = new CancellationTokenSource();

            // Cập nhật node ID nếu người dùng thay đổi
            var nodeId = _nodeIdTextBox.Text.Trim();
            if (string.IsNullOrEmpty(nodeId))
            {
                LogWarn("Node ID cannot be empty!");
                return;
            }

            LogInfo($"Starting services (Node ID: {nodeId}, Port: {_tcpPortTextBox.Text})...");

            // Start TCP Server + UDP Discovery đồng thời
            await Task.WhenAll(
                _socketService.StartServerAsync(_cts.Token),
                _discoveryService.StartDiscoveryAsync(_cts.Token)
            );

            _isRunning = true;
            UpdateUIState();
            LogInfo("Services started successfully.");
        }
        catch (Exception ex)
        {
            LogError($"Failed to start services: {ex.Message}");
        }
    }

    private async void StopButton_Click(object? sender, EventArgs e)
    {
        await StopServicesAsync();
    }

    private async Task StopServicesAsync()
    {
        if (!_isRunning && _cts is null) return;

        try
        {
            LogInfo("Stopping services...");

            if (_cts is not null)
            {
                await _cts.CancelAsync();
            }

            await Task.WhenAll(
                _socketService.StopServerAsync(),
                _discoveryService.StopDiscoveryAsync()
            );

            _isRunning = false;
            _cts?.Dispose();
            _cts = null;
            UpdateUIState();
            LogInfo("Services stopped.");
        }
        catch (Exception ex)
        {
            LogError($"Error stopping services: {ex.Message}");
        }
    }

    // ===================================================================
    // UI Timer — Poll logs và node list định kỳ
    // ===================================================================
    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        // Drain logs từ UILogSink (thread-safe queue)
        if (_uiLogSink is not null)
        {
            var entries = _uiLogSink.DrainAll();
            foreach (var entry in entries)
            {
                AppendLogToConsole(entry);
            }
        }

        // Cập nhật online nodes
        RefreshNodeList();
    }

    private void RefreshNodeList()
    {
        var nodes = _discoveryService.GetOnlineNodes();
        var nodeStrings = nodes.Values
            .Where(n => n.IsOnline && n.NodeId != _configService.GetNodeId())
            .Select(n => $"{n.NodeName} ({n.IPAddress}:{n.Port}) - Last: {n.LastSeen:HH:mm:ss}")
            .ToList();

        // Chỉ update nếu danh sách thay đổi (tránh flicker)
        var currentItems = _nodeListBox.Items.Cast<string>().ToList();
        if (!nodeStrings.SequenceEqual(currentItems))
        {
            _nodeListBox.Invoke(() =>
            {
                _nodeListBox.Items.Clear();
                foreach (var ns in nodeStrings)
                {
                    _nodeListBox.Items.Add(ns);
                }
            });
        }
    }

    // ===================================================================
    // Event Wiring — Discovery + Socket events
    // ===================================================================
    private void WireEvents()
    {
        _discoveryService.OnNodeDiscovered += OnNodeDiscoveredAsync;
        _discoveryService.OnNodeLost += OnNodeLostAsync;
    }

    private async Task OnNodeDiscoveredAsync(NodeInfo node)
    {
        AppendLogSafe($"Node discovered: {node.NodeName} @ {node.IPAddress}:{node.Port}", LogEventLevel.Information);
        await Task.CompletedTask;
    }

    private async Task OnNodeLostAsync(NodeInfo node)
    {
        AppendLogSafe($"Node lost: {node.NodeName} @ {node.IPAddress}:{node.Port}", LogEventLevel.Warning);
        await Task.CompletedTask;
    }

    // ===================================================================
    // Thread-safe Logging
    // ===================================================================

    /// <summary>
    /// Ghi log từ event handlers (background thread) — dùng Invoke nếu cần.
    /// </summary>
    private void AppendLogSafe(string message, LogEventLevel level = LogEventLevel.Information)
    {
        if (_logConsole.InvokeRequired)
        {
            _logConsole.Invoke(() => AppendLogToConsole(new LogEntry(DateTime.Now, level, message, null)));
        }
        else
        {
            AppendLogToConsole(new LogEntry(DateTime.Now, level, message, null));
        }
    }

    private void AppendLogToConsole(LogEntry entry)
    {
        var levelTag = entry.Level switch
        {
            LogEventLevel.Debug => "DBG",
            LogEventLevel.Information => "INF",
            LogEventLevel.Warning => "WRN",
            LogEventLevel.Error => "ERR",
            LogEventLevel.Fatal => "FTL",
            _ => "???"
        };

        var color = entry.Level switch
        {
            LogEventLevel.Debug => Color.Gray,
            LogEventLevel.Information => Color.White,
            LogEventLevel.Warning => Color.Orange,
            LogEventLevel.Error => Color.Red,
            LogEventLevel.Fatal => Color.DarkRed,
            _ => Color.White
        };

        _logConsole.SelectionStart = _logConsole.TextLength;
        _logConsole.SelectionLength = 0;
        _logConsole.SelectionColor = color;
        _logConsole.AppendText($"[{entry.Timestamp:HH:mm:ss} {levelTag}] {entry.Message}\r\n");

        if (!string.IsNullOrEmpty(entry.Exception))
        {
            _logConsole.SelectionStart = _logConsole.TextLength;
            _logConsole.SelectionColor = Color.DarkRed;
            _logConsole.AppendText($"  {entry.Exception}\r\n");
        }

        _logConsole.SelectionStart = _logConsole.TextLength;
        _logConsole.ScrollToCaret();

        // Giới hạn dòng log để tránh memory leak
        if (_logConsole.Lines.Length > 5000)
        {
            _logConsole.Select(0, _logConsole.GetFirstCharIndexFromLine(1000));
            _logConsole.SelectedText = "";
        }
    }

    private void LogInfo(string message) => AppendLogSafe(message, LogEventLevel.Information);
    private void LogWarn(string message) => AppendLogSafe(message, LogEventLevel.Warning);
    private void LogError(string message) => AppendLogSafe(message, LogEventLevel.Error);

    // ===================================================================
    // UI State Management
    // ===================================================================
    private void UpdateUIState()
    {
        _startButton.Enabled = !_isRunning;
        _stopButton.Enabled = _isRunning;
        _nodeIdTextBox.Enabled = !_isRunning;
        _tcpPortTextBox.Enabled = !_isRunning;
        _statusLabel.Text = _isRunning ? "● Running" : "○ Stopped";
        _statusLabel.ForeColor = _isRunning ? Color.LimeGreen : Color.Gray;
    }

    // ===================================================================
    // UI Layout — Built programmatically (no Designer on Linux)
    // ===================================================================
    private void InitializeCustomComponents()
    {
        this.Text = "SocketNetwork - Real-time Node Communication";
        this.Size = new Size(1100, 700);
        this.MinimumSize = new Size(800, 500);
        this.BackColor = Color.FromArgb(30, 30, 30);
        this.ForeColor = Color.White;
        this.StartPosition = FormStartPosition.CenterScreen;
        this.Load += MainForm_Load;
        this.FormClosing += MainForm_FormClosing;

        // ---- Main Split Container: Node List (left) | Log Console (right) ----
        var mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            SplitterDistance = 280,
            Panel1MinSize = 200,
            Panel2MinSize = 400,
            BackColor = Color.FromArgb(45, 45, 45),
            SplitterWidth = 2
        };

        // ========== LEFT PANEL: Node List ==========
        var leftPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(5) };

        var nodeListLabel = new Label
        {
            Text = "Online Nodes",
            ForeColor = Color.Cyan,
            Font = new Font("Consolas", 10, FontStyle.Bold),
            Dock = DockStyle.Top,
            Height = 25
        };

        _nodeListBox = new ListBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(40, 40, 40),
            ForeColor = Color.LightGreen,
            Font = new Font("Consolas", 9),
            BorderStyle = BorderStyle.None,
            IntegralHeight = false
        };

        leftPanel.Controls.Add(_nodeListBox);
        leftPanel.Controls.Add(nodeListLabel);
        mainSplit.Panel1.Controls.Add(leftPanel);

        // ========== RIGHT PANEL: Log Console ==========
        var rightPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(5) };

        var logLabel = new Label
        {
            Text = "Log Console",
            ForeColor = Color.Cyan,
            Font = new Font("Consolas", 10, FontStyle.Bold),
            Dock = DockStyle.Top,
            Height = 25
        };

        _logConsole = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(20, 20, 20),
            ForeColor = Color.White,
            Font = new Font("Consolas", 9),
            BorderStyle = BorderStyle.None,
            ReadOnly = true,
            WordWrap = false
        };
        // Tăng hiệu năng cho nhiều log
        _logConsole.HideSelection = false;

        rightPanel.Controls.Add(_logConsole);
        rightPanel.Controls.Add(logLabel);
        mainSplit.Panel2.Controls.Add(rightPanel);

        // ========== BOTTOM: Status Bar + Controls ==========
        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 50,
            BackColor = Color.FromArgb(45, 45, 45),
            Padding = new Padding(8)
        };

        // Status label
        _statusLabel = new Label
        {
            Text = "○ Stopped",
            ForeColor = Color.Gray,
            Font = new Font("Consolas", 10, FontStyle.Bold),
            Location = new Point(10, 15),
            AutoSize = true
        };

        // Node ID label + textbox
        var nodeIdLabel = new Label
        {
            Text = "Node ID:",
            ForeColor = Color.White,
            Font = new Font("Consolas", 9),
            Location = new Point(120, 17),
            AutoSize = true
        };

        _nodeIdTextBox = new TextBox
        {
            Text = "",
            Location = new Point(185, 14),
            Width = 150,
            BackColor = Color.FromArgb(60, 60, 60),
            ForeColor = Color.White,
            Font = new Font("Consolas", 9),
            BorderStyle = BorderStyle.FixedSingle
        };

        // TCP Port label + textbox
        var portLabel = new Label
        {
            Text = "TCP Port:",
            ForeColor = Color.White,
            Font = new Font("Consolas", 9),
            Location = new Point(350, 17),
            AutoSize = true
        };

        _tcpPortTextBox = new TextBox
        {
            Text = "42070",
            Location = new Point(425, 14),
            Width = 60,
            BackColor = Color.FromArgb(60, 60, 60),
            ForeColor = Color.White,
            Font = new Font("Consolas", 9),
            BorderStyle = BorderStyle.FixedSingle
        };

        // Start button
        _startButton = new Button
        {
            Text = "▶ Start",
            Location = new Point(510, 12),
            Size = new Size(90, 28),
            BackColor = Color.FromArgb(0, 120, 0),
            ForeColor = Color.White,
            Font = new Font("Consolas", 9, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            FlatAppearance = { BorderColor = Color.LimeGreen }
        };
        _startButton.Click += StartButton_Click;

        // Stop button
        _stopButton = new Button
        {
            Text = "■ Stop",
            Location = new Point(610, 12),
            Size = new Size(90, 28),
            BackColor = Color.FromArgb(120, 0, 0),
            ForeColor = Color.White,
            Font = new Font("Consolas", 9, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            FlatAppearance = { BorderColor = Color.Red },
            Enabled = false
        };
        _stopButton.Click += StopButton_Click;

        bottomPanel.Controls.AddRange(new Control[]
        {
            _statusLabel,
            nodeIdLabel, _nodeIdTextBox,
            portLabel, _tcpPortTextBox,
            _startButton, _stopButton
        });

        // ========== Assemble Form ==========
        this.Controls.Add(mainSplit);
        this.Controls.Add(bottomPanel);

        // ========== UI Timer ==========
        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();
    }
}
