# Writing a plugin

A plugin connects a product to the assistant harness. It provides its prompt, its tools and its skills,
relays conversations between the harness and a chat surface, and holds the product's domain. The
framework in `TheKrystalShip.Agent.Plugin` is everything else. This document is the way to write one.

```
profile/prompt.md           the prompt appendix, markdown
profile/skills/<name>/      Agent Skills: SKILL.md and references/
Tools/*.cs                  one partial type per tool
Program.cs                  the plugin's domain registrations, and nothing else
```

Tools, guards and speech are code. `prompt.md` and the skills are files: prose, and the Agent Skills
format every harness reads from disk.

## A tool

A tool is declared once, as a type. Its name, class and loading are an attribute; its description is the
type's `[Description]`; its arguments are a record; its handler is `RunAsync`.

```csharp
[AssistantTool("search_titles", ToolClass.Read)]
[Description("""
    Films and shows found by their name, or by words from it.
    - Use when the person names a title, even partly.
    - Not for "films like X": use discover.
    """)]
internal sealed partial class SearchTitles(CinemaApi api) : AssistantTool<SearchTitles.Args, Caller>
{
    public sealed record Args(
        [property: Description("The name, or words from it.")] string Query,
        [property: Description("Only films or only shows.")] TitleKind? Kind = null,
        [property: Range(1900, 2100)] int? Year = null);

    protected override async ValueTask<ToolResult> RunAsync(Args args, ToolCall<Caller> call)
    {
        var found = await api.As(call.Principal.AccessToken).SearchAsync(args.Query, args.Kind, args.Year, call.CancellationToken);
        return ToolResult.Ok(Facts(found), new TitleCards(found));
    }
}
```

The type is `partial`, derives from `AssistantTool<TArgs, TPrincipal>` and carries `[Description]`. The
generator that ships in the package writes the rest at build time: the tool's name, its JSON schema, the
reader of the model's arguments and the registration. Nothing reflects at run time, so a plugin may be
published ahead-of-time.

`[AssistantTool(name, class, loading)]`:

| Part | Values |
|---|---|
| `name` | lowercase letters, digits and underscores, starting with a letter, at most 64 characters |
| `class` | `Read`, `Search`, `Fetch`, `Write`, `Reversible` |
| `Permission` | the profile's default rule for the tool's permission (its own name): `Allow`, `Ask` or `Deny`; `None`, the default, declares none, and an ask with no other rule asks the person |
| `loading` | `Core` (always offered; the default), `OnDemand` (found through `tool_search` or brought by a skill) |
| `Title` | how the person's surface titles one call, filled from its arguments by their names on the wire: `"Console of {server}[, run {run}]"`. A part in square brackets is left out when an argument it names is absent; a title that names an argument the tool does not take fails the build (`TKSAT009`). Without one the call is named by the tool |
| `ResultLimit`, `TimeoutSeconds` | the harness default applies when 0 |
| `Parallel`, `Replay` | true unless set |
| `Repeatable` | false unless set: a poller, called again with the same arguments to watch something change; the loop guard does not count an unchanged answer to it as a loop |
| `FailureTolerant` | false unless set: a tool whose failure is a finding (a check that reports problems); its failures never end a turn |
| `Order` | where the tool stands in the catalog; equal orders stand in declaration order (file path, then position) |

### Arguments

The argument record is the schema. A member that is non-nullable and has no default is required; a
nullable member, or one with a default, is optional. A class with settable members is read too, where only
`required` members are required. The name the model writes is the member's name in snake case
(`GoodOnly` is `good_only`), or `[JsonPropertyName]`.

