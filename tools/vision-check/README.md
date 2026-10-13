# vision-check

How well the model server reads screenshots. It asks the model about each fixture and counts the values
its answers hold exactly, so a change of model, projector or image budget (`LLAMA_ARG_IMAGE_*_TOKENS`,
`deploy/model-server/`) is measured rather than assumed. Small text that the model cannot make out comes
back as a plausible value, never as a refusal, so only checking the values tells the two apart.

```bash
sudo python3 tools/vision-check/vision_check.py                       # 3 runs of each fixture, the question alone
sudo python3 tools/vision-check/vision_check.py --prompt request.json # read as an assistant reads
sudo python3 tools/vision-check/vision_check.py --runs 1 --min 90     # exit 1 below 90% of values exact
sudo python3 tools/vision-check/vision_check.py --fixtures DIR        # another set, rendered or resized
```

`sudo` is for the key in `/etc/tks-model-server/api-keys`; `VISION_CHECK_KEY` gives one instead.
`--prompt` takes a chat-completions request as the harness sends one, whose system message, tools and
sampling settings are reused: an assistant's own prompt moves the result by a few points, so a figure
that will decide a setting is measured on it. `--think` lets the model reason first.

## The fixtures

`fixtures/` holds 22 screenshots and `fixtures.json`, each one's question and the values its answer
must hold, 111 in all: server consoles (11-15px monospace, 900x500 to 1920x1080), config files open in
an editor, error dialogs on a desktop, tables of addresses and ports, an IDE stack trace, and phone
screenshots of a chat, a watchlist and a settings page (1080x2340 and 1170x2532). Every value is random,
so the model can know it only from the image. `render.mjs` draws them, from a fixed seed so the same
set every time, with Playwright's Chromium and the Liberation fonts:

```bash
cd tools/vision-check/fixtures && node ../render.mjs
```
