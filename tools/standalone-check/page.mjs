// The person, as a page in a browser: asks the local front from the agent's own site, then tries what a page of another
// site, and a page reaching the harness itself, may not do. Prints one JSON object; check.sh judges it.
//   node page.mjs <playwright module dir> <site page> <other page> <front> <harness>
import { createRequire } from "node:module";

const [playwrightDir, sitePage, otherPage, front, harness] = process.argv.slice(2);
const { chromium } = createRequire(playwrightDir + "/")("playwright");

const browser = await chromium.launch();
const result = {};
try {
  const page = await browser.newPage();

  await page.goto(sitePage);
  result.turn = await page.evaluate(([f]) => window.ask(f, "Whose machine is this? Find out with your tools, then say their name."), [front]);
  result.siteToHarness = await page.evaluate(([h]) => window.reach(h + "/health"), [harness]);
  result.siteToHarnessPost = await page.evaluate(
    ([h]) => window.reach(h + "/turns", { method: "POST", headers: { "Content-Type": "text/plain" }, body: "{}" }), [harness]);

  await page.goto(otherPage);
  result.otherToFront = await page.evaluate(
    ([f]) => window.reach(f + "/turn", { method: "POST", headers: { "Content-Type": "text/plain" }, body: '{"prompt":"from another site","conversationId":"other-site"}' }),
    [front]);
  result.otherToFrontRead = await page.evaluate(([f]) => window.reach(f + "/conversations"), [front]);
} finally {
  await browser.close();
}
console.log(JSON.stringify(result));
