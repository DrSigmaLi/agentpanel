// The phone page (web/mobile.html) with data that stops, driven without a browser: its script runs against a few stand-in
// elements, a clock the test moves and answers the test gives. Needs node; run.ps1 runs it when node is there.
//   node tests/phone.mjs [path of mobile.html]
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const file = process.argv[2] || new URL('../web/mobile.html', import.meta.url);
const source = readFileSync(file, 'utf8').match(/<script>([\s\S]*)<\/script>/)[1];
const layout = {
  language: 'en', columns: [{ type: 'device', title: 'CPU', load: 'device:self/cpu.load', temperature: 'lhm:/cpu/temp', rows: [], fans: [] }],
  pages: [{ id: 'hardware', layout: 'columns' }, { id: 'agents', layout: 'agents', agents: [{ name: 'A', left7: 'ext:1', reset7: 'ext:3' }] }]
};

function start(answer, query = '', pages = layout) {
  let now = Date.UTC(2026, 11, 24, 10, 0, 0);
  const timers = [], elements = {};
  const element = () => ({ className: '', textContent: '', innerHTML: '', title: '', getAttribute: () => null });
  class FakeDate extends Date { constructor(...a) { super(...(a.length ? a : [now])); } static now() { return now; } }
  class Request {
    open(_method, path) { this.path = path.replace('/m/api/', ''); }
    setRequestHeader() { }
    send() {
      const body = this.path === 'layout' ? pages : this.path === 'series' ? answer.state && { data: answer.series || {} } : answer.state;
      this.readyState = 4; this.status = body ? 200 : 0; this.responseText = JSON.stringify(body);
      this.onreadystatechange();
    }
  }
  const window = { scrollTo() { }, addEventListener() { } };
  const document = {
    getElementById: (id) => (elements[id] ??= element()), addEventListener() { }, documentElement: element(), visibilityState: 'visible'
  };
  vm.runInNewContext(source, {
    window, document, location: { hostname: 'desk', search: query, hash: '', pathname: '/m' }, navigator: { language: 'en' }, history: {},
    localStorage: { getItem: () => null, setItem() { } }, XMLHttpRequest: Request, Date: FakeDate,
    setInterval: (run, every) => timers.push({ run, every, next: now + every }), console
  });
  return {
    html: () => elements.main.innerHTML,
    text: () => elements.main.innerHTML.replace(/<[^>]+>/g, ' '), dot: () => elements.dot.className,
    wait(seconds) {
      for (const end = now + seconds * 1000; now < end;) { now += 500; for (const t of timers) if (now >= t.next) { t.next += t.every; t.run(); } }
    }
  };
}
const state = (t, more = {}) => ({ t, elevated: true, device: 'desk', lhm: { '/cpu/temp': 61 }, devices: { desk: { v: { 'cpu.load': 37 } } }, ext: { 1: 81 }, disks: [], ...more });

let failed = 0;
function test(name, body) {
  try { body(); console.log(`ok    phone: ${name}`); } catch (e) { failed++; console.log(`FAIL  phone: ${name} : ${e.message}`); }
}
function assert(condition, message) { if (!condition) throw new Error(message); }

