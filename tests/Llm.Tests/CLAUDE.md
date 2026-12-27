# CLAUDE.md

**The files in `wire/` are recordings, with no switch that writes them.** They are edited by hand, and only for a body
the live model server was seen to accept.

Three pairs hold a request and what llama-server's `/apply-template` made of it: `gemma4-native-template-*`,
`gemma4-passthrough-template-*` and `reasoning-replay-gemma4-*`. The tests compare the request whole and look only for
parts in the answer, so a changed request beside its old answer stays green. Post the new request to `/apply-template`
and record both.
