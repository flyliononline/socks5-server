using System.CommandLine;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Socks5Server;

// 端口选项
var portOption = new Option<int?>("--port", "-p")
{
    Description = "The port to listen on (overrides appsettings.json)"
};

// 用户名选项
var userOption = new Option<string?>("--username", "-u")
{
    Description = "The username for authentication (overrides default user)"
};

// 密码选项
var passOption = new Option<string?>("--password", "-pwd")
{
    Description = "The password for authentication (overrides default password)"
};

// 详细日志选项
var verboseOption = new Option<bool>("--verbose", "-v")
{
    Description = "Enable verbose (Debug) logging"
};

var rootCommand = new RootCommand("Socks5Server - A .NET 10 SOCKS5 Proxy")
{
    portOption,
    userOption,
    passOption,
    verboseOption
};

rootCommand.SetAction(parseResult =>
{
    var port = parseResult.GetValue(portOption);
    var username = parseResult.GetValue(userOption);
    var password = parseResult.GetValue(passOption);
    var verbose = parseResult.GetValue(verboseOption);

    // 因为我们要在这里处理参数，所以传递空参数给 Host builder。
    var builder = Host.CreateApplicationBuilder([]);

    // 应用 CLI 覆盖
    // 1. 端口
    if (port.HasValue)
        builder.Configuration["Socks5:Port"] = port.Value.ToString();

    // 2. 认证
    // 如果提供了 CLI 参数，我们将覆盖列表中的第一个用户 (索引 0)。
    // 这允许简单的单用户覆盖，而无需复杂的数组操作。
    if (!string.IsNullOrEmpty(username))
        builder.Configuration["Socks5:Users:0:Username"] = username;

    if (!string.IsNullOrEmpty(password))
        builder.Configuration["Socks5:Users:0:Password"] = password;

    // 3. 日志
    if (verbose)
        builder.Logging.SetMinimumLevel(LogLevel.Debug);

    builder.Services.AddHostedService<Socks5Worker>();

    var host = builder.Build();
    host.Run();
});

return await rootCommand.Parse(args).InvokeAsync();
