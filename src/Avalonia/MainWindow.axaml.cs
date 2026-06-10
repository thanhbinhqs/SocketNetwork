using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Core.Models;
using SocketNetwork.Infrastructure.Logging;

namespace SocketNetwork.Avalonia;

/// <summary>
/// Code-behind cho MainWindow — xử lý tất cả event wiring và UI logic.
/// Không dùng MVVM để giữ đơn giản và tương thích với code WinForms hiện có.
/// Dùng Dispatcher.UIThread để thread-safe updates từ background tasks.
/// </summary>
public partial class MainWindow : Window
{
    // ---- Services (DI) ----
    private readonly IDiscoveryService _discoveryService;
    private readonly ISocketService _socketService;
    private readonly IConfigService _configService;
    private readonly INodePersistenceService _nodePersistenceService;
    private readonly UILogSink _uiLogSink;

    // ---- State ----
    private CancellationTokenSource? _cts;
    private bool _isRunning;
    private readonly HashSet<string> _previousNodeDisplay = new();

    // ---- Dispatcher timer (interval ~500ms) ----
    private IDisposable? _timerSubscription;

    public MainWindow(
        IDiscoveryService discoveryService,
        ISocketService socketService,
        IConfigService configService,
        INodePersistenceService nodePersistenceService,
        UILogSink uiLogSink)
    {
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _socketService = socketService ?? throw new ArgumentNullException(nameof(socketService));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _nodePersistenceService = nodePersistenceService ?? throw new ArgumentNullException(nameof(nodePersistenceService));
        _uiLogSink = uiLogSink ?? throw new ArgumentNullException(nameof(uiLogSink));

        InitializeComponent();

        // Gán event handlers
        StartButton.Click += StartButton_Click;
        StopButton.Click += StopButton_Click;
        this.Closing += MainWindow_Closing;
        this.Loaded += MainWindow_Loaded;

        // Wire service events
        WireServiceEvents();
    }

