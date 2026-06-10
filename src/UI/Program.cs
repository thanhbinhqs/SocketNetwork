using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Infrastructure.Logging;
using SocketNetwork.Infrastructure.Services;
using SocketNetwork.UI;

namespace SocketNetwork.UI;

/// <summary>
/// Entry point ứng dụng. Dùng Microsoft.Extensions.Hosting (Generic Host)
/// để tích hợp DI, Configuration, Serilog, và lifecycle management.
/// 
/// Lý do chọn Generic Host cho WinForms:
///   - DI Container: quản lý dependencies tập trung
///   - IOptionsMonitor: config reload không restart
///   - Serilog integration: logging pipeline tự động
///   - IHostedService: background services lifecycle (Start/Stop async)
///   - Clean shutdown: xử lý CancellationToken khi form đóng
/// </summary>
internal static class Program
{
    /// <summary>
    /// The main entry point for the application.
    /// </summary>
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        var host = CreateHostBuilder().Build();

        // Khởi tạo UILogSink riêng để UI có thể đọc logs
        var uiLogSink = new UILogSink();
        Log.Logger = new LoggerConfiguration()
            .ReadFrom.Configuration(host.Services.GetRequiredService<IConfiguration>())
            .WriteTo.Sink(uiLogSink)
            .CreateLogger();

        try
        {
            Log.Information("=== SocketNetwork Application Starting ===");

            var form = host.Services.GetRequiredService<MainForm>();
            form.SetLogSink(uiLogSink); // Inject sink vào form

            Application.Run(form);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application terminated unexpectedly");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    /// <summary>
    /// Cấu hình Generic Host với DI, Configuration, Serilog.
    /// </summary>
    private static IHostBuilder CreateHostBuilder() =>
        Host.CreateDefaultBuilder()
            .UseContentRoot(AppDomain.CurrentDomain.BaseDirectory)
            .ConfigureAppConfiguration((context, config) =>
            {
                // appsettings.json tự động copy ra output directory
                config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
            })
            .UseSerilog() // Serilog tự động inject ILogger<T>
            .ConfigureServices((context, services) =>
            {
                // Configuration binding — IOptionsMonitor<AppConfig>
                services.Configure<AppConfig>(
                    context.Configuration.GetSection(AppConfig.SectionName));

                // Register services
                services.AddSingleton<IConfigService, ConfigService>();
                services.AddSingleton<IDiscoveryService>(sp =>
                {
                    var config = sp.GetRequiredService<IConfigService>();
                    return new DiscoveryService(
                        nodeId: config.GetNodeId(),
                        nodeName: Environment.MachineName,
                        tcpPort: config.GetTcpPort(),
                        udpPort: config.GetUdpPort()
                    );
                });
                services.AddSingleton<INodePersistenceService, NodePersistenceService>();
                services.AddSingleton<ISocketService>(sp =>
                {
                    var discovery = sp.GetRequiredService<IDiscoveryService>();
                    var config = sp.GetRequiredService<IConfigService>();
                    return new SocketService(
                        discoveryService: discovery,
                        configService: config,
                        nodeId: config.GetNodeId(),
                        tcpPort: config.GetTcpPort()
                    );
                });

                // Main form
                services.AddTransient<MainForm>();
            });
}
