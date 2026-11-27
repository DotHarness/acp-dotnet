import assert from "node:assert/strict";
import { once } from "node:events";
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { createServer } from "node:http";
import { AcpServer } from "@agentclientprotocol/sdk/experimental/server";
import { createNodeHttpHandler, createNodeWebSocketUpgradeHandler } from "@agentclientprotocol/sdk/experimental/node";
import { createHttpStream } from "@agentclientprotocol/sdk/experimental/http-client";
import { createWebSocketStream } from "@agentclientprotocol/sdk/experimental/ws-client";
import { client } from "@agentclientprotocol/sdk/experimental/v2";
import { WebSocketServer } from "ws";
import { makeEchoAgent } from "./v2-peer.mjs";

const [mode, endpoint] = process.argv.slice(2);

if (mode === "server") {
  const server = new AcpServer({ createAgent: () => makeEchoAgent("Reference remote client") });
  const listener = createServer(createNodeHttpHandler(server));
  const sockets = new WebSocketServer({ noServer: true });
  listener.on("upgrade", createNodeWebSocketUpgradeHandler(server, sockets));
  listener.listen(0, "127.0.0.1");
  await once(listener, "listening");
  console.log(`http://127.0.0.1:${listener.address().port}/acp`);
  process.stdin.resume();
  await once(process.stdin, "end");
  await server.close();
  listener.close();
  sockets.close();
} else if ((mode === "http" || mode === "ws") && endpoint) {
  const transport = mode === "http" ? createHttpStream(endpoint) : createWebSocketStream(endpoint);
  const idle = Promise.withResolvers();
  let echoed = false;
  const peer = client()
    .onNotification("session/update", ({ params }) => {
      if (params.update.sessionUpdate === "agent_message")
        echoed ||= params.update.content.some(content => content.text === "Reference remote client");
      if (params.update.state === "idle")
        idle.resolve(params.update);
    })
    .connect(transport);

  const timer = setTimeout(() => peer.close(new Error("Remote interop deadline expired")), 15000);
  try {
    const response = await peer.agent.request("initialize", {
      protocolVersion: 2, info: { name: "remote-interop", version: "1" },
    });
    assert.equal(response.protocolVersion, 2);
    const { sessionId } = await peer.agent.request("session/new", { cwd: process.cwd() });
    const acknowledgement = await peer.agent.request("session/prompt", {
      sessionId, prompt: [{ type: "text", text: "Reference remote client" }],
    });
    assert.equal(typeof acknowledgement.messageId, "string");
    assert.equal(acknowledgement.stopReason, undefined);
    const state = await Promise.race([idle.promise, peer.closed.then(() => { throw new Error("Closed before idle"); })]);
    assert.equal(state.stopReason, "end_turn");
    assert.ok(echoed);
    await peer.agent.request("session/close", { sessionId });
    console.log(`Official v2 ${mode} client passed`);
  } finally {
    clearTimeout(timer);
    peer.close();
  }
} else if (mode === "verify" && endpoint) {
  const fixture = fileURLToPath(import.meta.url);
  await withServer("dotnet", [endpoint, "remote-server"], async address => {
    for (const transport of ["http", "ws"]) {
      const output = await run(process.execPath, [fixture, transport, uri(address, transport)]);
      assert.match(output, /client passed/);
      console.log(`Official v2 ${transport} Client → .NET Agent passed`);
    }
  });
  await withServer(process.execPath, [fixture, "server"], async address => {
    for (const transport of ["http", "ws"]) {
      const output = await run("dotnet", [endpoint, "remote-client", uri(address, transport)]);
      assert.match(output, /Reference remote client/);
      assert.match(output, /stopReason=end_turn/);
      console.log(`.NET ${transport} Client → official v2 Agent passed`);
    }
  });
} else {
  console.error("Usage: node remote.mjs verify PATH_TO_ACP_ECHO_V2_DLL");
  process.exitCode = 2;
}

function uri(address, transport) {
  return transport === "http" ? address : address.replace(/^http:/, "ws:");
}

async function withServer(command, args, verify) {
  const process = spawn(command, args, {
    stdio: ["pipe", "pipe", "inherit"], signal: AbortSignal.timeout(45000),
  });
  const exit = once(process, "exit");
  const output = createInterface({ input: process.stdout, crlfDelay: Infinity });
  try {
    const [address] = await Promise.race([
      once(output, "line"), exit.then(() => { throw new Error("Server exited before announcing its address"); }),
    ]);
    assert.match(address, /^http:\/\/127\.0\.0\.1:\d+\/acp$/);
    await verify(address);
  } finally {
    process.stdin.end();
    output.close();
    assert.deepEqual(await exit, [0, null]);
  }
}

async function run(command, args) {
  const process = spawn(command, args, {
    stdio: ["ignore", "pipe", "inherit"], signal: AbortSignal.timeout(20000),
  });
  const exit = once(process, "exit");
  let output = "";
  for await (const bytes of process.stdout) output += bytes.toString("utf8");
  assert.deepEqual(await exit, [0, null]);
  return output;
}
