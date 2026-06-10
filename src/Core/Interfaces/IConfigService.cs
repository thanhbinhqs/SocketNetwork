using SocketNetwork.Core.Models;

namespace SocketNetwork.Core.Interfaces;

/// <summary>
/// Interface cho cấu hình ứng dụng.
/// Lý do tách interface: IOptionsMonitor yêu cầu gắn với Microsoft.Extensions,
/// interface này trừu tượng hoá nguồn config để Core không phụ thuộc vào 
/// Infrastructure hay external packages.
/// </summary>
public interface IConfigService
{
    /// <summary>
    /// Lấy một giá trị cấu hình dưới dạng chuỗi.
    /// </summary>
    string GetConfigValue(string key, string defaultValue = "");

    /// <summary>
    /// Lấy port cho TCP Server.
    /// </summary>
    int GetTcpPort();

    /// <summary>
    /// Lấy port cho UDP Discovery.
    /// </summary>
    int GetUdpPort();

    /// <summary>
    /// Khoảng thời gian (giây) giữa các heartbeat discovery.
    /// </summary>
    int GetDiscoveryIntervalSeconds();

    /// <summary>
    /// Khoảng thời gian (giây) timeout để coi node là offline.
    /// </summary>
    int GetNodeTimeoutSeconds();

    /// <summary>
    /// Lấy ID của node này.
    /// </summary>
    string GetNodeId();

    /// <summary>
    /// Event khi cấu hình thay đổi (reload từ IOptionsMonitor).
    /// </summary>
    event Action? OnConfigChanged;
}
