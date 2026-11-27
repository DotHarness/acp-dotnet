using System.Net;
using DotHarness.Acp.Transport;
using DotHarness.Acp.Transports.Remote;
using DotHarness.Acp.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class RemoteSample
{
    public static async Task ServeAsync()
    {
        await using var remote = new AcpRemoteServer(async (_, transport, ct) =>
        {
            var echo = new EchoAgent();
            await using var agent = new AcpV2Agent(transport, echo);
            echo.Client = agent.Client;
            await agent.Connection.Completion.WaitAsync(ct);
        }, new AcpRemoteOptions { AllowHttp11 = true });

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapMethods("/acp", ["GET", "POST", "DELETE"], (HttpContext context) => remote.HandleAsync(context));
        await app.StartAsync();
        Console.WriteLine(app.Urls.Single() + "/acp");
        await Console.In.ReadLineAsync();
        await app.StopAsync();
    }

    public static async Task RunClientAsync(Uri endpoint, CancellationToken ct)
    {
        IAcpTransport transport = endpoint.Scheme is "ws" or "wss"
            ? await AcpWebSocketTransport.ConnectAsync(endpoint, ct: ct)
            : new AcpHttpTransport(endpoint, options: new AcpRemoteOptions { AllowHttp11 = true });
        await EchoClient.RunAsync(transport, ct);
    }
}
