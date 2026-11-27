using System.Diagnostics;
using System.Text.Json;
using DotHarness.Acp.Transport;
using DotHarness.Acp.V2;

if (args is ["agent"])
{
    var echo = new EchoAgent();
    await using var agent = new AcpV2Agent(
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
    await EchoClient.RunAsync(
        new StdioTransport(process.StandardOutput.BaseStream, process.StandardInput.BaseStream), ct);
    await process.WaitForExitAsync(ct);
    return process.ExitCode;
}

if (args is ["remote-server"])
{
    await RemoteSample.ServeAsync();
    return 0;
}

if (args is ["remote-client", var endpoint])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await RemoteSample.RunClientAsync(new Uri(endpoint, UriKind.Absolute), timeout.Token);
    return 0;
}

Console.Error.WriteLine("Usage: Acp.Echo.V2 agent | client EXECUTABLE [ARGS...] | remote-server | remote-client URI");
return 2;

sealed class EchoClient : IAcpClientHandler
{
    public TaskCompletionSource<string> Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task RunAsync(IAcpTransport transport, CancellationToken ct)
    {
        var observer = new EchoClient();
        await using var client = new AcpV2Client(transport, observer);
        await client.InitializeAsync(new InitializeRequest
        {
            ProtocolVersion = new(2),
            Info = new Implementation { Name = "acp-echo-client-v2", Version = "1" }
        }, ct);
        var session = await client.Agent.SessionNewAsync(new NewSessionRequest { Cwd = Environment.CurrentDirectory }, ct);
        var ack = await client.Agent.SessionPromptAsync(new PromptRequest
        {
            SessionId = session.SessionId,
            Prompt = [EchoAgent.Text("Hello from .NET v2")]
        }, ct);
        Console.WriteLine($"messageId={ack.MessageId.Value}");
        Console.WriteLine($"stopReason={await observer.Idle.Task.WaitAsync(ct)}");
        await client.Agent.SessionCloseAsync(new CloseSessionRequest { SessionId = session.SessionId }, ct);
    }

    public ValueTask SessionUpdateAsync(UpdateSessionNotification parameters, CancellationToken ct)
    {
        var update = JsonSerializer.SerializeToElement(parameters.Update, V2AcpJsonContext.Default.SessionUpdate);
        if (update.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Array)
                foreach (var item in content.EnumerateArray())
                    Print(item);
            else
                Print(content);
        }

        if (update.TryGetProperty("state", out var state) && state.ValueEquals("idle")
            && update.TryGetProperty("stopReason", out var reason))
            Idle.TrySetResult(reason.GetString()!);
        return ValueTask.CompletedTask;
    }

    private static void Print(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("text", out var text))
            Console.WriteLine(text.GetString());
    }
}
