# Changelog

All notable changes to this repository are documented here. Each package carries its own version;
a heading names the package it belongs to.

## TheKrystalShip.Discord.Voice 1.1.0

`AddDiscordVoice` registers the pipeline's own object graph. Three of those registrations are
factories breaking a cycle — the session owns the connection, so answering out loud goes back
through it, while recognising sits downstream of the session and answering downstream of
recognising. A host copying that wiring by hand copies the reasons too, and the second copy drifts.

Four seams stay the host's: a `DiscordSocketClient`, `ISpeechToText`, `ISpeechEngine`, and the
`IVoiceCommandHandler` that decides what a spoken request means.

## TheKrystalShip.Discord.Voice 1.0.0

Listening and speaking in a Discord voice channel: utterance assembly from per-speaker streams, the
silence-gap boundary, wake-word matching against a transcript, the attention window, 48k stereo to
16k mono decimation, the output pad that stops a short sound wedging a stream, recitals, and the
model-free three-valued spoken yes/no reader.

Three seams are the host's to fill — `ISpeechToText`, `ISpeechEngine`, `IVoiceCommandHandler` — and
`DiscordVoiceOptions` carries the transport settings as plain properties.
