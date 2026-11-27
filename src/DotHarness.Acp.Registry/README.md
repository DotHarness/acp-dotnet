# ACP Registry for .NET

Read an Agent Client Protocol Registry index or agent manifest without starting an agent, installing a package, or downloading an artifact.

```csharp
using DotHarness.Acp.Registry;

using var http = new HttpClient();
var index = await new RegistryClient(http).GetIndexAsync();
var listed = index.FindAgent("example-agent");
var stable = listed?.SelectRelease(RegistryReleaseChannel.Stable);
var binary = stable?.Distribution.FindBinary(RegistryPlatform.LinuxX64Musl);
```

Use an explicit platform. Binary selection is exact, so a missing musl target does not fall back to the non-musl Linux target. The `Npx` and `Uvx` properties describe separate distribution choices. Release selection never merges distributions from two releases. The preview choice prefers the newer listed version, with stable taking precedence over preview for the same X.Y.Z version. A prerelease-only entry has no stable selection.

`RegistryReader.ReadAgentAsync` validates a standalone agent manifest. `RegistryReader.ReadIndexAsync` defaults to the pinned schema, including its closed index root. The official live index includes supplemental root properties outside that schema, so `RegistryClient` defaults to `PublishedStable`, which retains those properties as opaque `Metadata`. To read an official preview index, select `PublishedPreview` explicitly. Its producer flattens prerelease versions into agent entries, as described in the pinned [Registry format](https://github.com/agentclientprotocol/registry/blob/bd59518f936381f421bab6c289ddecd3af6d9235/FORMAT.md#published-preview-entries).

Both published formats still validate the known agent and distribution structures. Unknown fields in open agent objects are retained as `Metadata`, not interpreted as executable options. Validation covers the description of an artifact, not its existence, integrity, upstream catalog submission rules, or suitability for execution. The caller owns the input stream and the injected HTTP client.

The original Registry schema files, revision, digests, attribution, and Apache-2.0 license are included under `upstream/registry/` in the package.
