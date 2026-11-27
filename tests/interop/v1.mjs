import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { Readable, Writable } from "node:stream";
import { fileURLToPath } from "node:url";
import { agent, client, ndJsonStream } from "@agentclientprotocol/sdk";

const lineStream = (output, input) => ndJsonStream(Writable.toWeb(output), Readable.toWeb(input));
const [mode, sample] = process.argv.slice(2);

if (mode === "agent") {
  const peer = agent()
    .onRequest("initialize", () => ({
      protocolVersion: 1,
      agentInfo: { name: "interop-agent", version: "1" },
    }))
    .onRequest("session/new", () => ({ sessionId: "interop-session" }))
    .onRequest("session/prompt", async ({ params, client }) => {
      await client.notify("session/update", {
        sessionId: params.sessionId,
        update: { sessionUpdate: "agent_message_chunk", content: { type: "text", text: "Official SDK agent" } },
      });
      return { stopReason: "end_turn" };
    })
    .connect(lineStream(process.stdout, process.stdin));
  await peer.closed;
} else if (mode === "verify" && sample) {
  const child = spawn("dotnet", [sample, "agent"], { stdio: ["pipe", "pipe", "inherit"], signal: AbortSignal.timeout(15000) });
  const exit = once(child, "exit");
  const chunks = [];
  const peer = client()
    .onNotification("session/update", ({ params }) => { chunks.push(params.update); })
    .connect(lineStream(child.stdin, child.stdout));
  try {
    const init = await peer.agent.request("initialize", { protocolVersion: 1 });
    assert.equal(init.protocolVersion, 1);
    const { sessionId } = await peer.agent.request("session/new", { cwd: process.cwd(), mcpServers: [] });
    const reply = await peer.agent.request("session/prompt", {
      sessionId,
      prompt: [{ type: "text", text: "Official SDK client" }],
    });
    assert.equal(reply.stopReason, "end_turn");
    assert.ok(chunks.some(({ content }) => content?.text === "Official SDK client"));
  } finally {
    peer.close();
    child.stdin.end();
  }
  assert.deepEqual(await exit, [0, null]);
  console.log("Official v1 Client → .NET Agent passed");

  const dotnet = spawn("dotnet",
    [sample, "client", process.execPath, fileURLToPath(import.meta.url), "agent"],
    { stdio: ["ignore", "pipe", "inherit"], signal: AbortSignal.timeout(15000) });
  const dotnetExit = once(dotnet, "exit");
  let output = "";
  for await (const bytes of dotnet.stdout) output += bytes.toString("utf8");
  assert.deepEqual(await dotnetExit, [0, null]);
  assert.match(output, /Official SDK agent/);
  assert.match(output, /stopReason=end_turn/);
  console.log(".NET Client → official v1 Agent passed");
} else {
  console.error("Usage: node v1.mjs verify PATH_TO_ACP_ECHO_DLL");
  process.exitCode = 2;
}