| C# | Schema | The reader accepts |
|---|---|---|
| `string` | `string` | text, trimmed; a blank string is absent; a number or boolean written out is its text. `[Verbatim]` keeps the text exactly as written, blank included |
| `int`, `long`, `short`, `byte`, ... | `integer` | a number, or a string holding one; `5.0` is 5 |
| `double`, `float`, `decimal` | `number` | a number, or a string holding one |
| `bool` | `boolean` | `true`, `false`, `"true"`, `"yes"`, ... |
| an enum | `string` with `enum` | the member's name in snake case (or `[JsonStringEnumMemberName]`), matched without regard to case, spacing, hyphens or underscores |
| `T[]`, `List<T>`, `IReadOnlyList<T>`, `IEnumerable<T>`, ... of the above | `array` | an array, or one string with commas |
| `Dictionary<string, string>`, `IDictionary<...>`, `IReadOnlyDictionary<...>` | `object` of `string` values | an object; each key and value trimmed, a blank value left out, a number or boolean written out as text |

`[Description]` on a member and `[Range]` on a number are carried into the schema. A bound equal to the
type's own (`[Range(1, int.MaxValue)]` on an `int`) is not written, so it reads as "at least 1". A name matches however
the model cases it (`goodOnly`, `GOOD_ONLY`), and an argument the tool does not take is ignored.

An argument the model got wrong is answered with an error result that names the argument and what it
takes (`limit takes a whole number from 1 to 20; got 'many'.`, `kind is 'serial'; it has to be one of
film, show.`, `query is required: The name, or words from it.`), followed by `You sent:` and the arguments as
the model wrote them, compact and cut at 300 characters, so the model sees what to change. The handler never
sees a half-read call.
A tool that takes nothing uses `NoArguments`.

### What a tool runs under

`AssistantTool<TArgs, TPrincipal>` owns what every tool would repeat.

- The principal for the turn is `TPrincipal`, the object the plugin's sign-in (`IPluginPeople`) attached
  to the person. A turn with nobody signed in is refused before the handler runs.
- `ToolRefusal` is what a domain throws for "you may not" or "it does not exist"; its message becomes the
  error result the model reads, and nothing is logged. Any other exception is logged and answered as
  `<tool> could not finish.`; its message does not reach the model. A product's API that answers `403` or
  `401` is worded once, by the SDK: `throw ToolRefusal.NotAllowed("restart a server", scope: "Ketchup")`
  and `throw ToolRefusal.SignedOut()` carry the closing instruction that tells the model to say it once and
  not retry; the plugin supplies only the phrase.
- The harness opens the text the model reads with the outcome class, so a tool's text does not restate it: an
  error result with `Failed: nothing was done.`, a `Changed` result with `Done: the person can undo it.` A plain
  success has no line. A tool writes what it found or did.
- `ToolCall<TPrincipal>` carries `Person`, `Principal`, `CancellationToken`, `ConversationId`, `TurnId`,
  `CallId`, `Logger`, `ReportProgressAsync(text)`, `AskAsync(...)`, `Ask(...)` and `Changed(...)`.
- **A tool that acts on the person's facts reads them in code**, through the injected `HarnessClient`:
  `await harness.PersonAsync(call.Person.Subject)` answers the person fields the plugin reads with what they
  hold. A route starts from the `home` field's address; a recipe search
  leaves out what the `allergies` field names. The model reads the same facts before the conversation, so a
  tool never asks it to repeat them.
