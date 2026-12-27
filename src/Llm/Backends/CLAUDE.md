# CLAUDE.md

- **Every request to llama-server names the model and carries the key,** the hand-written ones too. The server is a
  router and refuses a request that names no model. A request with a body names it there, one without through
  `LlamaCppRoute.Of`, and each class sets the key on a client of its own. A miss fails no turn: a figure becomes
  unknown and what rests on it goes off (pictures, the window, the barred tokens). `LlamaCppRouterTests` plays the
  router: add a new route there.
- **A field the chat template reads goes into `LlamaCppTokenCounter.Config` too.** The counter builds its own
  `LlamaCppTemplateRequest` from chosen fields. One added to `LlamaCppChatRequest` alone is sent and not counted, and
  a warning after the call is all that says so.
- **A message's index in the request is not its payload's.** For Gemma, `LlamaCppRequestBuilder` joins a second system
  message, what is known of the person, into the first, so every later payload is one place down.
  `LlamaCppRequestBuilder.Joined` says by how many, and whatever pairs a payload with its message adds it. Test a
  change here with a second system message.
- **What is measured of the server is kept under `IBackendTopology.Epoch`,** and work that asks it goes through
  `IBackendPresence`: `EnterAsync` brings the model back, `TryEnter` and `Present` are for what can wait. A poll
  without it takes a lent card for a failure and the return for a restart: every count is thrown away and every family
  warmed again.
- **A picture's budget is one figure in four places:** `PictureTokens` in `src/Llm/Profiles/ModelFamilies.cs`,
  `image-max-tokens` in the presets, `-ub` in the model server's unit (llama.cpp aborts on a picture above it), and
  `LlamaCppImageInput.LargePng`, the blank picture whose cost is measured and which has to be larger than the budget.
  Raised in the profile alone, the server shrinks the picture again.
- **What crosses to the LiteRT-LM engine is parsed in tks-pocket** (`../tks-pocket/core/harness`), which ignores a key
  it does not know. A new field in `LiteRtLm/` is optional, its absence means what was done before it, and
  `docs/native-interface.md`, "The engine", says what it does. No test here sees an app that does not know the field.
- **llama-server renders no prompt that ends on a tool call:** `/apply-template` answers 400. The counter takes a call
  together with its first result.
