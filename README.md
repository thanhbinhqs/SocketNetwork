# SocketNetwork

**Real-time distributed node communication system** built with .NET 10 — UDP discovery, TCP messaging, reconnect logic, and cross-platform UI (Avalonia + WinForms).

## Architecture Overview

```
┌─────────────┐     UDP Broadcast (port 42069)     ┌─────────────┐
│   Node A    │ ◄──────────────────────────────►   │   Node B    │
│  (Server)   │     "I'm here" heartbeat            │  (Server)   │
└──────┬──────┘                                     └──────┬──────┘
       │                                                    │
       │    TCP (port 42070)                                 │
       │   Length-prefixed messages                         │
       │ ◄──────────────────────────────────────────────────►│
       │                                                    │
       │    #ID:DATA                                        │
       │   e.g. #SC001:temperature=25.4                     │
```

Each node runs as both a **TCP Server** (listening for incoming data) and a **UDP Discovery agent** (broadcasting its presence and listening for other nodes).

## Features

| Feature | Implementation | Why |
|---------|---------------|-----|
| **Auto-discovery** | UDP broadcast on port 42069 | Zero configuration — nodes find each other automatically |
| **Data transfer** | TCP with length-prefixed framing | Reliable delivery with message boundary safety |
| **Reconnect** | Exponential backoff: 1s → 2s → 4s → ... → 60s | Survives transient network failures |
| **Node persistence** | JSON file (`nodes.json`) | Remembers known nodes across restarts |
| **Hot-reload config** | `IOptionsMonitor<T>` | Change `appsettings.json` without restarting |
| **Logging** | Serilog (file + console + UI bridge) | Structured logging with real-time UI display |
| **DI Container** | `Microsoft.Extensions.Hosting` | Clean dependency management, testable services |
| **Cross-platform UI** | Avalonia (Linux/macOS) + WinForms (Windows) | Works everywhere |

## Project Structure

```
SocketNetwork/
├── SocketNetwork.slnx                     # Solution file (new .NET 10 format)
├── .gitignore
├── README.md
└── src/
    ├── Core/                              # Interfaces & Models (net10.0)
    │   ├── Interfaces/
    │   │   ├── IDiscoveryService.cs        # UDP discovery contract
    │   │   ├── ISocketService.cs           # TCP communication contract
    │   │   ├── IConfigService.cs           # Configuration contract
    │   │   └── INodePersistenceService.cs  # Node persistence contract
    │   └── Models/
    │       ├── NodeInfo.cs                 # Node metadata (record)
    │       └── ScannerData.cs              # #ID:DATA message (record)
    │
    ├── Infrastructure/                    # Service implementations (net10.0)
    │   ├── Services/
    │   │   ├── DiscoveryService.cs         # UDP broadcast heartbeat + timeout
    │   │   ├── SocketService.cs            # TCP server/client + reconnect
    │   │   ├── ConfigService.cs            # IOptionsMonitor hot-reload config
    │   │   └── NodePersistenceService.cs   # JSON file persistence
    │   └── Logging/
    │       └── UILogSink.cs                # Serilog sink → UI bridge
    │
    ├── UI/                                # Windows Forms UI (net10.0-windows)
    │   ├── Program.cs                     # Generic Host + DI
    │   └── MainForm.cs                    # Dark-themed UI (programmatic layout)
    │
    └── Avalonia/                          # Cross-platform UI (net10.0)
        ├── Program.cs                     # Generic Host + DI
        ├── App.axaml / .cs               # Dark FluentTheme
        ├── MainWindow.axaml / .cs        # Split view + event wiring
        └── appsettings.json
```

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Windows (for WinForms) or Linux/macOS (for Avalonia)
- A display environment (X11/Wayland for Linux, native for Windows/macOS)

### Run the Application

```bash
# Clone the repo
git clone https://github.com/thanhbinhqs/SocketNetwork.git
cd SocketNetwork

# Run Avalonia UI (cross-platform — Linux, macOS, Windows)
dotnet run --project src/Avalonia

# Run WinForms UI (Windows only)
dotnet run --project src/UI
```

### Running Multiple Nodes

To test the network, start multiple instances:

```bash
# Terminal 1 — default Node
dotnet run --project src/Avalonia

# Terminal 2 — change node config
APPCONFIG__NODEID="node-2" dotnet run --project src/Avalonia

# Terminal 3 — different port (edit appsettings.json first)
APPCONFIG__NODEID="node-3" APPCONFIG__TCPPORT=42071 dotnet run --project src/Avalonia
```

## Configuration

### `appsettings.json`

```json
{
  "AppConfig": {
    "NodeId": "node-001",              // Unique node identifier
    "TcpPort": 42070,                   // TCP messaging port
    "UdpPort": 42069,                   // UDP discovery port
    "DiscoveryIntervalSeconds": 5,      // Heartbeat broadcast interval
    "NodeTimeoutSeconds": 15            // Node considered offline after
  },
  "Serilog": {
    "MinimumLevel": "Information",
    "WriteTo": [
      { "Name": "Console" },
      { "Name": "File", "Args": { "path": "logs/socketnetwork-.log", "rollingInterval": "Day" } }
    ]
  }
}
```

Config is hot-reloaded automatically — edit the file while the app runs, and services pick up changes.

### Environment Variable Overrides

```bash
# Override any config value using the pattern: APPCONFIG__<Key>
APPCONFIG__NODEID="scanner-01" APPCONFIG__TCPPORT=42072 dotnet run --project src/Avalonia
```

