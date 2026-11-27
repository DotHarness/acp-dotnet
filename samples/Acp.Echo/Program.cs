using System.Diagnostics;
using DotHarness.Acp.Transport;
using DotHarness.Acp.V1;

if (args is ["agent"])
{
    var echo = new EchoAgent();
    await using var agent = new AcpV1Agent(
        new StdioTransport(Console.OpenStandardInput(), Console.OpenStandardOutput()), echo);
    echo.Client = agent.Client;
    await agent.Connection.Completion;
    return 0;
}

if (args is ["client", var executable, .. var agentArgs])
{
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true
    };
    foreach (var argument in agentArgs)
        start.ArgumentList.Add(argument);

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start agent.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ct = timeout.Token;
    await using (var client = new AcpV1Client(
        new StdioTransport(process.StandardOutput.BaseStream, process.StandardInput.BaseStream), new EchoClient()))
    {
        await client.InitializeAsync(new InitializeRequest
        {
            ProtocolVersion = new(1),
            ClientInfo = new Implementation { Name = "acp-echo-client", Version = "1" }
        }, ct);

        var session = await client.Agent.SessionNewAsync(new NewSessionRequest
        {
            Cwd = Environment.CurrentDirectory,
            McpServers = []
        }, ct);
        var result = await client.Agent.SessionPromptAsync(new PromptRequest
        {
            SessionId = session.SessionId,
            Prompt = [EchoAgent.Text("Hello from .NET")]
        }, ct);
        Console.WriteLine($"stopReason={result.StopReason.Value}");
    }
    await process.WaitForExitAsync(ct);
    return process.ExitCode;
}

Console.Error.WriteLine("Usage: Acp.Echo agent | client EXECUTABLE [AGENT_ARGS...]");
return 2;

sealed class EchoClient : IAcpClientHandler
{
    public ValueTask SessionUpdateAsync(SessionNotification parameters, CancellationToken ct)
    {
        if (parameters.Update is SessionUpdate.Case2 { Value.Content: ContentBlock.Case1 text })
            Console.WriteLine(text.Value.Text);
        return ValueTask.CompletedTask;
    }
}
