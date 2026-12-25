// Run with Node and playwright-core on a Windows machine with Edge installed.
// Synthetic links only. Exercise the standalone file without a web server.
const {chromium} = require("playwright-core");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const file = require("node:url").pathToFileURL(path.resolve(__dirname, "../xvpn-prototype.html")).href;

async function verify(page) {
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  page.on("request", r => { if (!r.url().startsWith("file:")) errors.push("Unexpected network request"); });
  const click = selector => page.locator(selector).first().evaluate(el => el.click());
  const tab = name => click('[data-tab="' + name + '"]');
  const action = name => click('[data-action="' + name + '"]');
  const paste = text => page.evaluate(value => {
    const data = new DataTransfer();
    data.setData("text/plain", value);
    document.body.dispatchEvent(new ClipboardEvent("paste", {clipboardData:data, bubbles:true, cancelable:true}));
  }, text);
  async function save() {
    const download = page.waitForEvent("download");
    await action("save-config");
    return JSON.parse(fs.readFileSync(await (await download).path(), "utf8"));
  }
  const load = data => page.setInputFiles("#configFile", {
    name:"backup.json", mimeType:"application/json", buffer:Buffer.from(JSON.stringify(data))
  });
  const restore = async data => {
    await load(data);
    await page.waitForSelector(".restore-dialog[open]");
    await click(".restore-dialog[open] .btn-primary");
    await page.clock.runFor(500);
    const result = await save();
    assert.deepEqual(result, {...data, savedAt:result.savedAt});
  };

  await page.clock.install({time:new Date("2026-01-01T10:00:00")});
  await page.clock.pauseAt(new Date("2026-01-01T10:00:03"));
  await page.goto(file);
  await page.setViewportSize({width:1060, height:820});
  await page.clock.runFor(100);
  const frame = await page.locator("#stage").boundingBox();
  assert.equal(frame.width, 908);
  assert.equal(frame.height, 760);
  assert(await page.locator("#app.god #dailyChart").isVisible());
  assert.equal(await page.locator("#dailyDown").getAttribute("d").then(d=>d.split("L").length), 61);
  assert(!await page.locator("#srvList").isVisible());
  assert.equal(await page.textContent("[data-mode=god]"),"Auto");
  assert.equal(await page.textContent("#tunSwitch b"),"Tunnel Entire System");
  assert.equal(await page.locator(".daily-picks").count(),0);
  assert.equal(await page.locator(".hero-meta #dailyChoices .daily-choice").count(),3);
  assert(await page.locator(".daily-choice[aria-current=true] .flag-fr").isVisible());
  assert((await page.locator(".daily-choice").allTextContents()).every(t => t.trim() === ""));
  const statusBox = await page.locator("#statusText").boundingBox();
  const choicesBox = await page.locator("#dailyChoices").boundingBox();
  const autoBox = await page.locator("#dailyAutoBest").boundingBox();
  assert(choicesBox.y >= statusBox.y + statusBox.height - 2);
  assert(Math.abs((choicesBox.y + choicesBox.height / 2) - (autoBox.y + autoBox.height / 2)) < 8);
  assert.equal(await page.getAttribute("#dailyAutoBest","aria-checked"),"true");
  await click("#dailyAutoBest");
  assert.equal(await page.getAttribute("#dailyAutoBest","aria-checked"),"false");
  await click("#dailyAutoBest");
  const pick = ".daily-choice:not(:disabled)";
  const targetId = await page.locator(pick).first().getAttribute("data-id");
  const targetLabel = await page.locator(pick).first().getAttribute("aria-label");
  assert.match(targetLabel, /^Switch to .+ · \d+ ms$/);
  await click(pick);
  await page.clock.runFor(1200);
  assert.equal(await page.locator(".daily-choice[aria-current=true]").getAttribute("data-id"),targetId);
  assert.equal(await page.textContent("#dailyRefresh"),"Refresh");
  const background = selector => page.locator(selector).evaluate(el => {
    for (const anim of el.getAnimations()) anim.finish();
    return getComputedStyle(el).backgroundColor;
  });
  const onColor = await background("#tunSwitch");
  assert.match(onColor, /^rgba\(/);
  assert.equal(await background("#proxySwitch"),onColor);
  await action("toggle-proxy");
  assert.equal(await page.getAttribute("#proxySwitch","aria-pressed"),"false");
  assert.notEqual(await background("#proxySwitch"),onColor);
  await action("toggle-proxy");
  await action("toggle-tun");
  assert.equal(await page.getAttribute("#tunSwitch","aria-pressed"),"false");
  assert.notEqual(await background("#tunSwitch"),onColor);
  assert.equal(await background("#proxySwitch"),onColor);
  await action("toggle-tun");
  await action("toggle-power");
  assert.equal(await page.textContent("#statusText"),"Disconnected");
  assert.equal(await page.textContent("#dailyRate0"),"0.0");
  await action("toggle-power");
  await page.clock.runFor(1500);
  assert.equal(await page.textContent("#statusText"),"Connected");
  await click("[data-mode=advanced]");
  assert(await page.locator("#srvSearch").isVisible());
  await action("quit");
  await click("#reopen");
  await page.clock.runFor(1500);
  assert(await page.locator("#app.god #powerBtn").isVisible());
  assert.equal(await page.textContent("#statusText"),"Connected");
  await action("toggle-power");
  await action("quit");
  await click("#reopen");
  await page.clock.runFor(1500);
  assert.equal(await page.textContent("#statusText"),"Disconnected");
  await page.reload();
  await page.clock.runFor(100);
  assert(await page.locator("#app.god #powerBtn").isVisible());
  await click("[data-mode=simple]");
  assert(await page.locator(".add-links").evaluate(button => {
    const css = getComputedStyle(button);
    return css.backgroundColor === "rgba(0, 0, 0, 0)" && css.borderTopWidth === "0px" && button.offsetHeight >= 44;
  }));
  const initial = await page.locator(".srv-row").count();
  const server = "vless://550e8400-e29b-41d4-a716-446655440000@uk.example:443?security=reality#Example";
  const provider = "https://provider.example/sub/test-demo-123";
  const links = [server, provider, "trojan://demo-auth@demo.example:443#Singapore", "invalid"].join("\n");
  await paste(links);
  await paste(links);
  assert.equal(await page.locator(".srv-row").count(), initial + 5);
  assert(!await page.evaluate(() => JSON.stringify(localStorage).includes("test-demo-123") ||
    document.body.textContent.includes("demo-auth")));
  await action("open-settings");
  await tab("about");
  assert.match(await page.textContent(".about-brand"),/Mohammad Kani/);
  assert.equal(await page.getAttribute(".about-project","href"),"https://github.com/xenOIvan/XVPN");
  assert.equal(await page.textContent("#aboutVersion"),await page.textContent("#appVersion"));
  await tab("general");
  await page.selectOption("#fontSize", "150");
  await tab("routing");
  await page.fill("#ruleHost", "example.com");
  await page.locator("#addRule").evaluate(form => form.requestSubmit());
  await tab("network");
  await page.fill("#localPort", "20800");
  await page.locator("#localPort").blur();
  await tab("testing");
  await page.selectOption("#speedWeight", "25");
  await page.selectOption("#interval", "15");
  assert(await page.isChecked("[data-setting=autoBest]"));
  await action("test-now");
  await page.clock.runFor(830);
  await action("open-settings");
  await tab("backup");
  const data = await save();
  assert.equal(data.sources.at(-1).url, provider);
  assert(data.servers.some(s => s.url === server));
  assert.equal(data.network.localPort, 20800);
  assert(data.network.overrides["example.com"]);
  assert.equal(data.appearance.fontSize, "150");
  assert.equal(data.options.speedWeight, 25);
  assert(data.network.autoBest && data.testedIds.length > 0 && data.testedIds.length < initial);
  await page.clock.runFor(8000);
  await load({...data, network:{...data.network, localPort:0}});
  await page.waitForFunction(() => document.querySelector("#backupStatus").textContent.includes("Invalid"));
  assert.equal(await page.locator(".restore-dialog").count(), 0);
  await load(data);
  await page.waitForSelector(".restore-dialog[open]");
  await click(".restore-dialog .btn-sec");
  await paste("https://new.example/demo");
  await tab("backup");
  assert.equal((await save()).servers.length, initial + 8);
  await restore(data);
  await action("close-settings");
  assert.equal(await page.textContent("#statusText"), "Disconnected");
  assert.equal(await page.locator("#jobProgress").count(), 0);
  await page.clock.fastForward(900000);
  await page.clock.runFor(8000);
  assert.equal(await page.textContent("#statusText"), "Disconnected");
  assert.equal(await page.locator("#jobProgress").count(),0);
  assert.match(await page.textContent("#jobReportText"), /servers loaded/);
  await page.goto(file+"?scenario=stale");
  await page.clock.runFor(300);
  assert.equal(await page.textContent("#dailyRefresh"),"Cancel");
  await click("#dailyRefresh");
  await page.clock.runFor(1500);
  assert.equal(await page.textContent("#dailyRefresh"),"Refresh");
  assert.equal(await page.textContent("#statusText"),"Connected");
  await page.goto(file+"?scenario=poor");
  await page.clock.fastForward(600000);
  await page.clock.runFor(29000);
  assert.equal(await page.textContent("#activeName"),"Paris 01");
  await page.clock.runFor(8000);
  assert.notEqual(await page.textContent("#activeName"),"Paris 01");
  assert.equal(await page.textContent("#statusText"),"Connected");
  assert.deepEqual(errors, []);
}

(async () => {
  const browser = await chromium.launch({channel:"msedge", headless:true});
  try {
    const page = await browser.newPage({viewport:{width:728, height:820}});
    page.setDefaultTimeout(5000);
    await verify(page);
    console.log("Prototype import, settings, backup and restore passed.");
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
