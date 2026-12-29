# CLAUDE.md

Another company's agent answers a turn in place of the language model (`OutsideAgent`, an `ITurnRunner`), over version 2 of the Agent Client
Protocol, on a host that sets `Harness:Outside:Vendor`. `src/Harness` alone references this project: an app that carries the harness starts no
other program.

- **A vendor is one file in `Vendors/` and a line in `OutsideServices.Vendors`.** Nothing else here names one. It may be added only when every
  tool of its own can be switched off, and that is looked at in what its program says it has, not in its documentation: the person's stop and what
  is off limits hold for the calls that come through the `Door`, and for no other.
- **`Router/` is no vendor:** OpenRouter has models and no agent, so `LlmAgent` asks it through an `ILlmClient` of its own, and what the harness asks of its model is answered by `RouterCatalogue` and `OnRequest`. A service that asks the model by itself gets nothing there on purpose: a free account has fifty requests a day.
- **A refusal of OpenRouter is read by whose it is.** With a `provider_name` it is of whoever runs the model, and another model may answer; without one it is about the account (`RouterException.Of`).
- **A call is told, guarded and recorded by the door's side** (`OutsideTurn.CallAsync`, through `CallRunner`). The vendor's own messages of a call are
  only counted: one that ended well and never came by the door ends the turn.
- **What the vendor's program writes for its session is a second copy of the conversation** on this computer. `ForgetAsync` has it deleted; a new
  way to delete a conversation has to call it.
- **What the harness asks of its model is answered by `NoLocalModel`.** A new service that asks the model something asks `IBackendPresence` first, or
  it waits for a server that is not there. One whose answer is about the model that answers (its window, whether it reads pictures) gets a
  `Replace` in `OutsideServices`: without it a vendor is told less than it can do, and nothing says so.
- **How a vendor stands is asked of it each time** (`OutsideStanding`, `GET /outside`), and is no memory of ours but for why the last turn failed. A vendor without one of those requests has that part left out.
- **What may be set of a vendor is what its session says** (`configOptions`), and is handed over as a session is opened, by the same ids. No option is named here but those of `IVendor.Idle`: what is about tools of its own does nothing, and is not shown.
- **What a vendor's model is offered is read in what its program sends,** for each new release before it is offered: put a server of one's own in the place of its maker's, let it record the tools and the instructions, and have it ask for a tool of the
  vendor's own, which has to come to nothing. Codex takes one in `model_providers` of its `config.toml`, Antigravity in `GOOGLE_GEMINI_BASE_URL` with any `GEMINI_API_KEY` and `"modelProvider": "gemini"` in its settings. OpenCode takes one in `providers` of its `opencode.json`. None needs an account.
- **`Vendors/codex-models.json` belongs to one release of Codex** and is written by `tools/codex-models/write.sh`. A model that is not in it cannot be picked, and with Codex's own catalogue its file editor is back.
- **`IVendor.Harmless` is no list of what is allowed,** but of what can do nothing. A tool in it runs without a word to the person and past the stop.
- **Version 1 and 2 of the protocol differ in when a turn is over,** and `OutsideAgent` and `OutsideTurn` ask `IVendor.Protocol` for that alone. In version 1 a message that comes while it works answers the one before, so the turn is over when none is unanswered.
- **A silent turn is looked after by `OutsideAgent.RestAsync`:** a vendor without a connection may say nothing at all, and `IVendor.Server` is what is tried then.
- **Messages of the protocol are read with the fields that are used, and an unknown kind is passed over** (`VendorMessages.cs`). Of a vendor's
  `error.data`, whose shape is its own, only what `VendorErrorData` names is read.
- **`tests/Harness.Outside.Tests` holds what every vendor has to pass,** with a scripted one that comes in by the real door. What a real one does is not in
  it: try a new vendor, or a new version of an adapter, on a real account with a picture, a stop in the middle of a call, a call of more than a
  minute, a restart in between and nobody signed in.
- **A turn that is `Ephemeral` is held in the conversation's own session** (`WayReview`), so the vendor's copy has it and ours has not. The session holds one turn at a time: whoever starts one stops what is asked in the background first.