## Protocol

### UDP Discovery

Nodes broadcast a JSON-serialized `NodeInfo` every **5 seconds**:

```json
{
  "nodeId": "node-001",
  "nodeName": "server-1",
  "ipAddress": "192.168.1.100",
  "port": 42070,
  "lastSeen": "2026-06-10T12:00:00Z",
  "isOnline": true
}
```

If no heartbeat is received from a node within **15 seconds**, it's marked offline and the `OnNodeLost` event fires.

### TCP Data Transfer

Messages use **length-prefixed framing**:

```
[4 bytes: Int32 (big-endian)] [N bytes: UTF-8 payload]
│                              │
└── Payload length             └── Data (e.g. "#ID:DATA")
```

Each node listens on its TCP port and any discovered node can send data to it.

### Scanner Data Format

```
#ID:DATA
```

| Part | Example | Description |
|------|---------|-------------|
| `#` | `#` | Start marker |
| `ID` | `SC001` | Scanner/device identifier |
| `:` | `:` | Separator |
| `DATA` | `temperature=25.4` | Payload content |

## API — Using the Library in Your Project

### Add References

```bash
dotnet add reference src/Core/SocketNetwork.Core.csproj
dotnet add reference src/Infrastructure/SocketNetwork.Infrastructure.csproj
```

### Register Services (DI)

```csharp
// In your Program.cs or Startup
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SocketNetwork.Core.Interfaces;
using SocketNetwork.Infrastructure.Services;

var host = Host.CreateDefaultBuilder(args)
    .ConfigureServices((context, services) =>
    {
        // 1. Bind configuration
        services.Configure<AppConfig>(
            context.Configuration.GetSection(AppConfig.SectionName));

        // 2. Register services
        services.AddSingleton<IConfigService, ConfigService>();
        services.AddSingleton<INodePersistenceService, NodePersistenceService>();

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
    })
    .Build();
```

### Start Services

```csharp
var discovery = host.Services.GetRequiredService<IDiscoveryService>();
var socket = host.Services.GetRequiredService<ISocketService>();

var cts = new CancellationTokenSource();

// Listen for events
discovery.OnNodeDiscovered += node =>
{
    Console.WriteLine($"Found: {node.NodeName} @ {node.IPAddress}");
    return Task.CompletedTask;
};

socket.OnDataReceived += data =>
{
    Console.WriteLine($"Data from {data.NodeId}: {data.Data}");
    return Task.CompletedTask;
};

// Start both services
await Task.WhenAll(
    socket.StartServerAsync(cts.Token),
    discovery.StartDiscoveryAsync(cts.Token)
);
```

### Send Data

```csharp
// Send to a specific node
await socket.SendDataToEndpointAsync("192.168.1.50", 42070, "#SC001:temperature=25.4");

// Broadcast to all discovered nodes
await socket.BroadcastDataAsync("#SC001:humidity=78.2");

// Get list of online nodes
var onlineNodes = discovery.GetOnlineNodes();
foreach (var node in onlineNodes.Values)
{
    Console.WriteLine($"{node.NodeName} is online");
}
```

## Protocol Details for Custom Implementations

You can communicate with SocketNetwork nodes from **any language** (Python, C++, Java, etc.).

### UDP Discovery

```
Send (broadcast):  JSON({NodeInfo}) → UDP :42069
Receive:           JSON({NodeInfo}) ← UDP :42069
```

### TCP Data

```
Connect → TCP :<node-port>
Send:    [4 bytes: payload length (big-endian)] [UTF-8 bytes: #ID:DATA]
Receive: [4 bytes: payload length (big-endian)] [UTF-8 bytes: #ID:DATA]
```

### Python Example

```python
import socket
import json
import struct

# Send data to a SocketNetwork node
def send_data(ip, port, node_id, data):
    payload = f"#{node_id}:{data}"
    payload_bytes = payload.encode("utf-8")
    
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.connect((ip, port))
        # Length-prefixed framing
        sock.sendall(struct.pack("!i", len(payload_bytes)) + payload_bytes)

send_data("192.168.1.100", 42070, "PYTHON", "temperature=30.1")
```

## Architecture Decisions

| Decision | Choice | Rationale |
|----------|--------|-----------|
| **Discovery** | UDP Broadcast | Connectionless, no configuration needed, native subnet broadcast |
| **Messaging** | TCP length-prefixed | TCP is a stream — need message boundaries to avoid partial reads |
| **Thread safety** | `ConcurrentDictionary` | Lock-free reads, safe concurrent writes from multiple tasks |
| **Mutable config** | `class AppConfig` (not `record`) | Options pattern requires mutable properties for binding |
| **DI container** | `Microsoft.Extensions.Hosting` | Industry standard for .NET, supports `IOptionsMonitor`, `ILogger<T>`, `IHostedService` |
| **Log → UI** | `UILogSink` + `ConcurrentQueue` | Thread-safe producer-consumer, no cross-thread Invoke spam |
| **Persistence** | JSON + atomic write | Simple, human-readable, safe against crashes (write .tmp → rename) |
| **Reconnect** | Exponential backoff | Prevents thundering herd, adapts to network conditions |

## Contributing

1. Fork the repository
2. Create a feature branch (`git checkout -b feature/my-feature`)
3. Build and test (`dotnet build`)
4. Commit changes (`git commit -am 'Add my feature'`)
5. Push to the branch (`git push origin feature/my-feature`)
6. Open a Pull Request

## License

MIT
