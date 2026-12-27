// What a site's chat does with no sign-in: one message to the local front over the Agent Client Protocol, answered once its
// turn ends. The page and check.sh use the same module: a browser and Node both have fetch and WebSocket.
//   node ask.js <front> <conversation> <words>      prints { status, text }

/** @returns {Promise<{ status: number, text?: string, error?: string }>} */
export async function ask(front, conversation, words) {
  const opened = await fetch(front + "/acp", { method: "POST", headers: { "Content-Type": "application/json" }, body: "{}" });
  if (!opened.ok) return { status: opened.status };
  const { ticket } = await opened.json();
  const socket = new WebSocket(front.replace(/^http/, "ws") + "/acp?ticket=" + encodeURIComponent(ticket));
  try {
    return await new Promise((resolve, reject) => {
      const send = (id, method, params) => socket.send(JSON.stringify({ jsonrpc: "2.0", id, method, params }));
      let text = "";
      socket.onerror = () => reject(new Error("The connection could not be opened."));
      socket.onclose = () => reject(new Error("The connection ended before the answer did."));
      socket.onopen = () => {
        send(1, "initialize", { protocolVersion: 2, info: { name: "standalone-check", version: "1" }, capabilities: {} });
        send(2, "session/prompt", { sessionId: conversation, idempotencyKey: "m" + Date.now(), prompt: [{ type: "text", text: words }] });
      };
      socket.onmessage = ({ data }) => {
        const { error, params } = JSON.parse(data);
        if (error) { resolve({ status: error.data?.status ?? 502, error: error.message }); return; }
        const update = params?.update;
        if (update?.sessionUpdate === "agent_message_chunk") text += update.content.text ?? "";
        if (update?.sessionUpdate === "agent_message") text = "";
        if (update?.sessionUpdate === "state_update" && update.state === "idle") resolve(update.error ? { status: 502, error: update.error.message } : { status: 200, text });
      };
    });
  } finally {
    socket.onclose = null;
    socket.close();
  }
}

if (typeof process !== "undefined" && process.argv[1]?.endsWith("/ask.js")) console.log(JSON.stringify(await ask(...process.argv.slice(2))));
