using SocketNetwork.Core.Models;

namespace SocketNetwork.Core.Interfaces;

/// <summary>
/// Interface cho dịch vụ lưu trữ danh sách node vào file JSON.
/// Cho phép app khởi động lại mà vẫn nhớ các node đã khám phá.
/// Lý do tách interface: có thể thay thế backend (SQLite, Redis) sau này.
/// </summary>
public interface INodePersistenceService
{
    /// <summary>
    /// Lưu danh sách node hiện tại vào file JSON.
    /// </summary>
    Task SaveNodesAsync(IReadOnlyDictionary<string, NodeInfo> nodes);

    /// <summary>
    /// Tải danh sách node từ file JSON.
    /// Trả về dictionary rỗng nếu file chưa tồn tại.
    /// </summary>
    Task<IReadOnlyDictionary<string, NodeInfo>> LoadNodesAsync();
}
