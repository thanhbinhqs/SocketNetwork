using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using SocketNetwork.Core.Interfaces;

namespace SocketNetwork.Infrastructure.Services;

/// <summary>
/// Triển khai IConfigService dùng IConfiguration + IOptionsMonitor.
/// Lý do chọn IOptionsMonitor thay vì IOptions:
///   - IOptionsSnapshot: reload mỗi request (không phù hợp WinForms)
///   - IOptionsMonitor: reload tự động khi file config thay đổi, 
///     kích hoạt event OnConfigChanged để UI cập nhật real-time
///   - IOptions: chỉ đọc 1 lần, không support reload
/// </summary>
public sealed class ConfigService : IConfigService
{
    private readonly IConfiguration _configuration;
    private readonly IOptionsMonitor<AppConfig> _optionsMonitor;
    private AppConfig _currentConfig;

    public event Action? OnConfigChanged;

    public ConfigService(IConfiguration configuration, IOptionsMonitor<AppConfig> optionsMonitor)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        _currentConfig = optionsMonitor.CurrentValue;

        // Đăng ký callback khi config thay đổi (reload không restart)
        _optionsMonitor.OnChange(newConfig =>
        {
            _currentConfig = newConfig;
            OnConfigChanged?.Invoke();
        });
    }

    public string GetConfigValue(string key, string defaultValue = "")
    {
        return _configuration.GetValue<string>(key) ?? defaultValue;
    }

    public int GetTcpPort() => _currentConfig.TcpPort;
    public int GetUdpPort() => _currentConfig.UdpPort;
    public int GetDiscoveryIntervalSeconds() => _currentConfig.DiscoveryIntervalSeconds;
    public int GetNodeTimeoutSeconds() => _currentConfig.NodeTimeoutSeconds;
    public string GetNodeId() => _currentConfig.NodeId;
}

/// <summary>
/// Strongly-typed config class mapping từ appsettings.json section "AppConfig".
/// Dùng class thay vì record vì Options pattern yêu cầu mutable properties 
/// để binding từ Configuration.
/// </summary>
public sealed class AppConfig
{
    public const string SectionName = "AppConfig";

    public string NodeId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string NodeName { get; set; } = Environment.MachineName;
    public int TcpPort { get; set; } = 42070;
    public int UdpPort { get; set; } = 42069;
    public int DiscoveryIntervalSeconds { get; set; } = 5;
    public int NodeTimeoutSeconds { get; set; } = 15;
}
