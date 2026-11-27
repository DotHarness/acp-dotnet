using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using DotHarness.Acp.Transports.Remote;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotHarness.Acp.Transports.Remote.Tests;

public sealed class RemoteTransportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExchangesSessionUpdatesAndReverseRequestsThenCloses(bool websocket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var observed = new ConcurrentQueue<ObservedRequest>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new AcpRemoteServer(async (identity, transport, stop) =>
        {
            Assert.Equal(websocket, identity.IsWebSocket);
            Assert.NotEmpty(identity.ConnectionId);
            var assigned = new TaskCompletionSource<AcpConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var peer = new AcpConnection(transport, new AgentHandler(assigned.Task));
            assigned.SetResult(peer);
            try
            {
                await peer.Completion.WaitAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            finally
            {
                ended.TrySetResult();
            }
        });
        await using var app = await OpenAsync(websocket ? HttpProtocols.Http1 : HttpProtocols.Http2, server.HandleAsync, ct,
            context =>
            {
                observed.Enqueue(new(
                    context.Request.Method,
                    context.Request.Protocol,
                    context.Request.Headers["Acp-Connection-Id"].ToString(),
                    context.Request.Headers["Acp-Session-Id"].ToString(),
                    context.Request.Cookies["affinity"]));
                if (!context.Request.Cookies.ContainsKey("affinity"))
                    context.Response.Cookies.Append("affinity", "test", new CookieOptions { Path = "/" });
            });
        var endpoint = new Uri(new Uri(app.Urls.Single()), "/acp");
        var cookieJar = new CookieContainer();
        if (websocket)
            cookieJar.Add(endpoint, new Cookie("affinity", "test", "/"));
        var updates = new ClientHandler();
        IAcpTransport transport = websocket
            ? await AcpWebSocketTransport.ConnectAsync(new UriBuilder(endpoint) { Scheme = "ws" }.Uri,
                cookies: cookieJar, ct: ct)
            : new AcpHttpTransport(endpoint, cookies: cookieJar);
        await using (var client = new AcpConnection(transport, updates, new AcpConnectionOptions { FenceV1PromptReplies = true }))
        {
            Assert.Equal(1, (await client.RequestAsync("initialize", Json("""{"protocolVersion":1}"""), ct))
                .GetProperty("protocolVersion").GetInt32());
            Assert.Equal("test", cookieJar.GetCookies(endpoint)["affinity"]?.Value);
            var identity = websocket ? ((AcpWebSocketTransport)transport).ConnectionId : ((AcpHttpTransport)transport).ConnectionId;
            Assert.False(string.IsNullOrEmpty(identity));
            var session = (await client.RequestAsync("session/new", Json("""{"cwd":"/","mcpServers":[]}"""), ct))
                .GetProperty("sessionId").GetString();
            Assert.Equal("session-1", session);
            var result = await client.RequestAsync("session/prompt",
                Json("""{"sessionId":"session-1","prompt":[{"type":"text","text":"héllo 🙂"}]}"""), ct);
            Assert.Equal("end_turn", result.GetProperty("stopReason").GetString());
            Assert.Equal("héllo 🙂", await updates.Update.Task.WaitAsync(ct));
            Assert.Equal("session-1", await updates.ReverseRequest.Task.WaitAsync(ct));
        }

        await ended.Task.WaitAsync(ct);
        if (websocket)
        {
            var upgrade = Assert.Single(observed);
            Assert.Equal("GET", upgrade.Method);
            Assert.Equal("test", upgrade.Cookie);
        }
        else
        {
            Assert.All(observed, request => Assert.Equal("HTTP/2", request.Protocol));
            Assert.All(observed.Where(request => request.Connection.Length != 0), request => Assert.Equal("test", request.Cookie));
            Assert.Contains(observed, request => request.Method == "GET" && request.Session == "session-1");
            Assert.Equal(2, observed.Count(request => request.Method == "POST" && request.Session == "session-1"));
            Assert.Contains(observed, request => request.Method == "DELETE" && request.Session.Length == 0);
        }
    }

    [Fact]
    public async Task RejectsHttpBatchWrongSessionAndWrongConnectionBinding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var agentCount = 0;
        await using var server = new AcpRemoteServer(async (_, transport, stop) =>
        {
            Interlocked.Increment(ref agentCount);
            var assigned = new TaskCompletionSource<AcpConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var peer = new AcpConnection(transport, new AgentHandler(assigned.Task));
            assigned.SetResult(peer);
            await peer.Completion.WaitAsync(stop);
        }, connectionBinding: context => context.Request.Headers["X-Caller"].ToString());
        await using var app = await OpenAsync(HttpProtocols.Http2, server.HandleAsync, ct);
        var endpoint = new Uri(new Uri(app.Urls.Single()), "/acp");
        using var http = new HttpClient();

        using (var batch = await SendAsync(HttpMethod.Post,
            """[{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}]""", "owner"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, batch.StatusCode);
            var payload = Json(await batch.Content.ReadAsStringAsync(ct));
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("id").ValueKind);
            Assert.Equal(-32600, payload.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(0, Volatile.Read(ref agentCount));
        }

        using var init = await SendAsync(HttpMethod.Post,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""", "owner");
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        var id = Assert.Single(init.Headers.GetValues("Acp-Connection-Id"));
        using (var forbidden = await SendAsync(HttpMethod.Get, null, "other", id))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using (var mismatch = await SendAsync(HttpMethod.Post,
            """{"jsonrpc":"2.0","id":2,"method":"session/prompt","params":{"sessionId":"one","prompt":[]}}""",
            "owner", id, "two"))
            Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

        using (var deleted = await SendAsync(HttpMethod.Delete, null, "owner", id))
            Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        using (var missing = await SendAsync(HttpMethod.Get, null, "owner", id))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string? body, string identity,
            string? connection = null, string? session = null)
        {
            using var request = new HttpRequestMessage(method, endpoint)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.Add("X-Caller", identity);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (connection is not null)
                request.Headers.Add("Acp-Connection-Id", connection);
            if (session is not null)
                request.Headers.Add("Acp-Session-Id", session);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    [Fact]
    public async Task LoadReplayUsesTheSessionStreamAndItsReplyUsesTheConnectionStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        const string initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""";
        const string handshake = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}""";
        const string load = """{"jsonrpc":"2.0","id":"load","method":"session/load","params":{"sessionId":"saved","cwd":"/","_meta":{"marker":"keep"}}}""";
        const string replay = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"saved","_meta":{"marker":"exact 🙂"}}}""";
        const string loaded = """{"jsonrpc":"2.0","id":"load","result":{}}""";
        await using var server = new AcpRemoteServer(async (_, transport, token) =>
        {
            var first = await transport.ReadMessageAsync(token);
            Assert.Equal(initialize, Encoding.UTF8.GetString(first!.Value.Span));
            await transport.WriteMessageAsync(Encoding.UTF8.GetBytes(handshake), token);
            var next = await transport.ReadMessageAsync(token);
            Assert.Equal(load, Encoding.UTF8.GetString(next!.Value.Span));
            await transport.WriteMessageAsync(Encoding.UTF8.GetBytes(replay), token);
            await transport.WriteMessageAsync(Encoding.UTF8.GetBytes(loaded), token);
            await transport.ReadMessageAsync(token);
        });
        await using var app = await OpenAsync(HttpProtocols.Http2, server.HandleAsync, ct);
        var endpoint = new Uri(new Uri(app.Urls.Single()), "/acp");
        using var client = new HttpClient();
        using var init = await SendAsync(HttpMethod.Post, initialize);
        Assert.Equal(handshake, await init.Content.ReadAsStringAsync(ct));
        var id = Assert.Single(init.Headers.GetValues("Acp-Connection-Id"));
        using var global = await SendAsync(HttpMethod.Get, connection: id);
        using var session = await SendAsync(HttpMethod.Get, connection: id, session: "saved");
        using var accepted = await SendAsync(HttpMethod.Post, load, id, "saved");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("data: " + loaded, await ReadEventAsync(global));
        Assert.Equal("data: " + replay, await ReadEventAsync(session));
        using var closed = await SendAsync(HttpMethod.Delete, connection: id);
        Assert.Equal(HttpStatusCode.Accepted, closed.StatusCode);

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string? frame = null,
            string? connection = null, string? session = null)
        {
            using var request = new HttpRequestMessage(method, endpoint)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (connection is not null)
                request.Headers.Add("Acp-Connection-Id", connection);
            if (session is not null)
                request.Headers.Add("Acp-Session-Id", session);
            if (frame is not null)
                request.Content = new StringContent(frame, Encoding.UTF8, "application/json");
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        async Task<string?> ReadEventAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct), leaveOpen: true);
            Assert.Equal(":", await reader.ReadLineAsync(ct));
            Assert.Equal("", await reader.ReadLineAsync(ct));
            return await reader.ReadLineAsync(ct);
        }
    }

    [Fact]
    public async Task WebSocketReassemblesFragmentedTextAndIgnoresBinary()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var frame = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"_test","params":{"message":"🙂"}}""");
        await using var app = await OpenAsync(HttpProtocols.Http1, async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync(new byte[] { 1, 2 }, WebSocketMessageType.Binary, true, ct);
            var split = Array.IndexOf(frame, (byte)0xf0) + 1;
            Assert.True(split > 0);
            await socket.SendAsync(frame.AsMemory(0, split), WebSocketMessageType.Text, false, ct);
            await socket.SendAsync(frame.AsMemory(split), WebSocketMessageType.Text, true, ct);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }, ct);
        var endpoint = new UriBuilder(new Uri(new Uri(app.Urls.Single()), "/acp")) { Scheme = "ws" }.Uri;
        await using var transport = await AcpWebSocketTransport.ConnectAsync(endpoint, ct: ct);
        Assert.Equal(frame, (await transport.ReadMessageAsync(ct))!.Value.ToArray());
        Assert.Null(await transport.ReadMessageAsync(ct));
    }

    private static async Task<WebApplication> OpenAsync(HttpProtocols protocols, RequestDelegate handler,
        CancellationToken ct, Action<HttpContext>? observe = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = protocols));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(context =>
        {
            observe?.Invoke(context);
            return handler(context);
        });
        await app.StartAsync(ct);
        return app;
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private sealed record ObservedRequest(string Method, string Protocol, string Connection, string Session, string? Cookie);

    private sealed class AgentHandler(Task<AcpConnection> endpoint) : IWireDispatcher
    {
        public async ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            if (method == "initialize")
                return Json("""{"protocolVersion":1}""");
            if (method == "session/new")
                return Json("""{"sessionId":"session-1"}""");
            if (method != "session/prompt")
                throw new UnknownAcpMethodException(method);

            var session = parameters.GetProperty("sessionId").GetString();
            Assert.Equal("session-1", session);
            var echo = parameters.GetProperty("prompt")[0].GetProperty("text").GetString();
            var peer = await endpoint.WaitAsync(ct);
            await peer.NotifyAsync("session/update", JsonSerializer.SerializeToElement(new { sessionId = session, text = echo }), ct);
            var approval = await peer.RequestAsync("session/request_permission", Json("""{"sessionId":"session-1"}"""), ct);
            Assert.Equal("selected", approval.GetProperty("outcome").GetString());
            return Json("""{"stopReason":"end_turn"}""");
        }

        public ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct) =>
            ValueTask.CompletedTask;
    }

    private sealed class ClientHandler : IWireDispatcher
    {
        internal TaskCompletionSource<string> Update { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> ReverseRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            Assert.Equal("session/request_permission", method);
            ReverseRequest.SetResult(parameters.GetProperty("sessionId").GetString()!);
            return ValueTask.FromResult(Json("""{"outcome":"selected"}"""));
        }

        public ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            Assert.Equal("session/update", method);
            Update.SetResult(parameters.GetProperty("text").GetString()!);
            return ValueTask.CompletedTask;
        }
    }
}
