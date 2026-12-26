import assert from "node:assert/strict";
import test, { after, afterEach, beforeEach } from "node:test";
import {
  act, cleanup, fireEvent, screen, within, mount, resetHost, handlers, requests, calls,
  app, apps, junk, plan, recovery,
} from "./dom";

const { default: userEvent } = await import("@testing-library/user-event");
let user: ReturnType<typeof userEvent.setup>;
beforeEach(() => {
  resetHost();
  user = userEvent.setup({ delay: null });
});
afterEach(cleanup);
after(() => window.close());

const button = (name: string | RegExp) => screen.getByRole("button", { name });
const checkbox = (id: string) => screen.getByLabelText(`选择 ${id}`);
const detail = () => within(screen.getByRole("complementary"));
const search = () => screen.getByPlaceholderText(/搜索.*应用/);

test("one check determines the detail and scan target despite earlier focus", async () => {
  await mount();
  await user.click(checkbox("Beta"));
  assert.equal(detail().getByRole("heading").textContent, "Beta");
  await user.click(button("仅深度扫残留"));
  assert.deepEqual(requests("junk.scanByApps"), [{ appIds: ["Beta"] }]);
});

test("a filter never leaves a hidden focus actionable", async () => {
  await mount();
  await user.click(button(/^商店/));
  assert.equal(detail().getByRole("heading").textContent, "Beta");
  await user.type(search(), "missing");
  assert.equal(detail().queryByRole("button", { name: "标准卸载" }), null);
});

test("hidden checked targets require review before scanning or uninstalling", async () => {
  await mount();
  await user.click(checkbox("Alpha"));
  await user.click(checkbox("Beta"));
  await user.type(search(), "Beta");
  assert.ok(detail().getAllByRole("button", { name: /卸载|扫残留/ }).every(b => b.disabled));
  await user.click(button("显示全部"));
  assert.ok(detail().getAllByRole("button", { name: /卸载|扫残留/ }).every(b => !b.disabled));
});

test("Shift and startup parameters never add a critical app", async () => {
  await mount("/?select=3");
  assert.equal(detail().queryByText("Driver")?.textContent, undefined);
  assert.deepEqual(apps.map(a => checked(a.id)), [true, false, true, true]);
  await user.click(button(/^清空已选/));
  await user.click(checkbox("Alpha"));
  fireEvent.click(checkbox("Driver"), { shiftKey: true });
  assert.equal(checkbox("Driver").getAttribute("aria-checked"), "false");
});

test("startup selection respects the active search and never selects hidden games or drivers", async () => {
  handlers["apps.list"] = () => [...apps, app("Beta VR", 9000, { source: "Oculus" })];
  await mount("/?select=10&query=Beta");
  assert.ok(checked("Beta"));
  assert.equal(checked("Beta VR"), false);
  assert.equal(detail().getByRole("heading").textContent, "Beta");
  assert.equal(button("标准卸载").disabled, false);
});

test("confirmation and RPC use the same backend plan", async () => {
  await mount();
  await user.click(button("标准卸载"));
  assert.ok(document.body.textContent.includes("backend-standard-Alpha"));
  await user.click(button("开始卸载"));
  assert.deepEqual(requests("apps.uninstallBatch"), [{
    appIds: ["Alpha"], silent: false, autoScanJunk: true, allowCritical: false,
    planTokens: { Alpha: "token-standard-Alpha" },
  }]);
});

test("missing plans and Oculus cannot initiate automatic uninstall", async () => {
  handlers["apps.list"] = () => [app("VR", 100, { source: "Oculus" }),
    app("OldHost", 90, { standardPlan: null, silentPlan: null })];
  await mount();
  assert.equal(button("标准卸载").disabled, true);
  assert.ok(document.body.textContent.includes("官方客户端"));
  await user.click(screen.getByText("OldHost"));
  assert.equal(button("标准卸载").disabled, true);
});

test("filtered junk cannot silently include hidden registry targets", async () => {
  await mount();
  await user.click(button("仅深度扫残留"));
  await user.click(button("文件与目录"));
  assert.equal(button(/移入回收站/).disabled, true);
  await user.click(button("仅选安全推荐"));
  await user.click(button(/移入回收站/));
  assert.deepEqual(requests("junk.clean")[0].junkIds, ["folder"]);
});

