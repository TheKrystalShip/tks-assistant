# Changelog

All notable changes to this repository are documented here. Each package carries its own version;
a heading names the package it belongs to.

## tks-assistant front 1.0.0-dev.4

- **`GET /health` asked from a product's site answers for that site's agent.** With no `?agent=`, the request's
  `Origin` names the agent whose configured origin it is, so a chat sees its own assistant as available while
  another product's agent is down. A request from no configured site still asks after every agent.

## TheKrystalShip.Harness 7.0.0-dev.3

- **A skill's `allowed-tools` reads as a space- or comma-separated list**, as the plugins' skills write it, when an
  agent's definition is read from its server.

## tks-assistant front 1.0.0-dev.3

- **The `assistant` application's action manifest** is served at `/.well-known/tks-actions.json`, with no sign-in.
  It declares `assistant:images`, the action a person's `assistant` token lists when they may draw. The front checks
  drawing against that same constant, so the provider's catalog and the check never disagree.

## TheKrystalShip.Harness 7.0.0-dev.2, TheKrystalShip.Harness.Native 4.0.0-dev.2, TheKrystalShip.Llm 11.0.0-dev.2, TheKrystalShip.Agent 9.0.0-dev.2, TheKrystalShip.Agent.Contracts 4.0.0-dev.2

- **One MCP connection per agent.** The harness opens a connection to an agent's server once, discovers once, and serves
  every call to the agent over it. Each request carries the product token of the call it belongs to, set for that call's
  asynchronous flow alone, so concurrent calls of different people never share a token, and a request made outside a call's
  scope is refused instead of sent. A definition read opens a connection of its own, so the capabilities it reads are the
  server's now. A question a tool puts ends its call (`QuestionEndsCallTransport`); the person's next message sends the
  call again with the server's sealed state and their answers.
- **Compaction runs under the agent's current profile** when `profileHash` is blank or absent, on `POST .../compact` and on
  the `compact` command, as a turn does.
- **A reader of a person's event stream may say it only watches** (`GET /people/{subject}/events?watch=1`,
  `HarnessRoutes.PersonEvents(subject, after, watch)`). A watching reader does not make the person followed.
- **A change decided is told apart from one unknown or another person's.** `POST .../confirmations/{handle}` answers
  `404 confirmation-unknown`, `409 confirmation-handled` or `403 confirmation-foreign` (`HarnessErrors`).
  `IConversationStore.FindChangeConversationAsync` names the conversation whose recorded call made a change, in any person's.
- **`GET /tools` and `GET /skills`** answer the current definition of the request's agent: a tool's name, description, class,
  `deferred` and parameters, hidden tools left out, and a skill's name and description (`ToolList`, `SkillList`).
- **Conversation sync and conversation homes are deleted.** `ISyncStore`, `SqliteSyncStore`, the sync records and entry
  hashes, `IConversationStore.GetHomeAsync`, `PlaceAsync` and `MoveAsync`, `HarnessOptions.Home`, `ConversationOptions.Home`,
  `NativeOpen.Home`, `ConversationInfo.Home`, `HarnessError.Home`, `HarnessErrors.ConversationElsewhere`,
  `ConversationChanges.Moved` and the turn record's `Writer` go. A conversation holding `moved` entries reads as before: they
  are bookkeeping, never rewritten. Entries of memory, profile and approval that share an instant are ordered by row id.
- **Other code the cut left unreached is deleted:** `AgentTurn.Gate`, `ToolGate`, `AgentTurn.Context`, `AgentEvent.ToolRefused`
  and `ToolFailedFrame.Refused`; `ProfilePerson`, `ToolProgressPost`, `HarnessCapabilities` and the attachment route
  helpers; `ProfileRegistry.Register`'s extra problems, `PermissionRules.Problems`, `PersonFieldCatalog.Syncs`,
  `MeasuredValues.ContextGiven`, `HistoryGiven` and `IsOpen`, `LatinFold`, `SkillTools.AllowedToolsOf`,
  `FabricatedFigureClaim.CorrectionIsPresentIn`, `MemoryTools`' capability names, `GrantBook.Holders`.

## tks-assistant-front 1.0.0-dev.2

- **The front's permanent reader of each person's event stream only watches.** It sends `watch=1`, so the harness does
  not count it as the person following their turns: a turn nobody follows meets the loop guard's hard stops and its
  reply is not read aloud. A surface's own `/events` read is a surface and counts.
- **A change decided answers as the wire contract says:** `404 confirmation-unknown` for a handle nobody holds,
  `409 confirmation-handled` for one already decided and `403 forbidden` for another person's, which stays standing.
- **`GET /tools` and `GET /skills`** relay the harness's catalog of the caller's agent.

## TheKrystalShip.Agent.Mcp 1.0.0-dev.2, TheKrystalShip.Agent.Mcp.Testing 1.0.0-dev.2

- **An ask's answer is bound to what the person saw.** The sealed request state records, for each answered ask, the
  SHA-256 of the ask's content (permission, patterns, always, title, summary and edits), and the input request it was
  sealed with. When a call runs again and `AskAsync` is given an ask of other content, because what the tool reads
  changed between the ask and the answer, the stored reply is not used: the person is asked again, shown the new content,
  and the answers after it are dropped. A question is not bound.
- **A required member typed to take null is present when sent as null.** An undo call carries every member of the
  arguments it was made from, so a member a record declares nullable and without a default arrives as `null`; the missing
  check reads it as given.
- **The conformance kit** answers the asks of its change case with `once`, so a reversible tool that asks before it changes
  is made and undone; sends every member of the undo tool's schema that takes null, and the arguments lacks, as `null`
  with the undo call; and runs a case for an ask whose content changes between rounds (`AskCase.ChangeWorld`), which is
  asked again and whose change is not made under the old answer. `AgentMcpHost` and `AgentMcpConformance` take the
  configuration section the product's session options bind from (`sessionsSection`, `SessionsSection`), `Sessions` by
  default.

