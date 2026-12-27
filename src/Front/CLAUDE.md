# CLAUDE.md

What fails here fails in a browser, behind nginx or as something that never arrives. A test over `HttpClient` passes.

- **A refusal of the harness reaches a person through `src/Shared/PersonRefusals.cs`.** A code that is not there
  becomes a 502 without the harness's sentence.
- **What a person may do goes to the harness in `AcpLinks.OpeningOf` alone,** for what is typed and what is spoken. A right left out
  of it is false there.
- **The front does not read what crosses `/acp`.** What a page may not see there is taken out by the harness, in
  `SurfaceTurn` and where an event of the person is told.
- **The front speaks the protocol itself in `HarnessClient`:** it follows each person, and answers an ask from a notification's button. Its
  connections say that they watch (`AcpOpening.Watches`), so that the harness does not take the front for the person.
- **A request header or a method a chat sends is listed in `Cors`,** or the browser refuses the call before it is
  made. The front's own page and `curl` are not held to it.
- **`deploy/front/nginx/tks-assistant-front.conf.in` has a say in two things.** A new websocket path needs a
  `location` of its own, as `= /acp` has, since `/` passes no upgrade on. An upload is also bounded by
  `client_max_body_size`. `setup.sh` installs that file and `deploy.sh` does not.
- **What a page holds open enters `PresenceBook`,** or the person is pushed what is on their screen.
- **What has no end of its own also ends with `IHostApplicationLifetime.ApplicationStopping`.** The server
  waits for open requests as it stops, so every deploy would wait for its timeout.
- **A notification carries `agent` in its `Data`, and `conversationId` when it is about a conversation.** Deleting
  finds notifications by these alone, so one without them outlives what it tells of.
- **`AcpLinks.Kept` is the harness's `HarnessOptions.LogRetention`,** set in two projects. With a longer one here, a
  page comes back to a link whose turn is gone.
