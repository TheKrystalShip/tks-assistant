// The person, in Krystal's chat as the front serves it at its own address: types a question only the agent's tool can
// answer, sends it, and waits for the reply to name the machine's owner. Prints one JSON object; check.sh judges it.
//   node chat.mjs <playwright module dir> <front> <owner> <screenshot>
import { createRequire } from "node:module";

const [playwrightDir, front, owner, screenshot] = process.argv.slice(2);
const { chromium } = createRequire(playwrightDir + "/")("playwright");

const browser = await chromium.launch();
const result = { refused: [] };
try {
  const page = await browser.newPage();
  // Every answer the front refuses, which the chat would show as unavailable.
  page.on("response", (response) => { if (response.status() === 403 || response.status() === 401) result.refused.push(`${response.status()} ${response.url()}`); });
  await page.goto(front + "/");
  const composer = page.getByPlaceholder(/^Message the assistant/);
  await composer.waitFor({ timeout: 30_000 });
  await composer.fill("Whose machine is this? Find out with your tools, then say their name.");
  await page.getByRole("button", { name: "Send" }).click();
  try {
    await page.waitForFunction((name) => document.body.innerText.includes(name), owner, { timeout: 180_000 });
    result.answered = true;
  } catch {
    result.answered = false;
  }
  // The turn has ended when the composer offers Send again in place of Stop.
  await page.getByRole("button", { name: "Send" }).waitFor({ timeout: 60_000 }).catch(() => {});
  await page.screenshot({ path: screenshot, fullPage: true });
} finally {
  await browser.close();
}
console.log(JSON.stringify(result));
