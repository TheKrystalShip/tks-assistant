import { Chat, ChatGreeting, createAssistantClient } from "@thekrystalship/krystal-chat";

// The front that serves this page signs nobody in: every request from its own address is its one person's and opens its
// one agent, so the page holds no sign-in. The chat's client sends a bearer on every call; this one is never read.
const session = { fresh: async () => "local" };

const HOST = { id: "local", name: "the assistant", title: "the assistant" };

let client = null;
const clientFor = () => {
  client ??= createAssistantClient({ baseUrl: window.location.origin, session });
  return client;
};

// The address with `?talk` is a window opened in order to talk (`assistant.ps1 talk`).
const TALK = new URLSearchParams(window.location.search).has("talk");

/** The assistant on this computer: the chat, filling the page. */
export function App() {
  return (
    <Chat
      layout="page"
      framed
      assistantHost={HOST}
      clientFor={clientFor}
      authed
      assistantName="Assistant"
      talkOnOpen={TALK}
      slots={{ start: <ChatGreeting icon="bot" greeting="What can I do on this computer?" unavailable="The assistant is not running." /> }} />
  );
}
