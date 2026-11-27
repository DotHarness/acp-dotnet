# ACP .NET SDK

![ACP .NET SDK by DotHarness](https://github.com/DotHarness/resources/raw/master/acp-dotnet/banner.png)

Build clients and agents for the [Agent Client Protocol](https://agentclientprotocol.com/) in .NET 10. The SDK provides strongly typed APIs based on the official ACP schemas.

| Package | Purpose |
|---|---|
| `DotHarness.Acp` | ACP v1 client and agent APIs over stdio or a custom transport |
| `DotHarness.Acp.Experimental` | ACP v1 experimental features and ACP v2 preview |
| `DotHarness.Acp.Registry` | Read the ACP Registry and find distributions for a platform |
| `DotHarness.Acp.Transports.Remote` | [Preview transports](src/DotHarness.Acp.Transports.Remote/README.md) for Streamable HTTP and WebSocket |

## Quick start

Run the v1 echo sample as both client and agent:

```bash
dotnet build samples/Acp.Echo -c Release
dotnet samples/Acp.Echo/bin/Release/net10.0/Acp.Echo.dll client dotnet samples/Acp.Echo/bin/Release/net10.0/Acp.Echo.dll agent
```

The sample echoes a message and prints `stopReason=end_turn`. No model account is required. See the [v2 sample](samples/Acp.Echo.V2) for preview features and remote connections.

## Development

See the [SDK specification](specs/acp-sdk.md) for protocol coverage and architecture. Run `pwsh -File scripts/verify.ps1` to verify the SDK locally.

## License

[Apache-2.0](LICENSE).
