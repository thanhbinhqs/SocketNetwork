using System.Text.Json;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Core.Models;

namespace SocketNetwork.Infrastructure.Services;

/// <summary>
/// Triển khai INodePersistenceService lưu node list vào file JSON.
/// 
/// File format:
///   {
///     "savedAt": "2026-06-10T12:00:00Z",
///     "nodes": [ { nodeId, ipAddress, port, nodeName, ... } ]
///   }
///
/// Thread-safe: dùng SemaphoreSlim để tránh concurrent writes.
/// Tự động subscribe vào DiscoveryService events để save real-time.
/// </summary>
public sealed class NodePersistenceService : INodePersistenceService, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IDiscoveryService _discoveryService;
    private CancellationTokenSource? _cts;
    private Task? _periodicSaveTask;
    private bool _disposed;

    /// <summary>
    /// File path mặc định: thư mục app + "nodes.json"
    /// </summary>
    public NodePersistenceService(IDiscoveryService discoveryService)
        : this(discoveryService, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "nodes.json"))
    {
    }

    public NodePersistenceService(IDiscoveryService discoveryService, string filePath)
    {
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _filePath = filePath;

        // Subscribe vào DiscoveryService để save real-time khi node thay đổi
        _discoveryService.OnNodeDiscovered += OnNodeListChangedAsync;
        _discoveryService.OnNodeLost += OnNodeListChangedAsync;

        // Background save định kỳ (dự phòng nếu event bị miss)
        _cts = new CancellationTokenSource();
        _periodicSaveTask = PeriodicSaveAsync(_cts.Token);
    }

    /// <summary>
    /// Lưu node list ngay khi có thay đổi (event-driven).
    /// </summary>
    private async Task OnNodeListChangedAsync(NodeInfo node)
    {
        await SaveNodesAsync(_discoveryService.GetOnlineNodes());
    }

    public async Task SaveNodesAsync(IReadOnlyDictionary<string, NodeInfo> nodes)
    {
        if (_disposed) return;

        var package = new NodePackage
        {
            SavedAt = DateTime.UtcNow,
            Nodes = nodes.Values
                .Where(n => n.IsOnline)
                .Select(n => new NodeEntry
                {
                    NodeId = n.NodeId,
                    IPAddress = n.IPAddress,
                    Port = n.Port,
                    NodeName = n.NodeName,
                    LastSeen = n.LastSeen
                })
                .ToList()
        };

        await _lock.WaitAsync();
        try
        {
            var json = JsonSerializer.Serialize(package, JsonOptions);

            // Atomic write: ghi vào file temp, rename để tránh corrupt nếu crash
            var tempPath = _filePath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodePersistence] Save error: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyDictionary<string, NodeInfo>> LoadNodesAsync()
    {
        if (_disposed) return new Dictionary<string, NodeInfo>();

        if (!File.Exists(_filePath))
            return new Dictionary<string, NodeInfo>();

        await _lock.WaitAsync();
        try
        {
            var json = await File.ReadAllTextAsync(_filePath);
            var package = JsonSerializer.Deserialize<NodePackage>(json, JsonOptions);

            if (package?.Nodes is null || package.Nodes.Count == 0)
                return new Dictionary<string, NodeInfo>();

            return package.Nodes
                .Where(e => !string.IsNullOrEmpty(e.NodeId))
                .Select(e => new NodeInfo(
                    NodeId: e.NodeId ?? "unknown",
                    IPAddress: e.IPAddress ?? "0.0.0.0",
                    Port: e.Port,
                    NodeName: e.NodeName ?? "unknown",
                    LastSeen: e.LastSeen,
                    IsOnline: false // Load từ file — chưa xác nhận online
                ))
                .ToDictionary(n => n.NodeId);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodePersistence] Load error: {ex.Message}");
            return new Dictionary<string, NodeInfo>();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Periodic save dự phòng (mỗi 60s nếu có nodes).
    /// </summary>
    private async Task PeriodicSaveAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(60_000, token);
                var nodes = _discoveryService.GetOnlineNodes();
                if (nodes.Count > 0)
                {
                    await SaveNodesAsync(nodes);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { /* silent */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _discoveryService.OnNodeDiscovered -= OnNodeListChangedAsync;
        _discoveryService.OnNodeLost -= OnNodeListChangedAsync;

        if (_cts is not null)
        {
            await _cts.CancelAsync();
            if (_periodicSaveTask is not null)
                try { await _periodicSaveTask; } catch { }
            _cts.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    // ===================================================================
    // DTOs for JSON serialization (camelCase naming)
    // ===================================================================
    private sealed class NodePackage
    {
        public DateTime SavedAt { get; set; }
        public List<NodeEntry> Nodes { get; set; } = [];
    }

    private sealed class NodeEntry
    {
        public string? NodeId { get; set; }
        public string? IPAddress { get; set; }
        public int Port { get; set; }
        public string? NodeName { get; set; }
        public DateTime LastSeen { get; set; }
    }
}