test("restore requires successful preview then explicit confirmation", async () => {
  await mount("/?view=recovery");
  assert.equal(button("还原").disabled, true);
  await user.click(button("预演"));
  await user.click(button("还原"));
  assert.deepEqual(requests("recovery.restore").map(p => p.apply), [false]);
  await user.click(button("确认还原"));
  assert.deepEqual(requests("recovery.restore").map(p => p.apply), [false, true]);
});

const dialog = () => within(screen.getByRole("dialog"));
const checked = (id: string) => checkbox(id).getAttribute("aria-checked") === "true";
function deferred() {
  let resolve: (data: any) => void;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve: (data: any) => act(async () => { resolve(data); }) };
}

test("Shift selects visible noncritical range, sort/clear invalidate anchor, high-risk requires consent", async () => {
  // The current engine rejects a critical target in a batch, even with explicit consent.
  handlers["apps.uninstallBatch"] = ({ appIds }) => ({
    ok: false, detectedJunk: [], results: appIds.map((id: string) => ({
      appId: id, appName: id, ok: false, error: "高危组件仅允许单独确认后交互卸载",
    })),
  });
  await mount();
  await user.click(checkbox("Alpha"));
  fireEvent.click(checkbox("Gamma"), { shiftKey: true });
  assert.deepEqual(apps.map(a => checked(a.id)), [true, false, true, true]);
  await user.click(button("清空选择"));
  fireEvent.click(checkbox("Alpha"), { shiftKey: true });
  assert.deepEqual(apps.map(a => checked(a.id)), [true, false, false, false]);
  await user.click(button("按体积"));
  fireEvent.click(checkbox("Gamma"), { shiftKey: true });
  assert.deepEqual(apps.map(a => checked(a.id)), [true, false, false, true]);
  await user.click(checkbox("Driver"));
  await user.click(button(/查看批量卸载计划/));
  assert.equal(dialog().getByRole("switch", { name: /静默/ }).disabled, true);
  assert.equal(button("开始卸载").disabled, true);
  await user.click(dialog().getByRole("checkbox", { name: /风险/ }));
  await user.click(button("开始卸载"));
  assert.deepEqual(requests("apps.uninstallBatch"), [{
    appIds: ["Alpha", "Driver", "Gamma"], silent: false, autoScanJunk: true, allowCritical: true,
    planTokens: { Alpha: "token-standard-Alpha", Driver: "token-standard-Driver", Gamma: "token-standard-Gamma" },
  }]);
  assert.equal(dialog().getAllByText("高危组件仅允许单独确认后交互卸载").length, 3);
  assert.equal(requests("junk.clean").length, 0);
});

test("bulk selection preserves explicit critical checks, removing down to one retains that target", async () => {
  await mount();
  await user.click(checkbox("Driver"));
  await user.type(search(), "acme");
  await user.click(button(/^全选普通项/));
  assert.equal(checked("Driver"), true);
  await user.click(button("取消当前"));
  assert.equal(detail().getByRole("heading").textContent, "Driver");
  await user.click(checkbox("Beta"));
  await user.click(button("移出队列 Beta"));
  assert.equal(detail().getByRole("heading").textContent, "Driver");
  await user.click(button("查看 Alpha 详情"));
  assert.equal(detail().getByRole("heading").textContent, "Driver");
  await user.click(button(/^清空已选/));
  await user.click(button("查看 Alpha 详情"));
  assert.equal(detail().getByRole("heading").textContent, "Alpha");
});