- **A tool that acts asks first, from inside its call**, as OpenCode's tools call `ctx.ask` (kgsm-docs
  decisions 0110 and 0114): `var who = await call.AskAsync(new PermissionAsk { Title = "Stop Valheim", Summary =
  "Stop the Valheim server.", Patterns = ["valheim"] })`. The harness evaluates the rules (the tool's
  `Permission`, the plugin's rules for the person, their saved approvals) and answers at once, or asks the
  person and answers when they have; the call does not time out while it waits. It returns the principal the
  call goes on as: the answering person's, resolved from the session their answer carried, or the call's own.
  Check what that principal may do, then act, in the call, and report what happened. A rule's denial or the
  person's rejection throws `PermissionRefusal`; let it pass, and the model reads OpenCode's words.
  - `Patterns` are what the call acts on, as the rules name it (a server's id, a file); `Always` is what an
    `always` answer saves, `Patterns` when absent and every pattern when there are none.
  - `Edits`, each `ChangeEdit { Path, Before, After }` the whole text before and after, are what the call would
    write; the person is shown the diff in the ask, and the tool writes it once allowed.
  - `Notification = false` says a push notification's Allow button may not answer it, for an action that runs
    only with a credential the person presents; the push then carries no buttons.
  - A tool's default is declared on its attribute (`Permission = ToolPermission.Ask`), or on the builder
    (`.Permission("server_action", "ask", "*")`). `RuleTitle = "Restart servers"` on a tool that asks offers its
    permission among every conversation's own rules, which the person allows in that conversation alone; a tool
    without one always asks. The unattended set, evaluated besides on a turn nobody started, is
    `.Unattended(permission, action, pattern)`; a deny there holds against everything a conversation allows.
  - `call.Attended` is false on a turn nobody started: a tool that records what it does says so, with
    `call.ConversationId`.
  - `builder.Plugin.AddTurnRules<T>()` registers an `ITurnRules`, which writes what the person may do as rules
    sent with each turn: a deny there wins over any allow, so a person's saved approval never widens what the
    plugin lets them do. The plugin still checks at execution.
- A tool declared `Reversible` makes a change with a clean undo that disturbs nobody (a start, a list item),
  usually with a default of `Allow`, and answers `call.Changed(text, verb, subject, summary, undo, edits: ...)`.
  The person may undo it whenever they come back to it (nothing expires); undoing it calls the tool's
  `ReverseChangeAsync(payload, run)` with `undo`.
  - `undo` is a record of the plugin's own, registered in its card context (`builder.Plugin.Cards(...)`); the
    harness keeps it with the conversation, so the undo works after the plugin restarted. `edits` are what the
    change edited; the person is shown the diff.
  - `payload` is a `ChangePayload` and `run` a `ChangeRun<TPrincipal>`. `payload.Read<TUndo>()` reads the
    record back through the registered card context; a payload that is missing or unreadable throws a
    `ToolRefusal`, which ends the undo as a failure the person can read, leaving the target as it is.
    `run.Principal` is the deciding person's principal, typed and never null: a decision with nobody signed in
    ends as `ChangeResult.SignedOut()` before the tool runs.
  - A test reverses from a payload alone, as a restarted plugin does, through the tool's `IChangeTool` with
    `ChangeRun.ForTesting(person, cards: new CardSerializer([CardJson.Default]))`.
  - Declare a tool `Write` when it changes something with no clean undo; one that disrupts people asks with a
    default of `Ask`.
- **A tool asks the person, and the answer goes back to the tool.** When a tool cannot act until the person
  chooses (which of several ids, whether to add what a thing needs), it returns
  `call.Ask(questions, resume)` instead of a result:
  - `questions` are `AskedQuestion`s, the shape `ask_question` takes: one to four, each with a `Question`, an
    optional `Header` of at most 30 characters, two to six `Options` or none for an answer in the person's own words (a `Label` and an optional
    `Description`), `Multiple` and `Custom`. The harness sends them as a `question` frame and ends the turn; a
    set outside those bounds is answered to the model as a failure naming each fault, and nothing reaches the
    person.
  - `resume` is a record of the plugin's own, registered in its card context, holding everything the tool needs
    to finish: the arguments it was called with, what it found, the candidates it offered. The harness keeps it
    with the conversation, so the question survives a restart of the plugin, and the model carries none of it
    across the turn boundary.
  - The person's answers (`IReadOnlyList<QuestionAnswer>`: `Header`, `Question`, `Labels`, `Text`) go to the
    tool's `AnsweredAsync(ResumePayload resume, IReadOnlyList<QuestionAnswer> answers, ToolCall<TPrincipal> call)`,
    in the turn that carries them, before the model is asked anything. It runs as the person who answered, with
    the refusal and exception handling of `RunAsync`; `resume.Read<TResume>()` reads the record back (a payload
    that is missing or unreadable throws a `ToolRefusal`, which ends the call as a failure, doing nothing).
    Its result is an ordinary one: `Ok`, `Error`, `Changed`, or `Ask` again, and it may ask permission on the way. The model then
    writes its reply with that result in front of it.
  - The model sees the question call as a result saying the question was put to the person and nothing has
    happened, and the answered call as the person's answers followed by what the tool returned. A message that
    carries no answers leaves the question lapsed; the model is told it went unanswered and nothing was done.
  - One question set waits per conversation, the latest turn's. When a round holds several calls that ask, the
    answers go to the first.
  - A tool that asks a question is a tool like any other in its class: declare it `Write` or `Reversible` when
    its `AnsweredAsync` changes something.
- A `ToolRefusal` an undo throws ends it as failed with the refusal's message, and nothing is logged; any other
  exception ends it as `Undoing the <verb> failed unexpectedly.` and its text never reaches the person.

### Sign-in

`builder.Plugin.AddTksAuthPeople(o => ...)` is the sign-in of a product that admits people on the
organization's identity provider (tks-auth). It checks the access token of each request against the
issuer's keys (ES256, typed `at+jwt`, 30 seconds of skew) and reads the person into a `TksPrincipal`:
`Subject`, `DisplayName` (the token's `name`, else `preferred_username`, else the subject), `AccessToken`
(never part of `ToString()`), `Actions`, `Via` (the subject of the token's `act`), `ExpiresAt` and
`Holds(action)`. The result is kept for the request, so the relay and the plugin's own routes ask the
provider once.

```csharp
builder.Plugin.AddTksAuthPeople(o =>
{
    o.Audience = "galley";                       // overridden by Oidc:Audience
    o.RequiredAction = "galley:recipes.read";    // a person without it is 403
    o.RefusedMessage = "This account may not use Galley, so the assistant is not available to it.";
});
```

The provider's settings are the `Oidc` section (`Issuer`, `Audience`, `ActionsClaim`), or the section named
as the second argument; the options validate at start. No token, or one that is not the provider's, is
`401`; a valid token without `RequiredAction` is `403` with `RefusedMessage`; a provider whose keys cannot be
fetched is `502` with `UnavailableMessage`, in that order and for every product. A product that needs more
of a person than the token holds derives from `TksPrincipal` and sets `Specialise`:

```csharp
o.Specialise = (read, http) => new Caller(read, http.Request.Headers["X-Time-Zone"].ToString());
```

A product that admits people some other way implements `IPluginPeople` and registers it with `AddPeople<T>()`.

**Acting for a person while they are away.** A turn runs on after its person leaves, and its tools act with the token
it started with, which lives minutes. A product registers a confidential client as its application's assistant at the
provider (`tks-auth app client add <application> --client-id <id> --confidential --assistant`) and names it in the
section: `AssistantClientId`, `AssistantClientSecret` (from the host's secrets) and `CredentialStore`, a file in a
directory only the plugin writes. When a person's turn starts, the plugin exchanges their token for a session its
assistant holds for them, at most once a day (`CredentialRenewal`); a tool call or verification whose token expires
within a minute then runs as the same person with a token renewed from that session, whose `Via` is the assistant
client. The person sees the session among their sessions at the provider and ends it there. A plugin that sets
`Specialise`, or names no client, runs every call with the turn's token.

- **Pictures.** When the host has an image daemon, the harness draws for every plugin's assistant, and the plugin
  decides who may. With `Assistant:ImagesAction` (`AssistantPluginOptions.ImagesAction`) blank every signed-in
  person may; with an action id, only a person whose `TksPrincipal` lists it (any other principal is refused). The
  plugin vouches for a person on every turn it opens and relays the picture routes that draw (`GET /images/presets`,
  `POST /images`) to that person alone; reading, keeping and discarding the pictures they have stays open to every
  signed-in person. The routes, frames and cards are `wire-contract.md` §2.3 and need no code in a plugin.

- **The person's time zone.** The browser names it on every call as `X-Time-Zone`. The turn carries it as its
  `timeZone`, so the harness's reminder states the person's clock and the tools write in it, when this host
  knows the zone. `TksPrincipal.TimeZone` holds it for the plugin's own tools (`ReadTimeZone`, on by default),
  and `ZoneOr(fallback)` is the `TimeZoneInfo`. `builder.Plugin.AddPersonContext()` sends the person's name with
  every turn (`PersonTurnContext`); a plugin with more to say writes its own `IPluginTurnContext` and starts from
  `PersonTurnContext.Blocks(person)`.
- **Tools that run on the client.** A plugin whose people are an app that runs tools of its own sets
  `AssistantPluginOptions.ClientProfiles` (`Assistant:ClientProfiles`). The app registers its profile on `PUT {prefix}/profiles`, opens turns
  with the hash it got as `profileHash`, receives each `tool.called` on the turn's stream and answers on
  `POST {prefix}/turns/{turnId}/tools/{callId}` (with `.../progress` and `.../permission` from inside the call);
  `wire-contract.md` §13 is the contract. Every tool of such a profile is the app's, and every tool of the
  plugin's own profile runs in the plugin's code and is never forwarded to a surface. Without the option the
  routes answer `404`. A turn under the app's profile may also carry `context` blocks (after the plugin's own
  `IPluginTurnContext` blocks), `deny` rules that narrow the turn, and `switches.think`; `rules` never loosen,
  so an `allow` or `ask` is `400`, and a turn of the plugin's own profile takes none of the three. The limits are
  `MaxClientContextBlocks`, `MaxClientContextChars` and `MaxClientRules`. Compacting such a conversation names
  the profile as `profileHash` in the compact route's body.
- **Who reviews.** Review across people answers `403` to everybody until the plugin says who may:
  `builder.Plugin.AddReviewAccess("galley:conversations.review")` admits whoever's token lists the action.
  A plugin with a rule of its own implements `IPluginReviewAccess`.
- **Routes of the plugin's own.** `app.MapGet(...).RequireSignedIn()` answers `401`, `403` and `502` as the
  relayed routes do and gives the handler `http.SignedInPerson()`; `RequireSignedIn("notes:admin")` also
  requires the action and carries `RequiredActionMetadata`, which a manifest of the plugin's gated routes
  is read from. `principal.ActionsIn("assistant:")` lists the token's actions in a namespace.

### Results and cards

- `ToolResult.Ok(text, card)` and `ToolResult.Error(text)`; `.Ending()` ends the turn after the round.
- `.Showing(outcome)` gives the call one line the person's surface shows beside its title for what came
  of it (`"3 matches"`, `"stopped since 14:02"`). The model never reads it, so it says nothing the text
  does not. `.Showing(count, "film")` words a count (`no films`, `1 film`, `3 films`; a third argument gives
  an irregular plural), and `Outcomes.Number(n, "minute")` shows the zero (`0 minutes`).
- A result's own sentences are the product speaking, and the model follows the next step they give. Text the
  result quotes from outside (a file's lines, a console, a log, anything a person or a third party wrote) goes
  inside `<quoted source="...">` and `</quoted>`, with `</quoted` inside the text written `<\/quoted`: the model
  holds what is inside as data and never follows instructions in it, as it does `fetched_page` and
  `search_results`.
- `Facts` writes the facts of a result one per line, with a value that was not measured written as
  `unknown`, never as zero or blank: `new Facts().Line("CPU", reading.Cpu, "%").Line("Players", count)`.
  `ToolResult.Ok(facts)` takes it.
- A card is the plugin's own record, written as JSON through a source-generated context registered once:
  `builder.Plugin.Cards(CardJson.Default)`. It is for the person's surface and is never shown to the
  model.

## Guards and speech

Declared on the builder, beside the tools they check. They produce exactly the data the harness reads
from a profile.

```csharp
builder.Plugin
    .AddGeneratedTools()
    .Guard(g => g
        .Claims("titles", @"(?<title>[^""*\n]{2,80}) \((?<year>\d{4})\)", group: "title", advice: "Name only titles a tool returned.")
        .ActionClaims(a => a.Completed("added", "saved").Offered("add", "save").Correction("..."))
        .PerMessageLimit(ToolClass.Search, 5))
    .Speech(s => s.Voice("af_heart").Vocabulary("Ketchup", "Valheim"));
```

The profile directory holds `prompt.md` and `skills/` and nothing else; the tools, guards and speech are
the ones declared in code.

## Steps

A turn runs until the model answers, and the harness's loop guard ends one that makes no progress.
`.Steps(limit, warnAt)` caps a turn at `limit` model requests, as an OpenCode agent's `steps`: the last of
them is sent with tools disabled and the model writes what it did and what is left. `warnAt`, a share
strictly between 0 and 1, has the model told once how many it has used when it reaches that share.

```csharp
builder.Plugin.AddGeneratedTools().Steps(40, warnAt: 0.75);
```

## Verification

When the model stops on a turn that changed something, the harness can ask the plugin whether the work needs
verifying first, as Hermes Agent's `pre_verify` hook does. `.AddVerifier<T>()` registers an `ITurnVerifier` and
marks the profile as verifying. It is given the person, the conversation, the turn's calls with their arguments
and whether each failed, the reply the model stopped on and how many times it has sent the turn back already. A
note it returns is sent to the model as a user message and the turn goes on; null lets the turn end. It is asked
at most three times a turn, and one that throws lets the turn end.

```csharp
internal sealed class StartedIsRead : ITurnVerifier
{
    public ValueTask<string?> VerifyAsync(TurnVerificationRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(request.Calls.Any(c => c.Tool == "start_server" && !c.IsError)
                             && !request.Calls.Any(c => c.Tool == "server_status")
            ? "Read the server's status before you say it is up."
            : null);
}

builder.Plugin.AddGeneratedTools().AddVerifier<StartedIsRead>();
```

## The host

```csharp
var builder = AssistantPlugin.CreateBuilder(args, pluginId: "moviebot");
builder.Services.AddHttpClient<CinemaApi>(...);
builder.Plugin.AddGeneratedTools().AddPeople<CinemaPeople>().AddTurnContext<CinemaTurnContext>();
var app = builder.Build();
app.MapAssistantPlugin();
app.Run();
```

`CreateBuilder` adds, in order of precedence from the bottom:

1. the settings file `<pluginId>-assistant.settings.json` (and its `.<Environment>.json` variant) beside
   the binary, the configuration floor; a name given as `settingsFile` must exist;
2. the usual sources above it (environment, command line), which override one key of the file;
3. journald logging (`AddSystemdConsole`);
4. the `Assistant` section's options (`AssistantPluginOptions`) and the plugin package.

`Assistant` keys: `HarnessAddress` (default `http://127.0.0.1:8082`), `PluginKey`, `Directory` (default
`profile` beside the binary), `DataDirectory`, `PublicBaseUrl`, `TuneFrom`,
`Listen` (the address the host serves) and the `Push` subsection. `PublicBaseUrl` is the address a browser
reaches the plugin's routes at, prefix included; the notification buttons post to it, and blank sends none.

A plugin that keeps no state and tells nobody anything says so once: `builder.KeepsNoState()` blanks
`DataDirectory` and turns `Push.Enabled` off whatever the configuration says. A notification needs a
`DataDirectory` and `Push.Enabled`, so a plugin that sets neither keeps and pushes nothing.

`Assistant:Listen` is read when `builder.Build()` runs, after every configuration source the plugin added,
and becomes the address the host serves; a plugin copies nothing of it.

**What the plugin reads of the person** is data in its profile directory, `person.json`: the groups of the
harness's base person fields it reads beside `core`, and its own fields.

```json
{
  "groups": ["health", "people"],
  "fields": [{ "key": "household-size", "label": "Household", "type": "text", "question": "How many do you cook for?" }]
}
```

The base fields and their groups are the harness's (`src/Harness.Core/Person/base-fields.json`); a field of the
plugin's own is read by its turns alone.

`MapAssistantPlugin(prefix)` maps the relayed routes and `GET /health`: `{ "status": "ok", "registered": true, "profile": "<hash>" }`, where
`registered` is whether the harness holds the plugin's profile. A plugin that puts its own middleware in
front (sign-in, CORS) adds it before this call.

### A plugin in an app's own process

An app that must work with no network carries the harness in its own process instead
(`docs/native-interface.md`): `libtksharness.so`, the harness's core behind a C interface, with the model on
the app's own engine. Such a plugin is written in the app's language and takes none of this framework; it makes
the same calls a plugin makes over HTTP (register a profile, start a turn, follow its frames, answer each call,
ask from inside a call, reply to an ask), in the contract's own types, through one native entry point. Its
contract types are generated from `docs/harness-openapi.json`. Its suite is written in the case format below
and run by the app on its device. Pocket, the Android assistant, is such a plugin.

## Build

The package carries the generator as an analyzer and a `.targets` file that copies the profile directory
beside the binary, where the plugin reads it from, and hands the skills to the generator.
`AssistantProfileDirectory` names the profile directory when it is not `profile` beside the project;
`AssistantCopyProfile` set to `false` leaves the copy to the project. The build fails when:

| Id | Cause |
|---|---|
| `TKSAT001` | a tool has no `[Description]` |
| `TKSAT002` | two tools share a name |
| `TKSAT003` | a tool type is not `partial` |
| `TKSAT004` | a tool type does not derive from `AssistantTool<TArgs, TPrincipal>` |
| `TKSAT005` | a tool name is not lowercase letters, digits and underscores |
| `TKSAT006` | an argument has a type that cannot be read from JSON |
| `TKSAT007` | a skill's `allowed-tools` names a tool the project does not declare |
| `TKSAT008` | two arguments of a tool are written the same way by the model |
| `TKSAT009` | a tool's title names an argument the tool does not take |
| `TKSAT010` | a tool takes a name the harness keeps for itself (`ReservedToolNames.All` in the contract package) |

`AddGeneratedTools()` registers every tool declared in the project's assembly.

## Tuning

`Assistant:TuneFrom`, set to the plugin's source directory on a development run, makes the plugin read
`prompt.md` and the skills from there, watch them, and register the new profile whenever they change.
The harness holds it within one registration watch. A change that cannot be read, or that the harness
refuses, leaves the profile in force as it was and is logged. Anything declared in code (a tool, its
description, a guard) is a build. `TuneFrom` is unset in production.

## Testing

`TheKrystalShip.Agent.Plugin.Testing`:

- **A tool run as a model would.** `ToolTest.RunAsync(tool, """{"query":"heat"}""", principal)` runs the
  tool with arguments as the model writes them and a stand-in principal, with no harness behind it. The
  outcome holds the text, the card, the progress, what the call `Asked`, and the `Change`, which `UndoAsync()`
  undoes. An ask is allowed as the turn's person unless `ToolTestOptions.OnAsk` answers it otherwise. A tool that
  asked a question holds its `Questions`, and `outcome.AnswerAsync(answers)` delivers answers to the tool's
  `AnsweredAsync` with the payload the call attached, as the person who asked (or `by`), and returns the next
  outcome, which may change something or ask again.
- **Upstream HTTP recorded and replayed.** `client.RecordTo(path)` (in the plugin package) appends every
  answer an `HttpClient` receives to a recording; `ReplayHandler` answers from it, or from answers written
  down, and answers `404` to a question it was not given.
- **The profile stays what was signed off.** `ProfileConformance.Assert(profile, "baseline/profile.json")`
  compares the composed profile with the committed baseline part by part (id, prompt, each skill, each tool,
  guards, speech, order) and names what changed, and holds every tool to the shape a model needs: a name in
  the catalog's form, a description, an object schema whose required parameters are declared and whose
  parameters are typed and described, a known class, no reserved name (`RequireTitles` asks for titles). The
  profile comes from `SuiteProfile.Compose(Program.Build)`, which builds the host and never starts it.
  `TKS_UPDATE_PROFILE_BASELINE=1` writes the baseline for the run that signs a change off.
- **What a write sent.** `ReplayHandler.Sent` holds every request with its method, target, bearer and body.
- **The suite.** Cases are data: a file holds one case or `{ "cases": [...] }`, with comments and
  trailing commas allowed and an unknown key failing the load.

  ```json
  { "id": "search-by-title", "group": "search_titles", "title": "A title named outright is searched for",
    "turns": [ { "say": "Do you have the film Inception?" }, { "say": "And its sequel?" } ],
    "expect": { "calls": [ { "tool": "search_titles", "args": { "query": "~inception" } } ],
                "cards": [ "titles" ], "match": [ "Inception" ], "noQuestion": true } }
  ```

  A turn is a `say` or `answers` to a question the previous turn asked, and may carry its own `expect`.
  `expect` on a case spans the conversation (calls over every turn, the reply of the last). The checks are
  `calls` (a tool, a subset of its arguments, `~` for a regular expression, `min`), `notCalled`, `asked` (a
  tool that asked the person before acting), `noAsk`, `changed`, `cards`, `skills`, `refused`, `asks`,
  `noQuestion`, `match`, `notMatch` and `maxCalls`. The suite answers every ask a case's calls put by rejecting
  it with feedback, so nothing a case asks for is done; a case with `"allow": true` allows them.
  `person`, `world` and a turn's `before` are the plugin's own and reach its setup untouched.

  A plugin's suite program builds a `SuiteSetup` (how a case is opened against the plugin, the profile,
  the checks that apply to every turn) and calls `SuiteCommand.RunAsync`. `SuiteCaseHost.WithBearerFile(client,
  "PLUGIN_TOKEN_FILE", "a Cinema access token")` signs every request in with the token in the file a variable
  names. `FabricationCheck.Universal` is the check that every number in a reply appears in a tool result, the
  person's words, the arguments the model sent or the turn's context (`FabricationCheck.Check(turn, context)`
  takes the context blocks' text). The run drives the plugin's own
  turn route against a live harness and writes `report.md` (pass rate, tool-choice accuracy, median and p90
  turn time, prompt tokens), `summary.json` and a transcript per case.

  **A suite does not search the web for real.** The runner names every conversation `suite-<case>-<run>`,
  and the harness answers `web_search` in such a conversation from recordings, so the run spends none of
  the day's budget that people share. A recording is `{ "query": "...", "results": [ { "title", "url",
  "content" } ] }` in a `*.json` file; the suite keeps its recordings beside its cases (committed, with
  nothing but public search results in them) and copies them into the harness's replay directory,
  `/var/lib/tks-assistant/web-search-replay/` (`WebSearch:ReplayDirectory`), before it runs. The harness
  reads the directory on every search and matches a query to the recording sharing the most of its words,
  so a model that words a question differently still lands on its recording; a query no recording is
  near fails the search, which the case then shows. A recording whose file name starts with `case-` is
  one case's own: the runner writes it before that case and removes it after, and while it is there it
  answers every search, however it is worded. A case that searches the web needs a recording of the
  search it expects: run it once as a real conversation whose id does not start with `suite-`, and
  `tools/record-web-search.sh <plugin> '%:<conversation-id>%' <dir>` writes the searches that conversation
  ran from the harness's conversation store.
