namespace SocketNetwork.Core.Models;

/// <summary>
/// Dữ liệu nhận được từ Scanner với định dạng #ID:DATA.
/// Dùng record vì là pure data container - immutable, value semantics.
/// </summary>
public sealed record ScannerData(
    /// <summary>Mã định danh thiết bị (phần ID trong #ID:DATA)</summary>
    string ScannerId,
    
    /// <summary>Dữ liệu của scanner (phần DATA trong #ID:DATA)</summary>
    string Data,
    
    /// <summary>Thời điểm nhận dữ liệu</summary>
    DateTime ReceivedAt,
    
    /// <summary>NodeId của node đã gửi dữ liệu này</summary>
    string SourceNodeId
);
