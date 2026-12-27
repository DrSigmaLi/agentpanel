// The settings page (web/settings.html) as it opens, driven without a browser: its script runs against stand-in elements
// and a service the test answers for. Needs node; run.ps1 runs it when node is there.
//   node tests/settings.mjs [path of settings.html]
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const file = process.argv[2] || new URL('../web/settings.html', import.meta.url);
const source = readFileSync(file, 'utf8').match(/<script>([\s\S]*)<\/script>/)[1];

// An element that takes everything: what is set stays, what is unknown is a function that gives such an element.
function element() {
  const own = { style: {}, dataset: {}, classList: { add() { }, remove() { }, toggle() { }, contains: () => false }, value: '', textContent: '', innerHTML: '', className: '',
    querySelectorAll: () => [], getBoundingClientRect: () => ({ left: 0, top: 0, width: 100, height: 100 }), children: [], childNodes: [], options: [] };
  own.appendChild = child => { own.children.push(child); return child; };
  own.setAttribute = (name, value) => { own[name] = value; };
  return new Proxy(own, { get: (o, k) => k in o || typeof k === 'symbol' ? o[k] : (o[k] = () => element()) });
}
async function open(configuration) {
  const elements = {}, saved = [];
  const answers = { '/api/config': configuration, '/api/state': { t: 1, elevated: true, lhm: {}, ext: {}, disks: [] }, '/api/sensors': [], '/api/screens': [],
    '/api/remote': { enabled: false, elevated: true, addresses: [], networks: [] }, '/api/preview.stamp': { t: Date.now() * 2 } };
  const document = { getElementById: (id) => (elements[id] ??= element()), createElement: element, querySelectorAll: () => [], querySelector: element, addEventListener() { }, documentElement: element(), body: element() };
  const window = { addEventListener() { }, devicePixelRatio: 1 };
  const fetch = async (path, how = {}) => {
    if (how.method === 'POST' && path === '/api/config') saved.push(JSON.parse(how.body));
    const body = answers[path] ?? {};
    return { ok: true, text: async () => JSON.stringify(body), json: async () => JSON.parse(JSON.stringify(body)) };
  };
  const world = { window, document, fetch, navigator: { language: 'en' }, location: { hash: '', reload() { } }, setTimeout: (run) => { setImmediate(run); return 0; }, clearTimeout() { }, setInterval() { }, console };
  // the page keeps its state in "let" names of its script: one more line gives the test a way to them
  vm.runInNewContext(source + '\n;globalThis.page_ = { edit(run) { run(cfg); changed(); }, apply };', world);
  for (let i = 0; i < 200 && elements.apply?.disabled === undefined; i++) await new Promise((r) => setImmediate(r));
  return { elements, saved, edit: world.page_.edit, apply: world.page_.apply };
}

async function test(name, body) {
  try { await body(); console.log(`ok    settings: ${name}`); } catch (e) { console.log(`FAIL  settings: ${name} : ${e.message}`); process.exitCode = 1; }
}
function assert(condition, message) { if (!condition) throw new Error(message); }

await test('an optional reset notice can be hidden and restored without losing the source or artwork', async () => {
  const n = { label: 'Test', handle: 'example', avatar: 'AAAA', deadline: 'ext:3' };
  const p = await open({ language: 'en', pages: [{ id: 'agents', layout: 'agents', agents: [
    { name: 'One', left7: 'ext:1', reset_notice: n }, { name: 'Two' }
  ], devices: [] }] });
  const btn = p.elements.pagebar.children.find(x => x.id === 'noticeSwitch0');
  assert(btn && btn['aria-checked'] === 'true' && p.elements.apply.disabled, 'old configs should start enabled without edits');
  btn.onclick();
  assert(btn['aria-checked'] === 'false' && !p.elements.apply.disabled, 'switch off');
  btn.onclick();
  assert(p.elements.apply.disabled, 'toggle back should cancel change');
  btn.onclick(); await p.apply();
  const card = p.saved[0].pages[0].agents[0];
  assert(card.reset_notice.enabled === false && card.reset_notice.avatar === n.avatar && card.left7 === 'ext:1', 'lost data on save');
  assert(!p.elements.pagebar.children.some(x => x.id === 'noticeSwitch1'), 'switch appeared on unconfigured card');
  const restored = await open(p.saved[0]);
  const off = restored.elements.pagebar.children.find(x => x.id === 'noticeSwitch0');
  assert(off['aria-checked'] === 'false', 'off did not survive reload');
  off.onclick(); await restored.apply();
  assert(restored.saved[0].pages[0].agents[0].reset_notice.enabled === true, 'cannot re-enable');
});
for (const [what, configuration] of [['a configuration without pages', { language: 'en', columns: [] }],
  ['a configuration with pages', { language: 'en', columns: [], pages: [{ id: 'a', title: 'A', layout: 'columns' }] }]])
  await test(`${what} opens with nothing to apply, and an edit can be applied`, async () => {
    const p = await open(configuration);
    assert(p.elements.apply?.disabled === true, `"Apply" is ${p.elements.apply?.disabled === false ? `on: ${p.elements.apply.innerHTML.replace(/<[^>]+>/g, ' ')}` : 'not set: the page did not open'}`);
    p.edit((cfg) => { cfg.next_page_hotkey = 'Ctrl+Alt+9'; });
    assert(p.elements.apply.disabled === false, 'an edit cannot be applied');
    await p.apply();
    assert(p.saved.length === 1 && p.saved[0].next_page_hotkey === 'Ctrl+Alt+9', 'the edit was not sent');
    assert(p.elements.apply.disabled === true, '"Apply" is still on after it');
  });
