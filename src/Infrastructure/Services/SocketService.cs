using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Core.Models;

namespace SocketNetwork.Infrastructure.Services;

/// <summary>
/// Triển khai ISocketService với TCP.
/// Mỗi node chạy TCP Server để nhận dữ liệu, đồng thời có thể là TCP Client
/// để gửi dữ liệu tới node khác.
/// 
/// Protocol: Length-prefixed message framing
///   [4 bytes: Int32 length][N bytes: UTF-8 payload]
/// Lý do: TCP là stream protocol, không có message boundary tự nhiên.
/// Length prefix giúp phân tách message an toàn, tránh partial reads.
/// 
/// Reconnect: Exponential backoff (1s → 2s → 4s → 8s → ... → 60s max)
/// Khi gửi thất bại, node được đưa vào hàng đợi reconnect.
/// Background task retry định kỳ cho đến khi thành công hoặc node bị xoá.
/// </summary>
public sealed class SocketService : ISocketService, IAsyncDisposable
{
    // ---- Constants ----
    private static readonly TimeSpan ReconnectMinDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconnectMaxDelay = TimeSpan.FromSeconds(60);
    private const int ReconnectCheckIntervalMs = 5_000;

    // ---- Dependencies ----
    private readonly IDiscoveryService _discoveryService;
    private readonly IConfigService _configService;
    private readonly string _nodeId;
    private readonly int _tcpPort;

    // ---- Server state ----
    private TcpListener? _tcpListener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private Task? _reconnectLoopTask;
    private bool _disposed;

    // ---- Reconnect state ----
    // ConcurrentDictionary để track trạng thái reconnect cho mỗi node
    // Key: "ip:port" — value: attempt count + next retry time
    private readonly ConcurrentDictionary<string, ReconnectState> _reconnectQueue = new();

    // ---- Events ----
    public event Func<ScannerData, Task>? OnDataReceived;
    public event Func<string, int, int, Task>? OnReconnectAttempt;   // (ip, port, attempt)
    public event Func<string, int, string, Task>? OnReconnectFailed; // (ip, port, reason)

    public SocketService(
        IDiscoveryService discoveryService,
        IConfigService configService,
        string nodeId,
        int tcpPort)
    {
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _nodeId = nodeId;
        _tcpPort = tcpPort;
    }

    // ===================================================================
    // TCP Server
    // ===================================================================
    public async Task StartServerAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;

        _tcpListener = new TcpListener(IPAddress.Any, _tcpPort);
        _tcpListener.Start();

