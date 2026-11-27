import { agent } from "@agentclientprotocol/sdk/experimental/v2";

const sessionId = "interop-session";

export function makeEchoAgent(text = "Official v2 SDK agent") {
  return agent()
    .onRequest("initialize", () => ({
      protocolVersion: 2,
      info: { name: "interop-v2-agent", version: "1" },
      capabilities: { session: {} },
    }))
    .onRequest("session/new", () => ({ sessionId }))
    .onRequest("session/close", () => ({}))
    .onRequest("session/prompt", async ({ params, client }) => {
      const messageId = "message-user";
      await client.notify("session/update", {
        sessionId: params.sessionId,
        update: { sessionUpdate: "user_message", messageId, content: params.prompt },
      });
      setImmediate(async () => {
        await client.notify("session/update", {
          sessionId: params.sessionId,
          update: { sessionUpdate: "state_update", state: "running" },
        });
        await client.notify("session/update", {
          sessionId: params.sessionId,
          update: {
            sessionUpdate: "agent_message",
            messageId: "message-agent",
            content: [{ type: "text", text }],
          },
        });
        await client.notify("session/update", {
          sessionId: params.sessionId,
          update: { sessionUpdate: "state_update", state: "idle", stopReason: "end_turn" },
        });
      });
      return { messageId };
    });
}
