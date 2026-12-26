#!/usr/bin/env node
// A chat in the terminal with any agent that speaks version 2 of the Agent Client Protocol, on the protocol's own library.
//
//   node tools/acp-check/chat.mjs -- <agent command> [arguments]
//
// What is typed is sent. While the agent asks, the number of an option answers it.
//   /list          the newest conversations                /open <number>   opens one, with its history
//   /new           begins a conversation                   /stop            stops the work
//   /quit          leaves; the agent goes on with its work
import { spawn } from "node:child_process";
import readline from "node:readline";
import { Readable, Writable } from "node:stream";

import * as acp from "@agentclientprotocol/sdk/experimental/v2";

const [command, ...args] = process.argv.slice(process.argv.indexOf("--") + 1);
if (!process.argv.includes("--") || !command) {
  console.error("usage: chat.mjs -- <agent command> [arguments]");
  process.exit(2);
}

const agent = spawn(command, args, { stdio: ["pipe", "pipe", "inherit"] });
agent.on("exit", (code) => process.exit(code ?? 1));

const { session } = acp.methods.agent;
const cwd = process.cwd();
const tools = new Map();
const asks = [];
let current;
let listed = [];
let speaking;

// One speaker at a time: words that go on are written on, and anything else begins a line.
function say(speaker, text) {
  process.stdout.write(speaker === speaking ? text : `\n${speaker}${text}`);
  speaking = speaker;
}
function line(text) {
  process.stdout.write(`\n${text}`);
  speaking = undefined;
}
const words = (content) => [content ?? []].flat().map((part) => part.text ?? `[${part.type}]`).join("");

function show({ sessionId, update }) {
  if (sessionId !== current) return;
  switch (update.sessionUpdate) {
    case "user_message": return line(`> ${words(update.content)}`);
    case "agent_message":
      return update.content?.length ? say("< ", words(update.content)) : line("(taken back, and written again)");
    case "agent_message_chunk": return say("< ", words(update.content));
    case "agent_thought":
    case "agent_thought_chunk": return say("(thinks) ", words(update.content));
    case "tool_call_update": {
      const tool = { ...tools.get(update.toolCallId), ...update };
      tools.set(update.toolCallId, tool);
      if (update.status) line(`[${tool.title}: ${update.status}]`);
      return;
    }
    case "state_update":
      return line(`-- ${update.state}${update.stopReason ? `, ${update.stopReason}` : ""}${update.error ? `: ${update.error.message}` : ""}`);
    case "session_info_update": return line(`-- "${update.title}"`);
    case "usage_update": return;
    default: return line(`-- ${update.sessionUpdate}`);
  }
}

// The ask waits for a typed number, or for the agent to withdraw it.
function ask({ params, signal }) {
  return new Promise((resolve) => {
    const waiting = { options: params.options, answer: (outcome) => {
      asks.splice(asks.indexOf(waiting), 1);
      resolve({ outcome });
    } };
    asks.push(waiting);
    line(`? ${params.title}\n${params.description ?? ""}\n${params.options.map((o, i) => `  ${i + 1}. ${o.name}`).join("\n")}`);
    signal.addEventListener("abort", () => {
      line("-- answered elsewhere, or no longer asked");
      waiting.answer({ outcome: "cancelled" });
    });
  });
}

async function run(client, typed) {
  const [word, rest] = typed.trim().split(/\s+/, 2);
  if (asks.length && asks[0].options[typed.trim() - 1]) {
    asks[0].answer({ outcome: "selected", optionId: asks[0].options[typed.trim() - 1].optionId });
  } else if (word === "/quit") {
    agent.stdin.end();
  } else if (word === "/new") {
    current = (await client.request(session.new, { cwd })).sessionId;
    line("-- a new conversation");
  } else if (word === "/list") {
    listed = (await client.request(session.list, { cwd })).sessions;
    line(listed.slice(0, 20).map((s, i) => `  ${i + 1}. ${s.title} (${new Date(s.updatedAt).toLocaleString()})`).join("\n"));
  } else if (word === "/open" && listed[rest - 1]) {
    current = listed[rest - 1].sessionId;
    await client.request(session.resume, { sessionId: current, cwd, replayFrom: { type: "start" } });
  } else if (word === "/stop") {
    await client.notify(session.cancel, { sessionId: current });
  } else if (word?.startsWith("/")) {
    line("-- /new, /list, /open <number>, /stop, /quit");
  } else if (word) {
    if (!current) await run(client, "/new");
    await client.request(session.prompt, { sessionId: current, prompt: [{ type: "text", text: typed }] });
  }
}

await acp
  .client({ name: "chat" })
  .onNotification(acp.methods.client.session.update, ({ params }) => show(params))
  .onRequest(acp.methods.client.session.requestPermission, ask)
  .connectWith(acp.ndJsonStream(Writable.toWeb(agent.stdin), Readable.toWeb(agent.stdout)), async (client) => {
    const { info } = await client.request(acp.methods.agent.initialize, {
      protocolVersion: 2, info: { name: "chat", version: "1.0.0" }, capabilities: {},
    });
    line(`-- ${info.title ?? info.name} ${info.version}`);
    for await (const typed of readline.createInterface({ input: process.stdin }))
      run(client, typed).catch((error) => line(`-- ${error.message}`));
    agent.stdin.end();
  });