        _acceptLoopTask = AcceptClientsAsync(token);
        _reconnectLoopTask = ReconnectLoopAsync(token);
        await Task.CompletedTask;
    }

    public async Task StopServerAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            if (_acceptLoopTask is not null)
                try { await _acceptLoopTask; } catch (OperationCanceledException) { }
            if (_reconnectLoopTask is not null)
                try { await _reconnectLoopTask; } catch (OperationCanceledException) { }
        }

        _tcpListener?.Stop();
        _tcpListener = null;
        _reconnectQueue.Clear();
    }

    // ===================================================================
    // TCP Server: Accept loop
    // ===================================================================
    private async Task AcceptClientsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var tcpClient = await _tcpListener!.AcceptTcpClientAsync(token);
                _ = HandleClientAsync(tcpClient, token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[TCP Server] Accept error: {ex.Message}");
                await Task.Delay(500, token);
            }
        }
    }

    // ===================================================================
    // TCP Server: Handle client connection
    // ===================================================================
    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken token)
    {
        var remoteEndpoint = tcpClient.Client.RemoteEndPoint as IPEndPoint;
        string? remoteAddr = remoteEndpoint?.Address.ToString();
        int remotePort = remoteEndpoint?.Port ?? 0;

        NetworkStream? stream = null;
        try
        {
            stream = tcpClient.GetStream();

            while (!token.IsCancellationRequested)
            {
                var lengthBuffer = new byte[4];
                var bytesRead = await ReadExactAsync(stream, lengthBuffer, 4, token);
                if (bytesRead == 0) break;

                var messageLength = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(lengthBuffer));

                if (messageLength is <= 0 or > 1024 * 1024)
                    break;

                var payloadBuffer = new byte[messageLength];
                bytesRead = await ReadExactAsync(stream, payloadBuffer, messageLength, token);
                if (bytesRead == 0) break;

                var payload = Encoding.UTF8.GetString(payloadBuffer, 0, bytesRead);

                var scannerData = ParseScannerData(payload, remoteAddr ?? "unknown");
                if (scannerData is not null && OnDataReceived is not null)
                {
                    await OnDataReceived.Invoke(scannerData);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[TCP Server] Client error from {remoteAddr}:{remotePort}: {ex.Message}");
        }
        finally
        {
            stream?.Dispose();
            tcpClient.Dispose();

            // Khi client ngắt kết nối, thêm vào reconnect queue 
            // để thử kết nối lại từ phía này (nếu cần)
            if (!string.IsNullOrEmpty(remoteAddr) && remotePort > 0)
            {
                ScheduleReconnect(remoteAddr, remotePort);
            }
        }
    }

    // ===================================================================
    // TCP Client: Send to specific node
    // ===================================================================
    public async Task SendDataAsync(string targetNodeId, string data, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var nodes = _discoveryService.GetOnlineNodes();
        if (!nodes.TryGetValue(targetNodeId, out var targetNode))
        {
            throw new InvalidOperationException($"Node {targetNodeId} is not in online list.");
        }

        await SendDataToEndpointAsync(targetNode.IPAddress, targetNode.Port, data, cancellationToken);
    }

    // ===================================================================
    // TCP Client: Broadcast to all online nodes
    // ===================================================================
    public async Task BroadcastDataAsync(string data, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var nodes = _discoveryService.GetOnlineNodes();
        var tasks = new List<Task>();

        foreach (var (nodeId, node) in nodes)
        {
            if (nodeId == _nodeId) continue;
            tasks.Add(SafeSendAsync(node.IPAddress, node.Port, data, cancellationToken));
        }

        await Task.WhenAll(tasks);
    }

    // ===================================================================
    // TCP Client: Send with optional schedule on failure
    // ===================================================================
    private async Task SendDataToEndpointAsync(string ip, int port, string data, CancellationToken token)
    {
        TcpClient? tcpClient = null;
        NetworkStream? stream = null;

        try
        {
            tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(ip, port, token);

            stream = tcpClient.GetStream();

            var payloadBytes = Encoding.UTF8.GetBytes(data);
            var lengthPrefix = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(payloadBytes.Length));

            await stream.WriteAsync(lengthPrefix.AsMemory(), token);
            await stream.WriteAsync(payloadBytes.AsMemory(), token);
            await stream.FlushAsync(token);

            // Gửi thành công — xoá khỏi reconnect queue nếu đang ở đó
            var endpointKey = GetEndpointKey(ip, port);
            _reconnectQueue.TryRemove(endpointKey, out _);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[TCP Client] Send to {ip}:{port} failed: {ex.Message}");
            ScheduleReconnect(ip, port);
            throw;
        }
        finally
        {
            stream?.Dispose();
            tcpClient?.Dispose();
        }
    }

    /// <summary>
    /// Gửi an toàn — không throw exception, chỉ log lỗi và schedule reconnect.
    /// Dùng cho broadcast để một node fail không ảnh hưởng các node khác.
    /// </summary>
    private async Task SafeSendAsync(string ip, int port, string data, CancellationToken token)
    {
        try
        {
            await SendDataToEndpointAsync(ip, port, data, token);
        }
        catch
        {
            // Đã schedule reconnect trong SendDataToEndpointAsync
        }
    }

    // ===================================================================
    // Reconnect Logic: Exponential Backoff
    // ===================================================================

    /// <summary>
    /// Thêm node vào hàng đợi reconnect với exponential backoff.
    /// Thread-safe: có thể gọi từ nhiều task đồng thời.
    /// </summary>
    private void ScheduleReconnect(string ip, int port)
    {
        var key = GetEndpointKey(ip, port);

        _reconnectQueue.AddOrUpdate(key,
            // Node mới — attempt đầu tiên
            _ => new ReconnectState(ip, port, Attempt: 1, NextRetryAt: DateTime.UtcNow.Add(ReconnectMinDelay)),
            // Node đã có trong queue — tăng attempt, tính delay mới
            (_, existing) => existing with
            {
                Attempt = existing.Attempt + 1,
                NextRetryAt = DateTime.UtcNow.Add(CalculateBackoff(existing.Attempt + 1))
            });
    }

    /// <summary>
    /// Background loop: kiểm tra reconnect queue mỗi 5 giây.
    /// Thử kết nối lại các node đã đến hạn retry.
    /// </summary>
    private async Task ReconnectLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var dueNodes = _reconnectQueue.Values
                    .Where(s => s.NextRetryAt <= now && !string.IsNullOrEmpty(s.IP))
                    .ToList();

                foreach (var state in dueNodes)
                {
                    var key = GetEndpointKey(state.IP, state.Port);

                    // Kiểm tra lại — có thể node đã được xoá bởi thread khác
                    if (!_reconnectQueue.TryGetValue(key, out var current) || current.NextRetryAt > now)
                        continue;

                    // Fire event cho UI
                    if (OnReconnectAttempt is not null)
                    {
                        await OnReconnectAttempt.Invoke(state.IP, state.Port, state.Attempt);
                    }

                    // Thử kết nối
                    try
                    {
                        using var testClient = new TcpClient();
                        using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await testClient.ConnectAsync(state.IP, state.Port, connectCts.Token);

                        // Kết nối thành công! Xoá khỏi queue
                        _reconnectQueue.TryRemove(key, out _);
                        Console.WriteLine($"[Reconnect] Successfully reconnected to {state.IP}:{state.Port} (after {state.Attempt} attempts)");
                    }
                    catch (Exception ex)
                    {
                        // Fire event thất bại
                        if (OnReconnectFailed is not null)
                        {
                            await OnReconnectFailed.Invoke(state.IP, state.Port, ex.Message);
                        }

                        // Tăng attempt và delay lại
                        var newAttempt = current.Attempt + 1;
                        _reconnectQueue.TryUpdate(key, current with
                        {
                            Attempt = newAttempt,
                            NextRetryAt = DateTime.UtcNow.Add(CalculateBackoff(newAttempt))
                        }, current);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[Reconnect] Loop error: {ex.Message}");
            }

            await Task.Delay(ReconnectCheckIntervalMs, token);
        }
    }

    // ===================================================================
    // Helpers
    // ===================================================================

    /// <summary>
    /// Tính delay theo exponential backoff: 1s, 2s, 4s, 8s, ... 60s max.
    /// </summary>
    private static TimeSpan CalculateBackoff(int attempt)
    {
        var delayMs = Math.Min(
            (int)ReconnectMinDelay.TotalMilliseconds * (int)Math.Pow(2, attempt - 1),
            (int)ReconnectMaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(delayMs);
    }

    private static string GetEndpointKey(string ip, int port) => $"{ip}:{port}";

    private static async Task<int> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken token)
    {
        var totalRead = 0;
        while (totalRead < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, count - totalRead), token);
            if (read == 0) break;
            totalRead += read;
        }
        return totalRead;
    }

    private static ScannerData? ParseScannerData(string payload, string sourceAddress)
    {
        payload = payload.Trim();
        if (string.IsNullOrEmpty(payload) || payload[0] != '#')
            return null;

        var withoutHash = payload[1..];
        var colonIndex = withoutHash.IndexOf(':');
        if (colonIndex <= 0) return null;

        var scannerId = withoutHash[..colonIndex];
        var data = withoutHash[(colonIndex + 1)..];

        return new ScannerData(
            ScannerId: scannerId,
            Data: data,
            ReceivedAt: DateTime.UtcNow,
            SourceNodeId: sourceAddress
        );
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SocketService));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await StopServerAsync();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Immutable record theo dõi trạng thái reconnect cho một endpoint.
/// Dùng record để thread-safe update với 'with' expression.
/// </summary>
internal sealed record ReconnectState(
    string IP,
    int Port,
    int Attempt,
    DateTime NextRetryAt
);
