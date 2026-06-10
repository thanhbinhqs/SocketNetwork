namespace SocketNetwork.Core.Models;

/// <summary>
/// Đại diện cho một node mạng đã được khám phá qua UDP Discovery.
/// Dùng record vì NodeInfo là immutable data - không thay đổi sau khi tạo.
/// Lý do chọn record: support value equality (dễ so sánh), immutable, 
/// auto-generate ToString() cho logging.
/// </summary>
public sealed record NodeInfo(
    /// <summary>Định danh duy nhất của node (GUID)</summary>
    string NodeId,
    
    /// <summary>Địa chỉ IP của node</summary>
    string IPAddress,
    
    /// <summary>Cổng TCP server của node</summary>
    int Port,
    
    /// <summary>Tên hiển thị friendly name của node</summary>
    string NodeName,
    
    /// <summary>Thời điểm node ping gần nhất</summary>
    DateTime LastSeen,
    
    /// <summary>Trạng thái online/offline</summary>
    bool IsOnline
);
