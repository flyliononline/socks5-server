using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Socks5Server;

public class Socks5Connection
{
    private const int HandshakeTimeoutSeconds = 10;
    private const int ConnectTimeoutSeconds = 10;
    private const int IdleTimeoutMinutes = 10;
    private const int BufferSize = 8192; // 8KB

    private readonly Socket _client;
    private readonly List<UserInfo> _users;
    private readonly ILogger _logger;

    public Socks5Connection(Socket client, List<UserInfo> users, ILogger logger)
    {
        _client = client;
        _users = users;
        _logger = logger;
        
        _client.NoDelay = true;
        SetKeepAlive(_client);
    }

    private static void SetKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch { }
    }

    public async Task HandleAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var clientStream = new NetworkStream(_client, true);

            // 1. 握手和认证
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(HandshakeTimeoutSeconds));
                if (!await DoHandshakeAndAuthAsync(clientStream, cts.Token))
                    return;
            }

            // 2. 请求处理
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                // 注意：UDP ASSOCIATE 可能会长时间保持控制连接打开，
                // 因此我们仅将 ConnectTimeout 应用于初始请求解析/设置。
                // 实际的长时间运行任务管理它们自己的生命周期。
                cts.CancelAfter(TimeSpan.FromSeconds(ConnectTimeoutSeconds));
                
                await HandleRequestAsync(clientStream, cts.Token, stoppingToken);
            }
        }
        catch (OperationCanceledException) { /* 超时或关闭 */ }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling SOCKS5 connection from {RemoteEndPoint}", _client.RemoteEndPoint);
        }
    }

    private async Task<bool> DoHandshakeAndAuthAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(512);
        try
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read < 2 || buffer[0] != 0x05)
                return false;

            var methodsCount = buffer[1];
            bool supportsAuth = false;
            for (int i = 0; i < methodsCount; i++)
                if (buffer[i + 2] == 0x02)
                    supportsAuth = true;

            if (_users.Count > 0)
            {
                if (!supportsAuth)
                {
                    await stream.WriteAsync(new byte[] { 0x05, 0xFF }, ct);
                    return false;
                }

                await stream.WriteAsync(new byte[] { 0x05, 0x02 }, ct);
                
                // 认证请求
                read = await stream.ReadAsync(buffer, ct);
                if (read < 2 || buffer[0] != 0x01)
                    return false;

                var uLen = buffer[1];
                var username = Encoding.UTF8.GetString(buffer, 2, uLen);
                var pLen = buffer[2 + uLen];
                var password = Encoding.UTF8.GetString(buffer, 2 + uLen + 1, pLen);

                if (_users.Any(u => u.Match(username, password)))
                {
                    await stream.WriteAsync(new byte[] { 0x01, 0x00 }, ct);
                    return true;
                }
                else
                {
                    await stream.WriteAsync(new byte[] { 0x01, 0x01 }, ct);
                    return false;
                }
            }
            else
            {
                await stream.WriteAsync(new byte[] { 0x05, 0x00 }, ct);
                return true;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task HandleRequestAsync(NetworkStream stream, CancellationToken setupToken, CancellationToken stoppingToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(512);
        try
        {
            var read = await stream.ReadAsync(buffer, setupToken);
            if (read < 4 || buffer[0] != 0x05)
            {
                // 无效请求
                return;
            }

            var cmd = buffer[1];
            
            if (cmd == 0x01) // 连接 (CONNECT)
            {
                await HandleConnectCommandAsync(stream, buffer, setupToken, stoppingToken);
            }
            else if (cmd == 0x03) // UDP 关联 (UDP ASSOCIATE)
            {
                await HandleUdpAssociateCommandAsync(stream, setupToken, stoppingToken);
            }
            else
            {
                // 0x07 = 不支持的命令
                await stream.WriteAsync(new byte[] { 0x05, 0x07, 0x00, 0x01, 0,0,0,0, 0,0 }, setupToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task HandleConnectCommandAsync(NetworkStream stream, byte[] buffer, CancellationToken setupToken, CancellationToken stoppingToken)
    {
        string destAddress;
        int destPort;
        try
        {
            (destAddress, destPort) = ParseAddress(buffer);
        }
        catch
        {
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 0,0,0,0, 0,0 }, setupToken);
            return;
        }

        _logger.LogInformation("TCP Connect to {Target}:{Port}", destAddress, destPort);

        try
        {
            var targetSocket = new Socket(SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            SetKeepAlive(targetSocket);
            await targetSocket.ConnectAsync(destAddress, destPort, setupToken);
            
            // 回复成功
            await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0,0,0,0, 0,0 }, setupToken);
            
            // 开始转发
            await using var targetStream = new NetworkStream(targetSocket, true);
            await DoRelayAsync(stream, targetStream, stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed connect to {Target}:{Port}", destAddress, destPort);
            // 主机不可达
            await stream.WriteAsync(new byte[] { 0x05, 0x04, 0x00, 0x01, 0,0,0,0, 0,0 }, setupToken);
        }
    }

    private async Task HandleUdpAssociateCommandAsync(NetworkStream stream, CancellationToken setupToken, CancellationToken stoppingToken)
    {
        // 对于 UDP Associate，我们严格来说不需要请求中提供的 DST.ADDR/PORT
        // 来设置套接字，但如果我们进行严格检查，应该解析它以正确使用缓冲区
        // 。既然我们已经在调用者中读取了缓冲区，并传递了它……
        // 等等，'HandleRequestAsync' 读取了缓冲区，但 'HandleUdpAssociateCommandAsync' 没有接收到它。
        // 'HandleRequestAsync' 中的缓冲区包含完整的请求。
        // 我们将只绑定一个新的 UDP 套接字。
        
        Socket udpSocket;
        int boundPort;
        IPAddress boundIp;

        try 
        {
            udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udpSocket.Bind(new IPEndPoint(IPAddress.Any, 0));
            var localEp = (IPEndPoint) udpSocket.LocalEndPoint!;
            boundPort = localEp.Port;
            
            // 我们需要告诉客户端将 UDP 数据包发送到哪里。
            // 理想情况下，这是客户端连接到我们的 IP 地址。
            if (_client.LocalEndPoint is IPEndPoint tcpLocalEp)
            {
                boundIp = tcpLocalEp.Address;
            }
            else
            {
                boundIp = IPAddress.Any; // 回退，尽管 0.0.0.0 对客户端通常无效
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create UDP socket");
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 0,0,0,0, 0,0 }, setupToken);
            return;
        }

        _logger.LogInformation("UDP Associate bound at {BoundIP}:{BoundPort}", boundIp, boundPort);

        // 发送回复：0x00 成功
        // BND.ADDR (IPv4) + BND.PORT
        var reply = new byte[10];
        reply[0] = 0x05;
        reply[1] = 0x00; // 成功
        reply[2] = 0x00; // 保留 (RSV)
        reply[3] = 0x01; // IPv4
        
        var ipBytes = boundIp.GetAddressBytes();
        // 如果 boundIp 是 IPv6，我们应该处理它，但为了简单起见，代码目前假设为 IPv4。
        if (ipBytes.Length == 16) 
        {
             // 如果需要，处理 IPv6 回复逻辑，但为了稳定性，让我们先坚持使用 IPv4
             // 或者检查套接字地址族。
             // 重新映射 IPv6 映射的 IPv4？
             if (boundIp.IsIPv4MappedToIPv6) ipBytes = boundIp.MapToIPv4().GetAddressBytes();
        }
        
        if (ipBytes.Length != 4)
        {
             // 如果我们以某种方式获得了非 IPv4 并且没有处理它，则回退到 0.0.0.0
             ipBytes = new byte[4]; 
        }

        Array.Copy(ipBytes, 0, reply, 4, 4);
        reply[8] = (byte)(boundPort >> 8);
        reply[9] = (byte)(boundPort & 0xFF);

        try
        {
            await stream.WriteAsync(reply, setupToken);
        }
        catch
        {
            udpSocket.Dispose();
            return;
        }

        // 开始 UDP 转发循环
        // TCP 连接必须保持活动状态。如果它关闭，我们将关闭 UDP 套接字。
        // 我们只需要等待 TCP 流的数据（不应该到达）或关闭。
        
        using (udpSocket)
        {
             var udpTask = RunUdpRelayAsync(udpSocket, stoppingToken);
             var tcpMonitor = MonitorTcpCloseAsync(stream, stoppingToken);
             
             await Task.WhenAny(udpTask, tcpMonitor);
        }
    }

    private static async Task MonitorTcpCloseAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[1];
        try 
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, 0, 1, ct);
                if (read == 0) break; // 已关闭
            }
        }
        catch { }
    }

    private static async Task RunUdpRelayAsync(Socket udpSocket, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
        
        // 我们需要跟踪“客户端”端点（谁向我们发送了第一个数据包）
        // 这样我们就知道要把回复发送到哪里。
        EndPoint? clientEp = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await udpSocket.ReceiveFromAsync(buffer, SocketFlags.None, remoteEp, ct);
                var sender = result.RemoteEndPoint;
                var len = result.ReceivedBytes;

                if (len <= 0)
                    continue;

                // 简单逻辑：
                // 1. 如果我们还没有看到客户端，第一个发送者就是客户端。
                // 2. 如果发送者 == 客户端，解包并转发到目标。
                // 3. 如果发送者 != 客户端，它是目标响应。封装并转发给客户端。
                
                clientEp ??= sender;

                if (sender.Equals(clientEp))
                {
                    // 数据包来自客户端 -> 发往目标
                    // 格式：RSV(2) FRAG(1) ATYP(1) DST.ADDR DST.PORT DATA
                    if (len < 10) continue; // 最小头部大小（粗略）
                    
                    if (buffer[0] != 0x00 || buffer[1] != 0x00) continue; // RSV 必须为 0
                    if (buffer[2] != 0x00) continue; // 不支持 FRAG

                    int headerLen = 0;
                    IPEndPoint? targetEp = null;

                    try 
                    {
                        var atyp = buffer[3];
                        if (atyp == 0x01) // IPv4
                        {
                            var ip = new IPAddress(buffer.AsSpan(4, 4));
                            var port = (buffer[8] << 8) | buffer[9];
                            targetEp = new IPEndPoint(ip, port);
                            headerLen = 10;
                        }
                        else if (atyp == 0x03) // 域名 - 在没有 DNS 解析的简单 UDP 转发中不完全支持
                        {
                            // 如果我们得到一个域名，我们应该解析它吗？
                            // UDP 转发通常为了性能期望解析后的 IP，但规范允许域名。
                            // 为了本次更新的简单性/性能，我们跳过域名逻辑或实现最小化逻辑。
                            // 让我们实现最小化逻辑。
                            var domainLen = buffer[4];
                            var domain = Encoding.UTF8.GetString(buffer, 5, domainLen);
                            var port = (buffer[5 + domainLen] << 8) | buffer[5 + domainLen + 1];
                            
                            var ips = await Dns.GetHostAddressesAsync(domain, ct);
                            if (ips.Length > 0)
                            {
                                targetEp = new IPEndPoint(ips[0], port);
                                headerLen = 5 + domainLen + 2;
                            }
                        }
                        else if (atyp == 0x04) // IPv6
                        {
                            var ip = new IPAddress(buffer.AsSpan(4, 16));
                            var port = (buffer[20] << 8) | buffer[21];
                            targetEp = new IPEndPoint(ip, port);
                            headerLen = 22;
                        }
                    }
                    catch { continue; }

                    if (targetEp != null && headerLen > 0 && len > headerLen)
                    {
                        var payloadLen = len - headerLen;
                        // 发送有效载荷到目标
                        // 我们必须只发送有效载荷。
                        // 我们可以使用相同的缓冲区吗？不，SendToAsync 接受 ReadOnlyMemory。
                        // 我们需要切片。
                        await udpSocket.SendToAsync(new ArraySegment<byte>(buffer, headerLen, payloadLen), SocketFlags.None, targetEp, ct);
                    }
                }
                else
                {
                    // 数据包来自目标 -> 发往客户端
                    // 封装头部：RSV(2) FRAG(1) ATYP(1) SRC.ADDR SRC.PORT DATA
                    // 我们需要构建一个新的数据包。
                    // 最大 UDP 大小 65535。
                    
                    // 为了避免额外的分配，我们可以双缓冲或使用单独的缓冲区进行回复。
                    // 目前，租用一个小头部缓冲区还是只用一个新的？
                    // 理想情况下，我们构建头部并复制数据。
                    // 或者如果可用，我们使用 Scatter/Gather API？
                    // SendToAsync 不容易支持 UDP 的缓冲区列表。
                    
                    // 让我们假设响应缓冲区。
                    var responseBuffer = ArrayPool<byte>.Shared.Rent(len + 256);
                    try 
                    {
                        responseBuffer[0] = 0x00;
                        responseBuffer[1] = 0x00;
                        responseBuffer[2] = 0x00; // FRAG
                        
                        int headerLen = 0;
                        if (sender is IPEndPoint ipSender)
                        {
                            if (ipSender.AddressFamily == AddressFamily.InterNetwork)
                            {
                                responseBuffer[3] = 0x01;
                                ipSender.Address.GetAddressBytes().CopyTo(responseBuffer, 4);
                                responseBuffer[8] = (byte)(ipSender.Port >> 8);
                                responseBuffer[9] = (byte)(ipSender.Port & 0xFF);
                                headerLen = 10;
                            }
                            else if (ipSender.AddressFamily == AddressFamily.InterNetworkV6)
                            {
                                responseBuffer[3] = 0x04;
                                ipSender.Address.GetAddressBytes().CopyTo(responseBuffer, 4);
                                responseBuffer[20] = (byte)(ipSender.Port >> 8);
                                responseBuffer[21] = (byte)(ipSender.Port & 0xFF);
                                headerLen = 22;
                            }
                        }
                        
                        if (headerLen > 0)
                        {
                            // 复制有效载荷
                            Array.Copy(buffer, 0, responseBuffer, headerLen, len);
                            await udpSocket.SendToAsync(new ArraySegment<byte>(responseBuffer, 0, headerLen + len), SocketFlags.None, clientEp, ct);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(responseBuffer);
                    }
                }
            }
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task DoRelayAsync(NetworkStream client, NetworkStream target, CancellationToken stoppingToken)
    {
        var clientToTarget = PumpAsync(client, target, stoppingToken);
        var targetToClient = PumpAsync(target, client, stoppingToken);

        await Task.WhenAny(clientToTarget, targetToClient);
    }

    private static async Task PumpAsync(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMinutes(IdleTimeoutMinutes));

                int read;
                try
                {
                    read = await source.ReadAsync(buffer, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested)
                        throw;
                    return;
                }

                if (read == 0)
                    return;

                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (string Address, int Port) ParseAddress(byte[] buffer)
    {
        var atyp = buffer[3];
        string address;
        int offset = 4;

        switch (atyp)
        {
            case 0x01: // IPv4
                address = new IPAddress(buffer[offset..(offset + 4)]).ToString();
                offset += 4;
                break;
            case 0x03: // 域名
                var domainLen = buffer[offset];
                offset++;
                address = Encoding.UTF8.GetString(buffer, offset, domainLen);
                offset += domainLen;
                break;
            case 0x04: // IPv6
                address = new IPAddress(buffer[offset..(offset + 16)]).ToString();
                offset += 16;
                break;
            default:
                throw new NotSupportedException("Unknown ATYP");
        }
        var port = (buffer[offset] << 8) | buffer[offset + 1];
        return (address, port);
    }
}