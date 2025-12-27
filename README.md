# Socks5Server

A high-performance .NET 10.0 implementation of a SOCKS5 server, modernized with Microsoft.Extensions.Hosting and Native AOT.

## Features

- **Protocol Support**: Full implementation of the SOCKS5 protocol (RFC 1928).
- **Command Support**:
  - `CONNECT`: Standard TCP proxying.
  - `UDP ASSOCIATE`: UDP packet relaying (supports FRAG=0).
- **Authentication**:
  - Username/Password authentication (RFC 1929).
  - "No Authentication" method (if configured).
- **Modern Architecture**:
  - Built on **.NET 10.0**.
  - Uses `Microsoft.Extensions.Hosting` for production-grade lifecycle management and logging.
  - **Native AOT**: Compiles to a standalone native binary with minimal footprint and instant startup.
  - Asynchronous I/O using `System.IO.Pipelines` concepts (via `NetworkStream` and `ArrayPool`).
- **Configuration**:
  - Flexible configuration via `appsettings.json` or Environment Variables.
  - Command-line interface (CLI) overrides using `System.CommandLine`.
- **Deployment**:
  - Docker-ready with a multi-stage `Dockerfile` optimized for Native AOT (Distroless-style runtime).

## Getting Started

### Prerequisites

- .NET 10.0 SDK (for building)
- Docker (optional, for containerized execution)

### Installation & Run

#### From Source

```bash
# Clone the repository
git clone <repository-url>
cd Socks5Server

# Run directly
dotnet run --project Socks5Server/Socks5Server.csproj -- --port 1080 --verbose
```

#### CLI Options

| Option | Alias | Description |
|--------|-------|-------------|
| `--port <int>` | `-p` | Port to listen on (overrides appsettings). Default: 1080 |
| `--username <str>` | `-u` | Single user override for authentication. |
| `--password <str>` | `-pwd` | Password for the single user override. |
| `--verbose` | `-v` | Enable Debug level logging. |
| `--help` | `-?` | Show help message. |

### Configuration

Configuration is primarily handled via `appsettings.json`.

**Example `appsettings.json`:**

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.Hosting.Lifetime": "Information"
    }
  },
  "Socks5": {
    "Port": 1080,
    "Users": [
      {
        "Username": "admin",
        "Password": "admin"
      }
    ]
  }
}
```

> **Note:** If no users are configured (and no CLI args provided), the server defaults to user `admin` with password `admin` for safety.

## Docker

Build and run the lightweight Native AOT image:

```bash
# Build the image
docker build -t socks5server -f Socks5Server/Dockerfile .

# Run container (mapping port 1080)
docker run -d -p 1080:1080 --name socks5 socks5server
```

## Technical Details

- **UDP Relay**: Supports standard UDP packet forwarding. Note that domain name resolution in UDP headers is minimally implemented.
- **IPv6**: Partially supported (parsing logic exists), but primarily tested on IPv4.
- **Performance**: Utilizes `ArrayPool<byte>.Shared` to minimize GC pressure during high-throughput data relaying.