test("changing mode changes command, backup, permissions and token, with no implied free space", async () => {
  const silentPlan = { ...plan("Alpha", "silent"), willBackupReg: true, needsAdminHint: true };
  handlers["apps.list"] = () => [app("Alpha", 30, { silentPlan })];
  await mount();
  await user.click(button("标准卸载"));
  assert.ok(dialog().getByText(/不备份注册表/));
  await user.click(dialog().getByRole("switch", { name: /静默/ }));
  await user.click(dialog().getByRole("switch", { name: /残留/ }));
  assert.ok(dialog().getByText("backend-silent-Alpha"));
  assert.ok(dialog().getByText(/计划备份卸载注册表项/));
  assert.ok(dialog().getByText(/可能需要管理员权限/));
  assert.doesNotMatch(screen.getByRole("dialog").textContent, /unused-|预计释放|无损备份|token-/);
  await user.click(button("开始卸载"));
  assert.deepEqual(requests("apps.uninstallBatch")[0], {
    appIds: ["Alpha"], silent: true, autoScanJunk: false, allowCritical: false,
    planTokens: { Alpha: silentPlan.token },
  });
  assert.ok(dialog().getByText(/未启用自动残留扫描/));
});

test("blocked and tokenless plans stay blocked after a switch or batch selection", async () => {
  handlers["apps.list"] = () => [
    app("Alpha", 40, { silentPlan: { ...plan("Alpha", "silent"), allowed: false, reason: "宿主拒绝静默" } }),
    app("Beta", 30, { standardPlan: { ...plan("Beta", "standard"), token: " " } }),
  ];
  await mount();
  await user.click(button("标准卸载"));
  await user.click(dialog().getByRole("switch", { name: /静默/ }));
  assert.ok(dialog().getByRole("alert").textContent.includes("宿主拒绝静默"));
  assert.equal(button("开始卸载").disabled, true);
  fireEvent(screen.getByRole("dialog"), new window.Event("cancel", { cancelable: true }));
  assert.equal(screen.queryAllByRole("dialog").length, 0);
  await user.click(checkbox("Alpha"));
  await user.click(checkbox("Beta"));
  assert.ok(detail().getAllByRole("button", { name: /卸载/ }).every(b => b.disabled));
  assert.equal(requests("apps.uninstallBatch").length, 0);
});

test("stale application scan and certificate responses lose to the latest settings and target", async () => {
  const slow = deferred();
  const cert = deferred();
  handlers["apps.getCert"] = p => p.appId === "Alpha" ? cert.promise : { certPublisher: "Beta Inc.", certValid: true };
  await mount();
  await user.click(button("查看 Beta 详情"));
  await cert.resolve({ certPublisher: "Old Inc.", certValid: true });
  assert.match(detail().getByText(/签名/).textContent, /Beta Inc/);
  assert.match(detail().getByText(/签名/).textContent, /未核验文件签名/);
  handlers["apps.list"] = p => p.includeSystem ? slow.promise : [app("New", 100)];
  await user.click(button("系统组件"));
  assert.equal(button("标准卸载").disabled, true);
  await user.click(button(/含系统组件/));
  await slow.resolve([app("Old", 100)]);
  assert.equal(detail().getByRole("heading").textContent, "New");
  assert.deepEqual(requests("apps.list").at(-1), { forceRefresh: true, includeSystem: false, scanDrives: false });
  handlers["apps.list"] = () => { throw Error("list error"); };
  await user.click(screen.getByTitle("重新扫描已装程序"));
  assert.match(screen.getByRole("alert").textContent, /list error/);
  assert.equal(detail().queryAllByRole("button").length, 0);
});

test("certificate subject alone shows no file verification badge, and an empty subject clears the row", async () => {
  handlers["apps.getCert"] = ({ appId }) => ({ certPublisher: appId === "Alpha" ? "Example Inc." : "", certValid: null });
  await mount();
  const line = detail().getByText("证书主体（未核验文件签名） · Example Inc.");
  assert.equal(line.parentElement!.querySelector("svg"), null);
  assert.equal(line.parentElement!.style.color, "var(--ink-muted)");
  assert.equal(screen.getByRole("complementary").querySelector(".lucide-shield-check"), null);
  assert.doesNotMatch(screen.getByRole("complementary").textContent, /已验证|已认证|签名有效|校验通过/);
  await user.click(button("查看 Beta 详情"));
  assert.equal(detail().queryByText(/证书主体|Example Inc/), null);
});

