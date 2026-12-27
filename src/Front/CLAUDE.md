# CLAUDE.md

What fails here fails in a browser, behind nginx or as something that never arrives. A test over `HttpClient` passes.

- **An event of the harness needs a case in `HarnessFrameStream.Decode`,** or the front drops it and logs nothing. The
  site's event stream and the front's own `PersonWatcher` both read through it. The other places:
  `src/Agent.Contracts/CLAUDE.md`.
- **A refusal of the harness reaches a person through `src/Shared/PersonRefusals.cs`.** A code that is not there
  becomes a 502 without the harness's sentence.
- **What a person may do goes to the harness by two ways:** `AcpLinks.OpeningOf`, for what is typed, and
  `FrontRelay.VoiceOpenAsync`, for a voice session, where it is written over what the page sent. A right left out of
  the first is false there; left out of the second, a page can give it to itself.
- **The front does not read what crosses `/acp`.** What a page may not see there is taken out by the harness, in
  `SurfaceTurn`. `SurfaceStream.Project` filters `/events` alone.
- **A request header or a method a chat sends is listed in `Cors`,** or the browser refuses the call before it is
  made. The front's own page and `curl` are not held to it.
- **`deploy/front/nginx/tks-assistant-front.conf.in` has a say in two things.** A new websocket path needs a
  `location` of its own, as `= /acp` has, since `/` passes no upgrade on. An upload is also bounded by
  `client_max_body_size`. `setup.sh` installs that file and `deploy.sh` does not.
- **A stream a person reads enters `PresenceBook` while it is open,** or they are pushed what is on their screen. The
  front's own reader of a person's events passes `watch: true`, so that the harness does not take it for the person.
- **A stream without an end of its own also ends with `IHostApplicationLifetime.ApplicationStopping`.** The server
  waits for open requests as it stops, so every deploy would wait for its timeout.
- **A notification carries `agent` in its `Data`, and `conversationId` when it is about a conversation.** Deleting
  finds notifications by these alone, so one without them outlives what it tells of.
- **`AcpLinks.Kept` is the harness's `HarnessOptions.LogRetention`,** set in two projects. With a longer one here, a
  page comes back to a link whose turn is gone.
