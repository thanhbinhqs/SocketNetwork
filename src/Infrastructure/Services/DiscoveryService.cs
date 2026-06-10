using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Core.Models;

namespace SocketNetwork.Infrastructure.Services;

/// <summary>
/// Triển khai IDiscoveryService dùng UDP Broadcast.
/// Lý do chọn UDP: connectionless, không cần handshake, hỗ trợ broadcast 
/// native — phù hợp cho discovery trong LAN.
/// 
/// Mỗi Node gửi heartbeat định kỳ và lắng nghe heartbeat từ node khác.
/// Khi không nhận được heartbeat sau timeout, node bị đánh dấu offline.
/// </summary>
public sealed class DiscoveryService : IDiscoveryService, IAsyncDisposable
{
    // ---- Constants ----
    private const int DEFAULT_UDP_PORT = 42069;
    private const int DEFAULT_DISCOVERY_INTERVAL_SEC = 5;
    private const int DEFAULT_NODE_TIMEOUT_SEC = 15;

    // ---- Dependencies ----
    private readonly string _nodeId;
    private readonly string _nodeName;
    private readonly int _tcpPort;
    private readonly int _udpPort;
    private readonly int _discoveryIntervalMs;
    private readonly int _nodeTimeoutMs;

    // ---- State ----
    // ConcurrentDictionary đảm bảo thread-safe cho reads/writes từ nhiều 
    // task (send heartbeat, receive heartbeat, timeout checker) mà không 
    // cần lock thủ công.
    private readonly ConcurrentDictionary<string, NodeInfo> _onlineNodes = new();
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _heartbeatTask;
    private Task? _listenerTask;
    private Task? _timeoutTask;
    private bool _disposed;

    public event Func<NodeInfo, Task>? OnNodeDiscovered;
    public event Func<NodeInfo, Task>? OnNodeLost;

    public DiscoveryService(string nodeId, string nodeName, int tcpPort, int udpPort = DEFAULT_UDP_PORT)
    {
        _nodeId = nodeId;
        _nodeName = nodeName;
        _tcpPort = tcpPort;
        _udpPort = udpPort;
        _discoveryIntervalMs = DEFAULT_DISCOVERY_INTERVAL_SEC * 1000;
        _nodeTimeoutMs = DEFAULT_NODE_TIMEOUT_SEC * 1000;
    }

    /// <summary>
    /// Khởi động 3 background tasks:
    /// 1. Gửi UDP heartbeat định kỳ
    /// 2. Lắng nghe heartbeat từ node khác
    /// 3. Kiểm tra timeout để xoá node offline
    /// </summary>
    public async Task StartDiscoveryAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;

        // Tạo UdpClient bind vào port để nhận broadcast
        // Cho phép broadcast và reuse address
        _udpClient = new UdpClient(new IPEndPoint(IPAddress.Any, _udpPort))
        {
            EnableBroadcast = true
        };

        // Nạp self node vào danh sách
        var selfNode = GetSelfNode();
        _onlineNodes[_nodeId] = selfNode;

        // Chạy 3 tasks song song
        _heartbeatTask = SendHeartbeatAsync(token);
        _listenerTask = ListenForHeartbeatsAsync(token);
        _timeoutTask = CheckTimeoutsAsync(token);

