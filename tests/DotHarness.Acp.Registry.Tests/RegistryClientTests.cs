using System.Net;
using System.Text;
using Xunit;

namespace DotHarness.Acp.Registry.Tests;

public class RegistryClientTests
{
    [Fact]
    public async Task ReadsOnlyMetadataThroughTheInjectedClient()
    {
        var agentAddress = new Uri("https://example.test/agent.json");
        var index = """{"version":"1.0.0","extensions":[],"agents":[""" + RegistryReaderTests.Agent + "]}";
        using var handler = new RecordingHandler(request =>
        {
            var body = request.RequestUri == RegistryClient.DefaultIndexUri ? index
                : request.RequestUri == agentAddress ? RegistryReaderTests.Agent
                : throw new InvalidOperationException("The SDK tried to fetch a referenced artifact.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var client = new RegistryClient(http);

        var catalog = await client.GetIndexAsync();
        var agent = await client.GetAgentAsync(agentAddress);

        Assert.Equal("example-agent", Assert.Single(catalog.Agents).Id);
        Assert.Equal("example-agent", agent.Id);
        Assert.Equal(0, catalog.Metadata["extensions"].GetArrayLength());
        Assert.Equal([RegistryClient.DefaultIndexUri, agentAddress], handler.Addresses);
    }

    [Fact]
    public async Task LeavesTheInjectedClientUsableAfterAnHttpFailure()
    {
        using var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath == "/missing"
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RegistryReaderTests.Agent) });
        using var http = new HttpClient(handler);
        var client = new RegistryClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAgentAsync(new Uri("https://example.test/missing")));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        var agent = await client.GetAgentAsync(new Uri("https://example.test/agent.json"));
        Assert.Equal("example-agent", agent.Id);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Addresses { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Addresses.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