test("slow junk scan cannot replace a newer scan, manual deselection survives navigation and partial cleanup", async () => {
  const slow = deferred();
  const clean = deferred();
  handlers["junk.scanByApps"] = p => p.appIds[0] === "Alpha" ? slow.promise :
    [junk("new"), junk("skip"), junk("failed"), junk("denied", "file", { safetyAllowed: false })];
  handlers["junk.clean"] = () => clean.promise;
  await mount();
  await user.click(button("仅深度扫残留"));
  await user.click(button(/^应用/));
  await user.click(button("查看 Beta 详情"));
  await user.click(button("仅深度扫残留"));
  await slow.resolve([junk("old")]);
  assert.equal(screen.queryAllByText("mock/old").length, 0);
  assert.equal(screen.getByRole("checkbox", { name: /mock\/denied/ }).disabled, true);
  await user.click(screen.getByRole("checkbox", { name: /mock\/skip/ }));
  await user.click(button("设置"));
  await user.click(button(/^深度残留/));
  await user.dblClick(button(/移入回收站/));
  assert.equal(button("设置").disabled, true);
  assert.deepEqual(requests("junk.clean"), [{ junkIds: ["new", "failed"], targetName: "Beta" }]);
  await clean.resolve({ ok: false, cleanedIds: ["new"], deleted: 1, failed: 1, errors: ["partial"] });
  assert.equal(screen.queryAllByText("mock/new").length, 0);
  assert.equal(screen.getByRole("checkbox", { name: /mock\/skip/ }).getAttribute("aria-checked"), "false");
  assert.equal(screen.getByRole("checkbox", { name: /mock\/failed/ }).getAttribute("aria-checked"), "true");
  assert.equal(button("设置").disabled, false);
});

test("restore preview cannot transfer to another record, survive refresh, or unlock after failure", async () => {
  handlers["recovery.list"] = () => [recovery, { ...recovery, id: "r2", filePath: "mock/second.json" }];
  await mount("/?view=recovery");
  const restore = () => screen.getAllByRole("button", { name: "还原" });
  const dry = () => screen.getAllByRole("button", { name: "预演" });
  await user.click(dry()[0]);
  assert.deepEqual(restore().map(b => b.disabled), [false, true]);
  await user.click(restore()[0]);
  await user.click(button("取消"));
  await user.click(screen.getByTitle("刷新列表"));
  assert.deepEqual(restore().map(b => b.disabled), [true, true]);
  handlers["recovery.restore"] = () => ({ ok: false, failed: 1, dryRun: true, details: [], error: "conflict" });
  await user.click(dry()[1]);
  assert.deepEqual(restore().map(b => b.disabled), [true, true]);
  assert.ok(requests("recovery.restore").every(p => p.apply === false));
});

test("async errors surface and recovery list rejects stale responses", async () => {
  const slow = deferred();
  handlers["recovery.list"] = () => slow.promise;
  handlers["system.copyText"] = () => { throw Error("clipboard denied"); };
  handlers["system.relaunchAdmin"] = () => { throw Error("UAC dismissed"); };
  await mount();
  await user.click(screen.getByTitle("复制默认计划指令"));
  assert.match(screen.getByRole("status").textContent, /clipboard denied/);
  await user.click(button("以管理员身份重启"));
  assert.match(screen.getByRole("status").textContent, /UAC dismissed/);
  handlers["recovery.list"] = () => { throw Error("recovery error"); };
  await user.click(button(/^恢复/));
  await slow.resolve([recovery]);
  assert.match(screen.getByRole("alert").textContent, /recovery error/);
  assert.equal(screen.queryAllByText("Example").length, 0);
});