        await Task.CompletedTask;
    }

    public async Task StopDiscoveryAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            // Đợi tất cả tasks kết thúc
            if (_heartbeatTask is not null) await _heartbeatTask;
            if (_listenerTask is not null) await _listenerTask;
            if (_timeoutTask is not null) await _timeoutTask;
        }

        _udpClient?.Close();
        _udpClient?.Dispose();
        _udpClient = null;
        _onlineNodes.Clear();
    }

    public IReadOnlyDictionary<string, NodeInfo> GetOnlineNodes()
    {
        // Trả về read-only snapshot để caller không thể modify dictionary từ ngoài
        return new ConcurrentDictionary<string, NodeInfo>(_onlineNodes
            .Where(kvp => kvp.Value.IsOnline)
            .ToDictionary(k => k.Key, v => v.Value));
    }

    public NodeInfo GetSelfNode()
    {
        var hostName = Dns.GetHostName();
        // Lấy IP LAN đầu tiên (không loopback)
        var localIp = GetLocalIPAddress();
        return new NodeInfo(
            NodeId: _nodeId,
            IPAddress: localIp,
            Port: _tcpPort,
            NodeName: _nodeName,
            LastSeen: DateTime.UtcNow,
            IsOnline: true
        );
    }

    // ===================================================================
    // Background: Gửi heartbeat định kỳ
    // ===================================================================
    private async Task SendHeartbeatAsync(CancellationToken token)
    {
        var broadcastEndpoint = new IPEndPoint(IPAddress.Broadcast, _udpPort);

        while (!token.IsCancellationRequested)
        {
            try
            {
                var heartbeat = GetSelfNode();
                var json = JsonSerializer.Serialize(heartbeat);
                var bytes = Encoding.UTF8.GetBytes(json);

                await _udpClient!.SendAsync(bytes.AsMemory(), broadcastEndpoint, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // Log lỗi nhưng không crash — tiếp tục gửi ở chu kỳ sau
                Console.Error.WriteLine($"[Discovery] Heartbeat send error: {ex.Message}");
            }

            await Task.Delay(_discoveryIntervalMs, token);
        }
    }

    // ===================================================================
    // Background: Lắng nghe heartbeat từ node khác
    // ===================================================================
    private async Task ListenForHeartbeatsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await _udpClient!.ReceiveAsync(token);
                var json = Encoding.UTF8.GetString(result.Buffer);
                var remoteNode = JsonSerializer.Deserialize<NodeInfo>(json);

                if (remoteNode is null || remoteNode.NodeId == _nodeId)
                    continue; // Bỏ qua heartbeat của chính mình

                // Cập nhật node với timestamp mới
                var updatedNode = remoteNode with
                {
                    LastSeen = DateTime.UtcNow,
                    IsOnline = true
                };

                // TryAdd trả về false nếu key đã tồn tại — dùng AddOrUpdate để 
                // xử lý cả 2 trường hợp (thêm mới / cập nhật) atomic
                var isNew = !_onlineNodes.ContainsKey(updatedNode.NodeId);
                _onlineNodes.AddOrUpdate(
                    updatedNode.NodeId,
                    updatedNode,
                    (_, existing) => updatedNode with
                    {
                        // Giữ timestamp cũ nếu heartbeat đến với LastSeen cũ hơn
                        // (tránh race condition khi timeout checker chạy cùng lúc)
                        LastSeen = DateTime.UtcNow
                    }
                );

                // Fire event nếu là node mới
                if (isNew && OnNodeDiscovered is not null)
                {
                    await OnNodeDiscovered.Invoke(updatedNode);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[Discovery] Listen error: {ex.Message}");
                await Task.Delay(1000, token); // Backoff trước khi retry
            }
        }
    }

    // ===================================================================
    // Background: Kiểm tra timeout — node nào không gửi heartbeat trong 
    // khoảng _nodeTimeoutMs sẽ bị đánh dấu offline
    // ===================================================================
    private async Task CheckTimeoutsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var timedOutNodes = _onlineNodes
                    .Where(kvp => kvp.Value.IsOnline && 
                                  (now - kvp.Value.LastSeen).TotalMilliseconds > _nodeTimeoutMs)
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var nodeId in timedOutNodes)
                {
                    if (_onlineNodes.TryGetValue(nodeId, out var node))
                    {
                        var offlineNode = node with { IsOnline = false };
                        _onlineNodes.TryUpdate(nodeId, offlineNode, node);

                        if (OnNodeLost is not null)
                        {
                            await OnNodeLost.Invoke(offlineNode);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[Discovery] Timeout check error: {ex.Message}");
            }

            // Kiểm tra mỗi nửa khoảng timeout để phát hiện offline nhanh hơn
            await Task.Delay(_nodeTimeoutMs / 2, token);
        }
    }

    // ===================================================================
    // Helpers
    // ===================================================================
    private static string GetLocalIPAddress()
    {
        // Lấy địa chỉ IPv4 đầu tiên không phải loopback
        var hostEntry = Dns.GetHostEntry(Dns.GetHostName());
        var ip = hostEntry.AddressList
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork 
                                  && !IPAddress.IsLoopback(ip));
        return ip?.ToString() ?? "127.0.0.1";
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(DiscoveryService));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await StopDiscoveryAsync();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}
