using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Socks5Server;

public class Socks5Worker : BackgroundService
{
    private readonly ILogger<Socks5Worker> _logger;
    private readonly IConfiguration _configuration;
    private readonly List<UserInfo> _users;

    public Socks5Worker(ILogger<Socks5Worker> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
        _users = [];

        var usersSection = _configuration.GetSection("Socks5:Users");
        foreach (var section in usersSection.GetChildren())
        {
            var u = section.GetValue<string>("Username");
            var p = section.GetValue<string>("Password");
            if (!string.IsNullOrEmpty(u) && !string.IsNullOrEmpty(p))
                _users.Add(UserInfo.Create(u, p));
        }

        if (_users.Count == 0)
        {
            _users.Add(UserInfo.Create("admin", "admin"));
            _logger.LogWarning("No users configured. Using default user: admin / admin");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = _configuration.GetValue("Socks5:Port", 1080);
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        
        try
        {
            listener.Bind(new IPEndPoint(IPAddress.Any, port));
            listener.Listen(100);
            _logger.LogInformation("SOCKS5 Server started on port {Port}", port);
            _logger.LogInformation("Authentication enabled: {Enabled}", _users.Count > 0);

            while (!stoppingToken.IsCancellationRequested)
            {
                var clientSocket = await listener.AcceptAsync(stoppingToken);
                _ = HandleClientAsync(clientSocket, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 优雅关闭
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Fatal error in SOCKS5 listener");
        }
        finally
        {
            listener.Dispose();
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        try
        {
            var connection = new Socks5Connection(client, _users, _logger);
            await connection.HandleAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in client handling loop");
        }
        finally
        {
            client.Dispose();
        }
    }
}
