# CLAUDE.md

A library for the bots of other repositories: `../moviebot` and `../tks-scribe`. What looks unused here may be theirs.

- **The host passes Discord.Net's log to `VoiceDecryptHealth.Observe`.** A dead encrypted session shows in that log
  alone: without the call `IsBroken` is never true, nothing rejoins, and the bot stays in the channel and hears
  nobody. `AddDiscordVoice` does not ask for it.
- **A host pins `Discord.Net.Dave` from `packaging/discord-net-dave` beside `Discord.Net`.** Without the pin some
  people are never heard and the others are. Before moving `Discord.Net` here, see whether the release has the fix; if
  not, build the patch for it, and move the pin in the hosts and in `tools/voice-harness/chime`.
- **A command's reading is matched to its audio by length.** `RecognisingUtteranceSink` uses the reading it has only
  when the finished audio has as many bytes, which holds because `SpeakerListener.Completed` ends exactly where the
  ticket does. Padding or trimming it there makes the command be read again, with what the person said to the room
  after it. No unit test runs the two together.
- **`IVoiceTally.Echoed`, `VoiceChime.Working` and the `Spoken*` readers have no caller here.** They are what hosts
  use.
- **`DiscordVoiceOptions` is bound by property name in MovieBot,** so a renamed one falls back to its default there.
  tks-scribe sets it in code and relies on capture without a trigger.
- **`Chimes/listening.pcm` is what ships.** The mp3 beside it is its source, and no build step cuts it: a new
  recording is cut by hand as `VoiceChimes` says.
- **`SpokenIntent.cs` has a twin** in `src/Harness.Core/Voice`. A word added to one goes into the other.
- **No unit test covers `VoiceSessionService`.** A change to it is proven with `tools/voice-harness/chime`, whose
  README says what it disturbs.

```bash
VOICE_CHIMES_OUT=<folder> dotnet test tests/Discord.Voice.Tests --filter ChimeAudition   # writes the tones to listen to; without the variable it does nothing
```