test("uninstall and post-uninstall cleanup have independent single submissions and modal locks", async () => {
  const uninstall = deferred();
  const clean = deferred();
  handlers["apps.uninstallBatch"] = () => uninstall.promise;
  handlers["apps.cancelUninstall"] = () => { throw Error("cannot cancel"); };
  handlers["junk.clean"] = () => clean.promise;
  await mount();
  await user.click(button("标准卸载"));
  await user.dblClick(button("开始卸载"));
  assert.equal(requests("apps.uninstallBatch").length, 1);
  const cancelDialog = () => fireEvent(screen.getByRole("dialog"), new window.Event("cancel", { cancelable: true }));
  cancelDialog();
  await user.click(button(/停止等待/));
  assert.ok(dialog().getByText(/cannot cancel/));
  assert.equal(button(/停止等待/).disabled, false);
  await uninstall.resolve({
    ok: true, results: [{ appId: "Alpha", appName: "Alpha", ok: true, backupPath: "mock/backup" }],
    detectedJunk: [junk("safe"), junk("blocked", "dir", { safetyAllowed: false })],
  });
  assert.ok(dialog().getByText(/mock\/backup/));
  assert.equal(dialog().getByRole("checkbox", { name: /blocked/ }).disabled, true);
  await user.dblClick(button(/清理选中/));
  assert.deepEqual(requests("junk.clean"), [{ junkIds: ["safe"], targetName: "Alpha" }]);
  assert.equal(dialog().getByRole("button", { name: "关闭" }).disabled, true);
  cancelDialog();
  assert.equal(screen.getAllByRole("dialog").length, 1);
  await clean.resolve({ ok: true, deleted: 1, failed: 0, errors: [], freedKb: 512, manifestPath: "mock/record" });
  assert.doesNotMatch(screen.getByRole("dialog").textContent, /释放/);
  await user.click(button("完成"));
  assert.equal(screen.queryAllByRole("dialog").length, 0);
});

test("uncertain uninstall cannot proceed into cleanup", async () => {
  handlers["apps.uninstallBatch"] = () => ({
    ok: false, results: [{ appId: "Alpha", appName: "Alpha", ok: false, executionUncertain: true }],
    detectedJunk: [junk("unsafe")],
  });
  await mount();
  await user.click(button("标准卸载"));
  await user.click(button("开始卸载"));
  assert.match(dialog().getByRole("alert").textContent, /暂停清理/);
  assert.equal(dialog().queryAllByRole("button", { name: /清理选中/ }).length, 0);
  assert.equal(requests("junk.clean").length, 0);
});

test("double-confirmed restore is submitted once and host recheck conflicts are displayed", async () => {
  const recheck = deferred();
  await mount("/?view=recovery");
  await user.click(button("预演"));
  await user.click(button("还原"));
  assert.match(screen.getByRole("dialog").textContent, /mock\/manifest.json/);
  fireEvent.keyDown(window, { key: "f", ctrlKey: true });
  handlers["recovery.restore"] = () => recheck.promise;
  await user.dblClick(button("确认还原"));
  assert.equal(button("设置").disabled, true);
  assert.deepEqual(requests("recovery.restore").map(p => p.apply), [false, true]);
  await recheck.resolve({ ok: false, dryRun: true, failed: 1, details: ["changed after preview"], error: "conflict" });
  assert.ok(screen.getByText(/未执行还原.*Example/));
  assert.ok(screen.getByText("changed after preview"));
  assert.equal(button("还原").disabled, true);
  assert.equal(button("设置").disabled, false);
});

test("new manual scan invalidates old filters and input edits retire stale targets", async () => {
  handlers["junk.scanByName"] = () => [junk("result")];
  await mount("/?view=junk");
  const name = screen.getByRole("textbox", { name: "软件名称" });
  await user.type(name, "  Product  ");
  await user.type(screen.getByRole("textbox", { name: "发布商" }), "Acme");
  await user.click(button("扫描残留"));
  assert.deepEqual(requests("junk.scanByName"), [{ name: "Product", publisher: "Acme", installLocation: "" }]);
  await user.click(button("注册表"));
  assert.equal(button(/移入回收站/).disabled, true);
  await user.type(name, "2");
  assert.equal(screen.queryAllByRole("button", { name: /移入回收站/ }).length, 0);
  await user.click(button("扫描残留"));
  assert.equal(button(/移入回收站/).disabled, false);
  handlers["junk.clean"] = () => { throw Error("unknown outcome"); };
  await user.click(button(/移入回收站/));
  assert.match(screen.getByRole("status").textContent, /unknown outcome/);
  assert.equal(screen.queryAllByRole("button", { name: /移入回收站/ }).length, 0);
  handlers["junk.scanByName"] = () => { throw Error("scan error"); };
  await user.click(button("扫描残留"));
  assert.match(screen.getByRole("alert").textContent, /scan error/);
});

