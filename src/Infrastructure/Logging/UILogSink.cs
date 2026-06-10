using System.Collections.Concurrent;
using Serilog.Core;
using Serilog.Events;

namespace SocketNetwork.Infrastructure.Logging;

/// <summary>
/// Custom Serilog Sink để đẩy log entries vào WinForms UI.
/// Lưu log entries trong ConcurrentQueue (thread-safe), UI polling 
/// từ queue này định kỳ thay vì push event — tránh cross-thread issues.
/// 
/// Lý do dùng ConcurrentQueue thay vì event:
///   - UI thread không thể await event từ background thread
///   - Queue-based: UI chủ động lấy log khi rảnh (InvokeRequired pattern)
/// </summary>
public sealed class UILogSink : ILogEventSink
{
    // Dùng ConcurrentQueue để nhiều thread có thể ghi đồng thời
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private const int MaxEntries = 1000;

    /// <summary>
    /// Được gọi từ Serilog pipeline — thread-safe.
    /// </summary>
    public void Emit(LogEvent logEvent)
    {
        var entry = new LogEntry(
            Timestamp: logEvent.Timestamp.LocalDateTime,
            Level: logEvent.Level,
            Message: logEvent.RenderMessage(),
            Exception: logEvent.Exception?.ToString()
        );

        _entries.Enqueue(entry);

        // Giới hạn kích thước queue — discard cũ nhất nếu overflow
        while (_entries.Count > MaxEntries)
        {
            _entries.TryDequeue(out _);
        }
    }

    /// <summary>
    /// Lấy tất cả log entries hiện tại và xoá khỏi queue.
    /// UI gọi method này từ Timer hoặc event handler (dùng Invoke).
    /// </summary>
    public List<LogEntry> DrainAll()
    {
        var result = new List<LogEntry>(_entries.Count);
        while (_entries.TryDequeue(out var entry))
        {
            result.Add(entry);
        }
        return result;
    }
}

/// <summary>
/// Immutable log entry record cho UI binding.
/// </summary>
public sealed record LogEntry(
    DateTime Timestamp,
    LogEventLevel Level,
    string Message,
    string? Exception
);