test('control: live data is shown without a warning', () => {
  const answer = { state: state(1) }, page = start(answer);
  for (let t = 2; t < 40; t++) { answer.state = state(t); page.wait(1); }
  assert(page.text().includes('61') && page.dot() === 'dot ok', 'no live reading');
  assert(!/No new data/.test(page.text()), 'a warning on live data');
});
test('"device:self" is this computer', () => { assert(start({ state: state(1) }).text().includes('load 37%'), 'its CPU load is missing'); });
test('a service that repeats its old state is told in words', () => {
  const page = start({ state: state(1) });
  page.wait(20);
  assert(page.dot() === 'dot bad', 'the dot is still green after 20 s of the same state');
  assert(/No new data since/.test(page.text()), 'no word that the values are old');
});
test('an unreachable service is told in words', () => {
  const answer = { state: state(1) }, page = start(answer);
  answer.state = null; page.wait(20);
  assert(/No new data since/.test(page.text()), 'no word that the values are old');
});
test('after a minute the old values are gone, and new ones come back', () => {
  const answer = { state: state(1) }, page = start(answer);
  answer.state = null; page.wait(75);
  assert(!page.text().includes('61'), 'the old temperature is still shown');
  answer.state = state(2); page.wait(3);
  assert(page.text().includes('61') && !/No new data/.test(page.text()), 'the new state is not shown');
});
test('a reset time in milliseconds is left out', () => {
  const page = start({ state: state(1, { ext: { 1: 81, 3: 1798286549000 } }) }, '?page=agents');
  assert(page.text().includes('81% left') && !/resets/.test(page.text()), 'a date is made of it');
});
const agents = (more = {}) => ({ language: 'en', pages: [{ id: 'agents', layout: 'agents', agents: [{ name: 'A', left7: 'ext:1', left5: 'ext:9', chart: { series: 'ext:1' }, ...more }] }] });
const big = (page) => /class="big" style="color:([^"]*)">([^<]*)</.exec(page.html());
test('the big figure of a card is what is left of the week', () => {
  assert(big(start({ state: state(1, { ext: { 1: 81, 9: 30 } }) }, '', agents()))[2] === '81%', 'it is not the weekly value');
});
test('much left is green, nothing left is red', () => {
  const colour = (left) => big(start({ state: state(1, { ext: { 1: left } }) }, '', agents()))[1];
  assert(colour(100) === 'rgb(74,222,128)', 'a full quota is ' + colour(100));
  assert(colour(0) === 'rgb(255,77,77)', 'an empty quota is ' + colour(0));
});
test('a missing value is a dash, not a zero', () => {
  assert(big(start({ state: state(1, { ext: {} }) }, '', agents()))[2] === '–', 'the weekly value');
  const page = start({ state: state(1, { lhm: {} }) });
  assert(/>–<\/text>/.test(page.html()) && !/>0</.test(page.html()), 'the temperature');
});
test('a name is shown as text, not run as part of the page', () => {
  const page = start({ state: state(1) }, '', agents({ name: '<img src=x onerror=alert(1)>', org: '"><b>' }));
  assert(!/<img|<b>\s*</.test(page.html().replace(/<b class/g, '')) && page.html().includes('&lt;img'), 'it became an element');
});
test('after a minute without new data the chart is gone too', () => {
  const answer = { state: state(1), series: { 'ext:1': [90, 80, 70] } }, page = start(answer, '', agents());
  assert(page.html().includes('class="chart"'), 'control: there is no chart');
  answer.state = null; page.wait(75);
  assert(!page.html().includes('class="chart"'), 'the old chart is still shown');
});
test('token counts are written with the right letter', () => {
  const page = start({ state: state(1, { usage: { codex: { rate24h: [1500000, 1000000] } } }) }, '', agents({ chart: { usage: 'codex' } }));
  assert(page.text().includes('2.5M'), 'two and a half million are not 2.5M');
});
test('quota status explains delays and keeps the last reading and age', () => {
  const config = agents({ read_status: 'ext:4', read_at: 'ext:5' });
  for (const [code, label] of ['last updated', 'Retrying', 'Sign in again', 'Rate limited', 'Refresh paused'].entries()) {
    const page = start({ state: state(1, { ext: { 1: 81, 4: code, 5: Date.UTC(2026, 11, 24, 9) / 1000 } }) }, '', config);
    assert(page.text().includes(label) && page.text().includes('1 h ago') && big(page)[2] === '81%', label);
  }
  const fresh = start({ state: state(1, { ext: { 4: 2 } }) }, '', config);
  assert(fresh.text().includes('Sign in again'), 'missing login before first reading');
});
test('reset notices link only to the verified post during the forecast, without changing quota', () => {
  const now = Date.UTC(2026, 11, 24, 10) / 1000;
  const notice = { handle: 'example', label: 'Example', posted: 'ext:2', deadline: 'ext:3',
    checked: 'ext:4', status: 'ext:5', post_high: 'ext:6', post_low: 'ext:7' };
  const show = (status, extra = {}, n = notice) => start({ state: state(1, { ext: {
    1: 76, 2: now - 86400, 3: now + 3661, 4: now, 5: status, 6: 1234567890, 7: 123, ...extra
  } }) }, '', agents({ reset_notice: n }));
  const live = show(1);
  const hidden = show(1, {}, { ...notice, enabled: false });
  assert(!hidden.html().includes('x.com/') && !hidden.text().includes('Forecast') && big(hidden)[2] === '76%', 'notice off must keep quota and remove the link');
  const wide = show(1, {}, { ...notice, avatar_wide: true, avatar: 'AAAA' });
  assert(wide.html().includes('data:image/png;base64,AAAA') && wide.html().includes('https://x.com/example/status/1234567890000000123'), 'wide source button');
  assert(live.html().includes('href="https://x.com/example/status/1234567890000000123"') &&
    live.text().includes('01:01:01') && live.text().includes('account pending'), 'active notice');
  for (const [s, text] of [[0,'No verified announcement'], [2,'Deadline passed'], [3,'Cancelled'], [4,'quota increased'], [5,'Source stale']]) {
    const page = show(s);
    assert(page.html().includes('href="https://x.com/example"') && page.text().includes(text) && big(page)[2] === '76%', text);
  }
  assert(show(1, { 3: now }).text().includes('Deadline passed'), 'expired countdown');
  assert(show(1, { 4: now - 10801 }).text().includes('Source stale'), 'expired check');
  assert(!show(1, {}, { ...notice, handle: 'not/a/user' }).html().includes('x.com/'), 'invalid profile');
});
process.exit(failed ? 1 : 0);