    // ===================================================================
    // Lifecycle
    // ===================================================================
    private async void MainWindow_Loaded(object? sender, EventArgs e)
    {
        // Load config vào UI
        NodeIdTextBox.Text = _configService.GetNodeId();
        PortTextBox.Text = _configService.GetTcpPort().ToString();

        // Load persisted nodes từ file
        try
        {
            var savedNodes = await _nodePersistenceService.LoadNodesAsync();
            if (savedNodes.Count > 0)
            {
                AppendLog($"Loaded {savedNodes.Count} nodes from persistence file.", LogEventLevel.Information);
                RefreshNodeList(savedNodes);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Failed to load persisted nodes: {ex.Message}", LogEventLevel.Warning);
        }

        AppendLog("SocketNetwork ready. Click [Start] to begin discovery.", LogEventLevel.Information);
        UpdateUIState();

        // Timer cập nhật UI định kỳ
        _timerSubscription = Observable.Interval(TimeSpan.FromMilliseconds(500))
            .Subscribe(_ =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    DrainLogs();
                    RefreshNodeList(_discoveryService.GetOnlineNodes());
                });
            });
    }

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        _timerSubscription?.Dispose();
        await StopServicesAsync();
    }

    // ===================================================================
    // Service Events
    // ===================================================================
    private void WireServiceEvents()
    {
        _discoveryService.OnNodeDiscovered += async node =>
        {
            await AppendLogAsync($"Node discovered: {node.NodeName} @ {node.IPAddress}:{node.Port}", LogEventLevel.Information);
        };
        _discoveryService.OnNodeLost += async node =>
        {
            await AppendLogAsync($"Node lost: {node.NodeName} @ {node.IPAddress}:{node.Port}", LogEventLevel.Warning);
        };
        _socketService.OnReconnectAttempt += async (ip, port, attempt) =>
        {
            await AppendLogAsync($"Reconnecting to {ip}:{port} (attempt #{attempt})...", LogEventLevel.Information);
        };
        _socketService.OnReconnectFailed += async (ip, port, error) =>
        {
            await AppendLogAsync($"Reconnect to {ip}:{port} failed: {error}", LogEventLevel.Error);
        };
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

            var nodeId = NodeIdTextBox.Text?.Trim();
            if (string.IsNullOrEmpty(nodeId))
            {
                AppendLog("Node ID cannot be empty!", LogEventLevel.Warning);
                return;
            }

            AppendLog($"Starting services (Node ID: {nodeId}, Port: {PortTextBox.Text})...", LogEventLevel.Information);

            await Task.WhenAll(
                _socketService.StartServerAsync(_cts.Token),
                _discoveryService.StartDiscoveryAsync(_cts.Token)
            );

            _isRunning = true;
            UpdateUIState();
            AppendLog("Services started successfully.", LogEventLevel.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"Failed to start services: {ex.Message}", LogEventLevel.Error);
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
            AppendLog("Stopping services...", LogEventLevel.Information);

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
            AppendLog("Services stopped.", LogEventLevel.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"Error stopping services: {ex.Message}", LogEventLevel.Error);
        }
    }

    // ===================================================================
    // UI Updates (thread-safe via Dispatcher)
    // ===================================================================
    private void UpdateUIState()
    {
        StartButton.IsEnabled = !_isRunning;
        StopButton.IsEnabled = _isRunning;
        NodeIdTextBox.IsEnabled = !_isRunning;
        PortTextBox.IsEnabled = !_isRunning;
        StatusLabel.Text = _isRunning ? "● Running" : "○ Stopped";
        StatusLabel.Foreground = _isRunning
            ? new SolidColorBrush(Color.Parse("#66FF66"))
            : new SolidColorBrush(Color.Parse("#888888"));
    }

    /// <summary>
    /// Cập nhật danh sách node — so sánh với trạng thái trước để tránh flicker.
    /// </summary>
    private void RefreshNodeList(IReadOnlyDictionary<string, NodeInfo> nodes)
    {
        var selfId = _configService.GetNodeId();
        var displayStrings = nodes.Values
            .Where(n => n.IsOnline && n.NodeId != selfId)
            .OrderBy(n => n.NodeName)
            .Select(n => $"{n.NodeName} ({n.IPAddress}:{n.Port})  —  {n.LastSeen:HH:mm:ss}")
            .ToList();

        var currentSet = new HashSet<string>(displayStrings);
        if (!currentSet.SetEquals(_previousNodeDisplay))
        {
            _previousNodeDisplay.Clear();
            foreach (var s in displayStrings) _previousNodeDisplay.Add(s);

            NodeListBox.Items.Clear();
            foreach (var s in displayStrings)
            {
                NodeListBox.Items.Add(s);
            }
        }
    }

    /// <summary>
    /// Drain logs từ UILogSink và append lên UI.
    /// </summary>
    private void DrainLogs()
    {
        var entries = _uiLogSink.DrainAll();
        foreach (var entry in entries)
        {
            AddLogEntry(entry);
        }

        // Auto-scroll nếu đang ở cuối
        if (LogScrollViewer.Offset.Y + LogScrollViewer.Viewport.Height >= LogScrollViewer.Extent.Height - 20)
        {
            LogScrollViewer.ScrollToEnd();
        }
    }

    // ===================================================================
    // Log: từ event handler (background thread) → chuyển qua Dispatcher
    // ===================================================================
    private async Task AppendLogAsync(string message, LogEventLevel level = LogEventLevel.Information)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            AddLogEntry(new LogEntry(DateTime.Now, level, message, null));
        });
    }

    private void AppendLog(string message, LogEventLevel level = LogEventLevel.Information)
    {
        AddLogEntry(new LogEntry(DateTime.Now, level, message, null));
    }

    private void AddLogEntry(LogEntry entry)
    {
        var (displayText, color) = FormatLogEntry(entry);
        LogListBox.Items.Add(new LogViewModel { DisplayText = displayText, Color = color });

        // Giới hạn items — xoá 500 cũ nhất khi quá 5000
        if (LogListBox.Items.Count > 5000)
        {
            var toRemove = new List<LogViewModel>();
            for (int i = 0; i < 500; i++)
                toRemove.Add((LogViewModel)LogListBox.Items[i]!);
            foreach (var item in toRemove)
                LogListBox.Items.Remove(item);
        }
    }

    private static (string text, IBrush color) FormatLogEntry(LogEntry entry)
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
            LogEventLevel.Debug => Brushes.Gray,
            LogEventLevel.Information => Brushes.White,
            LogEventLevel.Warning => Brushes.Orange,
            LogEventLevel.Error => Brushes.Red,
            LogEventLevel.Fatal => Brushes.DarkRed,
            _ => Brushes.White
        };

        var text = $"[{entry.Timestamp:HH:mm:ss} {levelTag}] {entry.Message}";
        if (!string.IsNullOrEmpty(entry.Exception))
            text += $"\n  {entry.Exception}";

        return (text, color);
    }
}

/// <summary>
/// ViewModel đơn giản cho log entries (Avalonia ItemsControl binding).
/// </summary>
public class LogViewModel
{
    public string DisplayText { get; set; } = "";
    public IBrush Color { get; set; } = Brushes.White;
}
