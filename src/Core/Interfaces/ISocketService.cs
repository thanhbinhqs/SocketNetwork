using SocketNetwork.Core.Models;

namespace SocketNetwork.Core.Interfaces;

/// <summary>
/// Interface cho dịch vụ TCP Communication.
/// Mỗi node chạy TCP Server để nhận dữ liệu và có thể chuyển sang 
/// TCP Client để gửi dữ liệu từ Scanner tới các node khác.
/// Lý do tách interface: tuân thủ Dependency Inversion Principle (SOLID) - 
/// tầng Core không phụ thuộc vào implementation Infrastructure.
/// </summary>
public interface ISocketService
{
    /// <summary>
    /// Khởi động TCP Server để lắng nghe kết nối từ các node khác.
    /// </summary>
    /// <param name="cancellationToken">Token hỗ trợ huỷ tác vụ dừng server</param>
    Task StartServerAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Dừng TCP Server và giải phóng tài nguyên.
    /// </summary>
    Task StopServerAsync();

    /// <summary>
    /// Gửi dữ liệu scanner (#ID:DATA) tới một node cụ thể.
    /// </summary>
    /// <param name="targetNodeId">NodeId của node nhận</param>
    /// <param name="data">Dữ liệu định dạng #ID:DATA</param>
    Task SendDataAsync(string targetNodeId, string data, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gửi dữ liệu scanner tới tất cả các node đang online (broadcast).
    /// </summary>
    /// <param name="data">Dữ liệu định dạng #ID:DATA</param>
    Task BroadcastDataAsync(string data, CancellationToken cancellationToken = default);

    /// <summary>
    /// Event được kích hoạt khi nhận được dữ liệu mới từ node khác.
    /// </summary>
    event Func<ScannerData, Task>? OnDataReceived;

    /// <summary>
    /// Event khi có một lần thử reconnect (UI có thể hiển thị).
    /// </summary>
    event Func<string, int, int, Task>? OnReconnectAttempt;   // (ip, port, attempt)

    /// <summary>
    /// Event khi reconnect thất bại.
    /// </summary>
    event Func<string, int, string, Task>? OnReconnectFailed; // (ip, port, error)
}
