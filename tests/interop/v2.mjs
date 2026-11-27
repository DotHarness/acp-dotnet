import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { Readable, Writable } from "node:stream";
import { fileURLToPath } from "node:url";
import { client, ndJsonStream } from "@agentclientprotocol/sdk/experimental/v2";
import { makeEchoAgent } from "./v2-peer.mjs";

const lineStream = (output, input) => ndJsonStream(Writable.toWeb(output), Readable.toWeb(input));
const [mode, sample] = process.argv.slice(2);
if (mode === "agent") {
  const peer = makeEchoAgent().connect(lineStream(process.stdout, process.stdin));
  await peer.closed;
} else if (mode === "verify" && sample) {
  const child = spawn("dotnet", [sample, "agent"], { stdio: ["pipe", "pipe", "inherit"], signal: AbortSignal.timeout(15000) });
  const exit = once(child, "exit");
  const updates = [];
  const idle = Promise.withResolvers();
  const peer = client()
    .onNotification("session/update", ({ params }) => {
      updates.push(params.update);
      if (params.update.state === "idle")
        idle.resolve(params.update);
    })
    .connect(lineStream(child.stdin, child.stdout));
  try {
    const init = await peer.agent.request("initialize", {
      protocolVersion: 2,
      info: { name: "interop-v2-client", version: "1" },
    });
    assert.equal(init.protocolVersion, 2);
    const opened = await peer.agent.request("session/new", { cwd: process.cwd() });
    const reply = await peer.agent.request("session/prompt", {
      sessionId: opened.sessionId,
      prompt: [{ type: "text", text: "Official v2 SDK client" }],
    });
    assert.equal(typeof reply.messageId, "string");
    assert.equal(reply.stopReason, undefined);
    assert.equal((await Promise.race([idle.promise, exit.then(() => { throw new Error("Agent exited before idle"); })])).stopReason, "end_turn");
    assert.ok(updates.some(update => update.sessionUpdate === "agent_message"
      && update.content.some(content => content.text === "Official v2 SDK client")));
  } finally {
    peer.close();
    child.stdin.end();
  }
  assert.deepEqual(await exit, [0, null]);
  console.log("Official v2 Client → .NET Agent passed");

  const dotnet = spawn("dotnet",
    [sample, "client", process.execPath, fileURLToPath(import.meta.url), "agent"],
    { stdio: ["ignore", "pipe", "inherit"], signal: AbortSignal.timeout(15000) });
  const dotnetExit = once(dotnet, "exit");
  let output = "";
  for await (const bytes of dotnet.stdout) output += bytes.toString("utf8");
  assert.deepEqual(await dotnetExit, [0, null]);
  assert.match(output, /Official v2 SDK agent/);
  assert.match(output, /messageId=message-user/);
  assert.match(output, /stopReason=end_turn/);
  console.log(".NET Client → official v2 Agent passed");
} else {
  console.error("Usage: node v2.mjs verify PATH_TO_ACP_ECHO_V2_DLL");
  process.exitCode = 2;
}
