using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Infrastructure.Logging;
using SocketNetwork.Infrastructure.Services;

namespace SocketNetwork.Avalonia;

/// <summary>
/// Entry point — tích hợp Generic Host + DI + Serilog cho Avalonia.
/// Lưu IServiceProvider vào static field để App.OnFrameworkInitializationCompleted dùng.
/// Lý do: Avalonia platform phải được init trước khi Window constructors chạy.
/// </summary>
internal static class Program
{
    /// <summary>
    /// ServiceProvider toàn ứng dụng — được khởi tạo trước Avalonia.
    /// App.OnFrameworkInitializationCompleted dùng field này để resolve MainWindow.
    /// </summary>
    public static IServiceProvider? ServiceProvider { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        var host = CreateHostBuilder(args).Build();
        ServiceProvider = host.Services;

        // Resolve UILogSink từ DI (singleton) và gắn vào Serilog pipeline
        var uiLogSink = host.Services.GetRequiredService<UILogSink>();
        Log.Logger = new LoggerConfiguration()
            .ReadFrom.Configuration(host.Services.GetRequiredService<IConfiguration>())
            .WriteTo.Sink(uiLogSink)
            .CreateLogger();

        try
        {
            Log.Information("=== SocketNetwork (Avalonia) Starting ===");
            BuildAvaloniaApp(args).StartWithClassicDesktopLifetime(args);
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

    public static AppBuilder BuildAvaloniaApp(string[] args)
        => AppBuilder.Configure(() => new App())
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .UseContentRoot(AppDomain.CurrentDomain.BaseDirectory)
            .ConfigureAppConfiguration((context, config) =>
            {
                config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
            })
            .UseSerilog()
            .ConfigureServices((context, services) =>
            {
                services.Configure<AppConfig>(
                    context.Configuration.GetSection(AppConfig.SectionName));

                services.AddSingleton<IConfigService, ConfigService>();
                services.AddSingleton<UILogSink>();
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

                services.AddTransient<MainWindow>();
            });
}
