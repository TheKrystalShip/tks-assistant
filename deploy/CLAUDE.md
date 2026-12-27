# CLAUDE.md

- **Deploy the harness and the front one after the other, never at once.** Both publish into `artifacts/publish` and
  begin by removing it, so two together can install one's files over the other's.
- **The model server's `deploy.sh` starts a server that is not running.** While the harness lends the card it is
  stopped on purpose, and somebody else's work has its memory: look at `/opt/tks-gpu/tks-gpu status` first.
- **These scripts are kept by hand,** though their header calls them vendored: `../scripts/deploy-template/vendor.sh`
  does not list this repository, and its `--check` never sees them. A fix in the template is carried into `harness/`,
  `front/` and `model-server/`, each of which differs from it on purpose in places.
- **`.github/workflows/release.yml` is the opposite:** `../scripts/ci-template/vendor-ci.sh` generates it, this
  repository's own jobs included. Edit it there.

```bash
curl -s --unix-socket /run/tks-assistant/harness.sock -H 'X-Assistant-Agent: kgsm' http://localhost/status   # without an agent's id: agent-unknown
```
