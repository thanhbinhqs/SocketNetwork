using SocketNetwork.Core.Models;

namespace SocketNetwork.Core.Interfaces;

/// <summary>
/// Interface cho dịch vụ UDP Discovery.
/// Dùng UDP Broadcast để node tự động khám phá nhau trên mạng LAN
/// mà không cần cấu hình thủ công địa chỉ IP.
/// Lý do chọn UDP: connectionless, lightweight, broadcast support.
/// </summary>
public interface IDiscoveryService
{
    /// <summary>
    /// Bắt đầu quá trình discovery: gửi UDP broadcast heartbeat định kỳ
    /// và lắng nghe các node khác.
    /// </summary>
    Task StartDiscoveryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Dừng discovery và xoá danh sách node.
    /// </summary>
    Task StopDiscoveryAsync();

    /// <summary>
    /// Lấy danh sách các node đang online.
    /// Dùng IReadOnlyDictionary để đảm bảo thread-safe read-only view.
    /// </summary>
    /// <returns>Dictionary với key = NodeId</returns>
    IReadOnlyDictionary<string, NodeInfo> GetOnlineNodes();

    /// <summary>
    /// Lấy thông tin của node này (self) để broadcast.
    /// </summary>
    NodeInfo GetSelfNode();

    /// <summary>
    /// Event khi phát hiện node mới hoặc node cập nhật.
    /// </summary>
    event Func<NodeInfo, Task>? OnNodeDiscovered;

    /// <summary>
    /// Event khi node bị mất kết nối (timeout).
    /// </summary>
    event Func<NodeInfo, Task>? OnNodeLost;
}