test("keyboard controls, persisted preferences, theme menu and window errors work through React", async () => {
  const key = "openuninstall.v2.settings.v2";
  localStorage.setItem(key, JSON.stringify({ theme: 3, defaultSilent: "false", autoScanJunk: false }));
  handlers["window.minimize"] = () => { throw Error("window rejected"); };
  await mount("/?query=Alpha");
  await user.click(screen.getByTitle("切换主题"));
  await user.keyboard("{Escape}");
  assert.equal(screen.getByTitle("切换主题").getAttribute("aria-expanded"), "false");
  assert.equal(search().value, "Alpha");
  await user.keyboard("{Escape}");
  assert.equal(search().value, "");
  checkbox("Beta").focus();
  await user.keyboard(" ");
  assert.equal(checked("Beta"), true);
  await user.click(button("设置"));
  await user.click(button(/^素纸暖白/));
  const toggle = screen.getByRole("switch", { name: /默认使用/ });
  assert.equal(toggle.getAttribute("aria-checked"), "true");
  await user.click(toggle);
  assert.equal(JSON.parse(localStorage.getItem(key)).defaultSilent, false);
  assert.equal(document.documentElement.getAttribute("data-theme"), "paper");
  assert.equal(requests("system.setThemeMode").at(-1).isDark, false);
  await user.click(screen.getByTitle("最小化"));
  assert.match(screen.getByRole("status").textContent, /window rejected/);
  await user.click(button(/^应用/));
  await user.click(button(/^查看卸载计划/));
  assert.ok(dialog().getByText("backend-standard-Beta"));
  assert.equal(dialog().getByRole("switch", { name: /残留/ }).getAttribute("aria-checked"), "false");
});

test("missing desktop host never simulates a successful scan or produces fake data paths", async () => {
  const mock = window.chrome;
  try {
    window.chrome = undefined;
    await mount();
    assert.match(screen.getByRole("alert").textContent, /需要 OpenUninstall 桌面宿主/);
    await user.click(button("设置"));
    assert.ok(screen.getByText("尚未获取桌面宿主信息"));
    assert.equal(screen.queryAllByText(/Users.*Dev/).length, 0);
    assert.equal(calls.length, 0);
  } finally {
    window.chrome = mock;
  }
});

test("refresh preserves unchanged targets only and fails closed on duplicate app ids", async () => {
  await mount();
  await user.click(checkbox("Alpha"));
  await user.click(checkbox("Beta"));
  await user.click(checkbox("Gamma"));
  handlers["apps.list"] = () => [
    app("Alpha", 5000, { isProtected: true }),
    app("Beta", 3000, { standardPlan: plan("replacement", "standard") }),
    app("Gamma", 2000),
  ];
  await user.click(screen.getByTitle("重新扫描已装程序"));
  assert.deepEqual(["Alpha", "Beta", "Gamma"].map(checked), [false, false, true]);
  assert.equal(detail().getByRole("heading").textContent, "Gamma");
  handlers["apps.list"] = () => [app("Alpha", 5000), app("Alpha", 3000), app("Unique", 150)];
  await user.click(screen.getByTitle("重新扫描已装程序"));
  assert.match(screen.getByRole("alert").textContent, /标识缺失或重复/);
  assert.equal(screen.queryAllByLabelText("选择 Alpha").length, 0);
  assert.equal(detail().getByRole("heading").textContent, "Unique");
});

