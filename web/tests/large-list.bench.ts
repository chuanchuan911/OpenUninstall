import assert from "node:assert/strict";
import { cpus, platform, release } from "node:os";
import { act, app, cleanup, fireEvent, handlers, mount, requests, resetHost, viewport } from "./dom";

const count = Number(process.argv[2] ?? 10_000);
const repeats = Number(process.argv[3] ?? 5);
assert.ok(Number.isSafeInteger(count) && count >= 100, "Expected at least 100 apps");
assert.ok(Number.isSafeInteger(repeats) && repeats > 0, "Expected a positive number of samples");

const name = (i: number) => "Sample " + String(i).padStart(String(count).length, "0");
const apps = Array.from({ length: count }, (_, i) => app(name(i), (count - i) * 1024, {
  publisher: "Bench Vendor " + i % 37, installLocation: "X:\\Synthetic\\" + name(i),
  installDate: "2026-01-" + String(1 + i % 28).padStart(2, "0"), version: "1.0." + i,
  source: i % 5 ? "Win32" : "Store", uninstallerKind: i % 5 ? "NSIS" : "Store",
}));
// Supply a deterministic unsorted inventory, with distinct sizes and two plans per app.
let seed = 12345;
for (let i = apps.length - 1; i > 0; i--) {
  seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
  const j = seed % (i + 1);
  [apps[i], apps[j]] = [apps[j], apps[i]];
}

function element(selector: string) {
  const el = document.querySelector<HTMLElement>(selector);
  assert.ok(el, selector);
  return el;
}

function button(label: string) {
  const el = [...document.querySelectorAll("button")].find(b => b.textContent.startsWith(label));
  assert.ok(el && !el.disabled, label);
  return el;
}

const check = (index: number) => element(`[aria-label="选择 ${name(index)}"]`);
type Timing = { wallMs: number; cpuMs: number };
const round = (value: number) => Number(value.toFixed(2));

async function sample() {
  resetHost();
  handlers["apps.list"] = () => apps;
  const metrics: Record<string, Timing> = {};
  const measure = async (key: string, action: () => unknown) => {
    const cpu = process.cpuUsage();
    const start = performance.now();
    await act(async () => { await action(); });
    const elapsed = performance.now() - start;
    const used = process.cpuUsage(cpu);
    metrics[key] = { wallMs: round(elapsed), cpuMs: round((used.user + used.system) / 1000) };
  };
  const click = (key: string, el: HTMLElement) => measure(key, () => fireEvent.click(el));
  await measure("mount", () => mount());
  const list = element('[aria-label="应用列表"]');
  const search = element('input[aria-label="搜索应用、发布商或路径"]');
  const rowCount = () => list.querySelectorAll('[role="checkbox"]').length;
  const rowHeight = parseFloat(check(0).parentElement!.parentElement!.style.height);
  assert.ok(rowHeight > 0);
  const rows = [rowCount()];
  const middle = Math.floor(count / 2);
  for (const [key, index] of [["middle", middle], ["bottom", count - 1]] as const) {
    const offset = Math.min(index * rowHeight, count * rowHeight - viewport.height);
    await measure(key, () => fireEvent.scroll(list, { target: { scrollTop: offset } }));
    check(index);
    rows.push(rowCount());
  }
  assert.ok(Math.max(...rows) < 50, "Expected a bounded virtual viewport");
  await click("selectLast", check(count - 1));
  assert.equal(check(count - 1).getAttribute("aria-checked"), "true");
  await measure("searchOne", () => {
    fireEvent.change(search, { target: { value: name(0) } });
    assert.equal(list.scrollTop, 0);
    fireEvent.scroll(list); // jsdom does not dispatch the scroll event after scrollTop changes.
  });
  assert.equal(rowCount(), 1);
  check(0);
  assert.match(document.body.textContent, /隐藏了 1 个已勾选应用/);
  const actions = [...document.querySelectorAll("aside button")].filter(b => /卸载|扫残留/.test(b.textContent));
  assert.equal(actions.length, 3);
  assert.ok(actions.every(b => b.disabled));
  await measure("searchPublisher", () => fireEvent.change(search, { target: { value: "bench vendor" } }));
  assert.ok(document.body.textContent.includes(`显示 ${count} / ${count} 个应用`));
  await click("selectAll", button("全选普通项"));
  const queued = document.querySelectorAll('aside button[aria-label^="移出队列 "]').length;
  await click("preview", button(`查看批量卸载计划 (${count})`));
  const dialog = element("dialog");
  const commands = () => dialog.querySelectorAll(".mono.whitespace-pre-wrap").length;
  const shown = commands();
  assert.equal(queued, 25);
  assert.equal(shown, 25);
  assert.ok(dialog.textContent.includes("backend-silent-" + name(0)));
  await click("toggleMode", element('dialog [role="switch"][aria-label*="静默"]'));
  assert.ok(dialog.textContent.includes("backend-standard-" + name(0)));
  assert.equal(commands(), shown);
  await click("lastPage", element('dialog [aria-label="卸载计划末页"]'));
  assert.ok(dialog.textContent.includes("backend-standard-" + name(count - 1)));
  assert.equal(requests("apps.uninstallBatch").length, 0);
  const inventoryRequests = requests("apps.list").length;
  cleanup();
  return { metrics, dom: { rows, queued, commands: shown }, inventoryRequests };
}

try {
  await sample(); // Exclude one complete warm-up. Imports and fixture generation precede measurement.
  const samples = [];
  for (let i = 0; i < repeats; i++) samples.push(await sample());
  const median = (values: number[]) => {
    values.sort((a, b) => a - b);
    const mid = Math.floor(values.length / 2);
    return round((values[mid] + values[values.length - 1 - mid]) / 2);
  };
  const medians = Object.fromEntries(Object.keys(samples[0].metrics).map(key => [key, {
    wallMs: median(samples.map(s => s.metrics[key].wallMs)),
    cpuMs: median(samples.map(s => s.metrics[key].cpuMs)),
  }]));
  console.log(JSON.stringify({
    node: process.version, os: platform() + " " + release(), cpu: cpus()[0].model,
    viewport, count, warmups: 1, repeats, medians, samples,
  }, null, 2));
} finally {
  cleanup();
  window.close();
}
