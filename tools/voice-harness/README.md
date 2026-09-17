# voice-harness

Two measuring tools for `TheKrystalShip.Discord.Voice`. Neither is in the solution or packed; each
builds on its own with `dotnet build` in its directory, against the pipeline source in this repository.
They exist because a voice change is only verified by what a Discord receiver actually gets, and no
unit test reaches that.

## `chime/` — two bots in one channel

One process logs in twice:

- **DEVICE**, with kgsm-bot's token, runs the real pipeline (`AddDiscordVoice`) against a speech socket,
  with a completeness check that calls "pause it" whole, and records every command it dispatches.
- **PERSON**, with MovieBot's token, talks into the channel as an open microphone does — kokoro
  sentences with the gaps between them written as silence, so frames never stop — and records DEVICE's
  audio stream with arrival timestamps.

The scenarios: the trigger five seconds into fourteen of talk followed by "pause it" and more talk
(`mid-talk`), a trigger and a long request then nothing (`one-breath`), seventeen seconds of chat with
no trigger (`no-trigger`), the trigger alone then the request after a pause (`bare-then-request`), and
`mid-talk` with another speaker holding the recogniser (`busy`). Each reports when each tone arrived and
when each command was dispatched, relative to the end of the trigger; how many tones were cut off; and
the scans, busy scans and early completions it cost, beside DEVICE's log lines.

```bash
cd tools/voice-harness/chime && dotnet build
export DEVICE_TOKEN="$(grep -E '^Discord__Token=' /etc/kgsm-bot/kgsm-bot.env | cut -d= -f2- | tr -d '"')"
export PERSON_TOKEN="$(ssh hotbox "grep -E '^MOVIEBOT_TOKEN=' /etc/moviebot/moviebot.env | cut -d= -f2- | tr -d '\"'")"
dotnet bin/Debug/net10.0/VoiceChimeHarness.dll list                          # voice channels and who is in them
dotnet bin/Debug/net10.0/VoiceChimeHarness.dll run 1183502651950891128 3      # dev-talk, 3 rounds of every scenario
dotnet bin/Debug/net10.0/VoiceChimeHarness.dll run 1183502651950891128 3 busy # one scenario
```

- The channel must be empty; the harness refuses one with people in it. dev-talk is the usual choice.
- Synthesis always uses hotrod's `/run/kgsm-speech/speech.sock`. Recognition uses `SPEECH_SOCKET`,
  defaulting to the same socket. The daemon must answer scans; to measure against hotbox's card, start
  a second daemon there (below) and forward its socket.
- The tokens are the running bots' own. **Joining a voice channel with one moves that bot**: if the live
  MovieBot is listening in a channel people are watching in, running this pulls it out, and somebody has
  to `/voice join` it again. Check first, and ask.

Gotchas that each cost a run:

- **Discord.Net rebuilds every input stream after the DAVE handshake.** Key recorders by stream
  instance, not by user, or the replacement stream is never read.
- **A speaker writing zeros is still sending frames.** That is what an open microphone does, and it is
  why the scenarios write their pauses as zeros: the pipeline has to find quiet in the audio, not in
  a gap between frames.
- **The first frames of a talk spurt are lost in transit.** PERSON leads each sentence with 200 ms of
  silence; without it whisper hears "Pay Assistant".
- **Recognition speed changes what passes.** hotrod's card reads a command in a sixth of a second and
  hotbox's in a third, and a completion that works on one can fail on the other. Run both.

## `scan/` — whisper read cost for short windows

Times repeated reads of synthesised clips (3 s windows with the trigger at either end or absent, a
1.5 s clip, an 8 s clip) against two sockets: a live daemon, read only when idle so nobody using it
waits, and a second daemon started with a different `AudioContextFrames`. It also runs both at once to
show contention.

Starting a second MovieBot speech daemon on hotbox without touching the live one:

```bash
ssh hotbox 'mkdir -p /tmp/scan-speech && cat > /tmp/scan-speech/run.sh <<EOF
#!/bin/sh
cd /opt/moviebot/speech
export Speech__SocketPath=/tmp/scan-speech/speech.sock Speech__AudioContextFrames=\$1 Speech__IdleMinutes=0 __GL_SHADER_DISK_CACHE_PATH=/tmp/scan-speech/glcache DOTNET_EnableDiagnostics=0
exec /usr/bin/dotnet /opt/moviebot/speech/moviebot-speech.dll
EOF
chmod +x /tmp/scan-speech/run.sh; setsid nohup /tmp/scan-speech/run.sh 200 > /tmp/scan-speech/daemon.log 2>&1 < /dev/null &'
ssh -fN -L $PWD/live.sock:/run/moviebot-speech/speech.sock -L $PWD/scan.sock:/tmp/scan-speech/speech.sock hotbox
cd tools/voice-harness/scan && dotnet build && dotnet bin/Debug/net10.0/VoiceScanMeasure.dll $PWD/../live.sock $PWD/../scan.sock
```

Stop the second daemon by the PID whose environment names `scan-speech`, never with `pkill -f` on a
pattern: the shell running `pkill` matches its own pattern and dies, and a looser pattern would match
the live `moviebot-speech.dll`. The same holds for the ssh tunnel: find it by `/proc/<pid>/cmdline`.

## `whisper/` — scan-processor settings and the scan lane

Three commands:

- `clips <dir>` synthesises three-second windows through hotrod's kgsm-speech: the trigger starting
  at 300, 800, 1300 and 1800 ms after chat, plain chat, silence and hiss. The trigger's position is in
  each file name.
- `probe <dir> <model> <libwhisper.so> [config]` drives Whisper.net directly, with no daemon, under
  each scan-processor configuration. It reports read time, where whisper placed "Hey" against where
  it really is with every token's time, and the process's memory on the card after each processor is
  built. It runs on the machine whose card is being measured, so on hotbox it is copied over and run
  on the runtime there.
- `lane <dir> <socket>` puts the clips through a daemon's scan lane, then times command reads while
  two scanners run back to back. It shows the lane's report from the daemon's status.

```bash
cd tools/voice-harness/whisper && dotnet build
dotnet bin/Debug/net10.0/VoiceWhisperProbe.dll clips /tmp/clips
rsync -a bin/Debug/net10.0/ hotbox:/tmp/whisper-probe/app/ && rsync -a /tmp/clips/ hotbox:/tmp/whisper-probe/clips/
ssh hotbox 'cd /tmp/whisper-probe && __GL_SHADER_DISK_CACHE_PATH=/tmp/whisper-probe/glcache dotnet app/VoiceWhisperProbe.dll probe clips /opt/moviebot/whisper/models/ggml-small.en.bin /opt/moviebot/whisper/lib/libwhisper.so'
dotnet bin/Debug/net10.0/VoiceWhisperProbe.dll lane /tmp/clips /run/kgsm-speech/speech.sock
```

`lane` against the live daemon competes with whoever is using it for the length of the run. On hotbox,
point it at a second daemon (above) rather than the live one.