test("10k virtual rows retain offscreen choices, block filtered targets and submit only the reviewed IDs", async () => {
  const rows = Array.from({ length: 10_000 }, (_, i) => app("Item-" + i, 10_000 - i));
  handlers["apps.list"] = () => rows;
  await mount();
  const list = screen.getByRole("region", { name: "应用列表" });
  const height = parseFloat(checkbox("Item-0").parentElement!.parentElement!.style.height);
  assert.ok(height > 0);
  const scroll = (top: number) => fireEvent.scroll(list, { target: { scrollTop: top } });
  const rendered = () => list.querySelectorAll('[role="checkbox"]').length;
  assert.ok(rendered() > 0 && rendered() < 50);
  scroll(5000 * height);
  assert.ok(rendered() < 50);
  assert.equal(screen.queryByLabelText("选择 Item-0"), null);
  fireEvent.click(checkbox("Item-5000"));
  scroll(10_000 * height - list.clientHeight);
  assert.equal(screen.queryByLabelText("选择 Item-5000"), null);
  fireEvent.click(checkbox("Item-9999"));
  assert.equal(checked("Item-9999"), true);
  scroll(5000 * height);
  assert.equal(checked("Item-5000"), true);
  fireEvent.change(search(), { target: { value: "item-9999" } });
  assert.equal(list.scrollTop, 0);
  fireEvent.scroll(list);
  assert.equal(rendered(), 1);
  assert.equal(checked("Item-9999"), true);
  assert.ok(screen.getByText(/隐藏了 1 个已勾选应用/));
  for (const label of [/查看批量卸载计划/, "标准逐个卸载", "仅批量扫残留"]) {
    const action = button(label);
    assert.equal(action.disabled, true);
    fireEvent.click(action);
  }
  assert.equal(requests("junk.scanByApps").length, 0);
  assert.equal(requests("apps.uninstallBatch").length, 0);
  assert.equal(screen.queryByRole("dialog"), null);
  fireEvent.click(button("显示全部"));
  assert.equal(checked("Item-0"), false);
  await user.click(button("仅批量扫残留"));
  assert.deepEqual(requests("junk.scanByApps"), [{ appIds: ["Item-5000", "Item-9999"] }]);
});

test("queue and preview page together without dropping tokens or duplicating a same-turn submit", async () => {
  const batch = Array.from({ length: 51 }, (_, i) => app("Entry-" + i, 51 - i));
  handlers["apps.list"] = () => batch;
  const pending = deferred();
  handlers["apps.uninstallBatch"] = () => pending.promise;
  await mount("/?select=51");
  const page = (label: string) => fireEvent.click(screen.getByLabelText(label));
  assert.equal(document.querySelectorAll('aside button[aria-label^="移出队列 "]').length, 25);
  page("待处理队列末页");
  page("移出队列 Entry-50");
  assert.ok(screen.getByLabelText("移出队列 Entry-49"));
  page("待处理队列首页");
  assert.ok(screen.getByLabelText("移出队列 Entry-0"));
  fireEvent.click(button("查看批量卸载计划 (50)"));
  assert.ok(dialog().getByText(/将提交全部 50 项/));
  page("卸载计划下一页");
  assert.ok(dialog().getByText("backend-silent-Entry-49"));
  assert.equal(dialog().queryByText("backend-silent-Entry-0"), null);
  const toggle = dialog().getByRole("switch", { name: /静默/ });
  fireEvent.click(toggle);
  assert.ok(dialog().getByText("backend-standard-Entry-49"));
  fireEvent.click(toggle);
  const start = button("开始卸载");
  act(() => { start.click(); start.click(); });
  const ids = batch.slice(0, 50).map(a => a.id);
  assert.deepEqual(requests("apps.uninstallBatch"), [{
    appIds: ids, silent: true, autoScanJunk: true, allowCritical: false,
    planTokens: Object.fromEntries(ids.map(id => [id, "token-silent-" + id])),
  }]);
  await pending.resolve({
    ok: false, results: ids.map(id => ({
      appName: id, appId: id, ok: id !== "Entry-49", error: id === "Entry-49" ? "计划令牌已过期" : "",
    })), detectedJunk: [],
  });
  assert.ok(dialog().getByText(/失败或待核实 1 项/));
  page("卸载结果末页");
  assert.ok(dialog().getByText("计划令牌已过期"));
  assert.equal(requests("apps.uninstallBatch").length, 1);
});

