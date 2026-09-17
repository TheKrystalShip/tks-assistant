# voice-harness

Two measuring tools for `TheKrystalShip.Discord.Voice`. Neither is in the solution or packed; each
builds on its own with `dotnet build` in its directory, against the pipeline source in this repository.
They exist because a voice change is only verified by what a Discord receiver actually gets, and no
unit test reaches that.

## `chime/` — two bots in one channel

One process logs in twice:

- **DEVICE**, with kgsm-bot's token, runs the real pipeline (`AddDiscordVoice`) against a speech socket
  and records every command it would dispatch.
- **PERSON**, with MovieBot's token, speaks kokoro-synthesised sentences into the channel and records
  DEVICE's audio stream with arrival timestamps.

Each trial reports when the listening tone arrived relative to the end of the spoken trigger, how many
of its audible frames arrived, and whether the session logged cutting a tone off, beside DEVICE's own
log lines.

```bash
cd tools/voice-harness/chime && dotnet build
export DEVICE_TOKEN="$(grep -E '^Discord__Token=' /etc/kgsm-bot/kgsm-bot.env | cut -d= -f2- | tr -d '"')"
export PERSON_TOKEN="$(ssh hotbox "grep -E '^MOVIEBOT_TOKEN=' /etc/moviebot/moviebot.env | cut -d= -f2- | tr -d '\"'")"
dotnet bin/Debug/net10.0/VoiceChimeHarness.dll list                     # voice channels and who is in them
dotnet bin/Debug/net10.0/VoiceChimeHarness.dll run 1183502651950891128 5 # dev-talk, 5 trials per scenario
```

- The channel must be empty; the harness refuses one with people in it. dev-talk is the usual choice.
- Synthesis always uses hotrod's `/run/kgsm-speech/speech.sock`. Recognition uses `SPEECH_SOCKET`,
  defaulting to the same socket; to measure against hotbox's recogniser, forward it first:
  `ssh -fN -L $PWD/hotbox.sock:/run/moviebot-speech/speech.sock hotbox` and set
  `SPEECH_SOCKET=$PWD/hotbox.sock`.
- The tokens are the running bots' own; logging in a second session beside them is fine as long as
  neither running bot is in a voice channel in that guild.

Gotchas that each cost a run:

- **Discord.Net rebuilds every input stream after the DAVE handshake.** Key recorders by stream
  instance, not by user, or the replacement stream is never read.
- **A speaker writing zeros is still talking.** Encoded silence is frames, so the utterance never
  closes. Stop writing to end one.
- **The first frames of a talk spurt are lost in transit.** PERSON leads each sentence with 200 ms of
  silence; without it whisper hears "Pay Assistant".
- **Recognition speed decides whether the self-cut race shows.** hotrod's GPU finishes the early read
  before the tone ends; hotbox's recogniser is slow enough to reproduce it.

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