test("the last page can veto a silent plan even when only the first page is shown", async () => {
  handlers["apps.list"] = () => [
    ...Array.from({ length: 25 }, (_, i) => app("Known-" + i, 100 - i)),
    app("Tail", 1, { silentPlan: { ...plan("Tail", "silent"), token: " " } }),
  ];
  await mount("/?select=26");
  assert.equal(button(/查看批量卸载计划/).disabled, true);
  fireEvent.click(button("标准逐个卸载"));
  const toggle = dialog().getByRole("switch", { name: /静默/ });
  fireEvent.click(dialog().getByRole("button", { name: /执行前预检明细/ }));
  fireEvent.click(toggle);
  assert.match(dialog().getByRole("alert").textContent, /Tail.*缺少有效的卸载计划/);
  assert.ok(dialog().getByText("backend-silent-Known-0"));
  const start = button("开始卸载");
  assert.equal(start.disabled, true);
  fireEvent.click(start);
  assert.equal(requests("apps.uninstallBatch").length, 0);
  fireEvent.click(toggle);
  assert.equal(button("开始卸载").disabled, false);
});

test("restore refuses a busy preview and consumes confirmation on a stale-file rejection", async () => {
  const path = "X:\\Synthetic\\record.regbak.json";
  handlers["recovery.list"] = () => [{ ...recovery, kind: "regBackup", filePath: path }];
  handlers["recovery.restore"] = () => ({ ok: false, busy: true, dryRun: true, failed: 0, details: [], error: "忙碌" });
  await mount("/?view=recovery");
  await user.click(button("预演"));
  assert.equal(button("还原").disabled, true);
  handlers["recovery.restore"] = ({ apply }) => {
    if (apply) throw Error("恢复文件或列表已经变化，请重新预演后确认");
    return { ok: true, dryRun: true, failed: 0, restored: 0, details: ["模拟目标"], summary: "通过" };
  };
  await user.click(button("预演"));
  await user.click(button("还原"));
  assert.ok(dialog().getByText(path));
  await user.click(button("确认还原"));
  assert.ok(screen.getByText(/恢复文件或列表已经变化/));
  assert.equal(button("还原").disabled, true);
  assert.deepEqual(requests("recovery.restore"), [false, false, true].map(apply => ({
    filePath: path, kind: "regBackup", apply,
  })));
});

test("invalid host IDs stay out of a bulk request and valid IDs remain case-sensitive", async () => {
  handlers["apps.list"] = () => ["Ab", "aB", " Leading", "Trailing ", "A\u0007B", "x".repeat(257)]
    .map((id, i) => app(id, 99 - i));
  await mount("/?select=6");
  assert.match(screen.getByRole("alert").textContent, /已跳过 4 条记录/);
  await user.click(button("标准逐个卸载"));
  await user.click(button("开始卸载"));
  assert.deepEqual(requests("apps.uninstallBatch"), [{
    appIds: ["Ab", "aB"], silent: false, autoScanJunk: true, allowCritical: false,
    planTokens: { Ab: "token-standard-Ab", aB: "token-standard-aB" },
  }]);
});

test("pending restart is not shown as a completed removal even without a status message", async () => {
  handlers["apps.uninstallBatch"] = () => ({
    ok: true,
    results: [{ appName: "Alpha", appId: "Alpha", ok: true, exitCode: 3010 }],
    detectedJunk: [],
  });
  await mount("/?select=1");
  await user.click(button("标准卸载"));
  await user.click(button("开始卸载"));
  assert.ok(dialog().getByText(/重启后核实/));
  assert.equal(dialog().queryByText("已卸载"), null);
  assert.equal(requests("junk.clean").length, 0);
});

test("a failed or restart-pending app cannot supply cleanup targets after a partial uninstall", async () => {
  handlers["apps.uninstallBatch"] = () => ({
    ok: false,
    results: [
      { appName: "Alpha", appId: "Alpha", ok: true, exitCode: 0 },
      { appName: "Beta", appId: "Beta", ok: true, exitCode: 3010, error: "等待重启" },
      { appName: "Gamma", appId: "Gamma", ok: false, error: "宿主复核计划已变化" },
    ],
    detectedJunk: [junk("stale", "file", { appId: "Beta" }), junk("rejected", "file", { appId: "Gamma" })],
  });
  await mount("/?select=3");
  await user.click(button("标准逐个卸载"));
  await user.click(button("开始卸载"));
  assert.match(dialog().getByRole("alert").textContent, /暂停清理/);
  assert.ok(dialog().getByText("宿主复核计划已变化"));
  assert.equal(dialog().queryByRole("button", { name: /清理选中/ }), null);
  assert.equal(requests("junk.clean").length, 0);
});
