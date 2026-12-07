import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const content = readFileSync(new URL('../src/DicodeConfigChecker.Cloud/StatusPage.cs', import.meta.url), 'utf8');
const script = content.match(/<script>([\s\S]*?)<\/script>/)[1];
const els = new Map();
const get = id => {
  if (!els.has(id)) els.set(id, { addEventListener() {}, setAttribute() {} });
  return els.get(id);
};
const ctx = vm.createContext({document: { getElementById: get }, location: { pathname: '/healch/fixture' },
  fetch: async () => ({ ok: false }), AbortSignal, setInterval() {} });
vm.runInContext(script, ctx);

const now = '2026-12-07T17:05:00Z';
const legacy = { now, worker: { running: true }, health: {}, progress: { tested: 0, total: null },
  collection: {}, publication: {}, geoip: {}, history: [] };
const show = (data, fresh=true) => {
  ctx.fixture = data;
  ctx.fresh = fresh;
  vm.runInContext('render(fixture, fresh)', ctx);
  return get('root').innerHTML;
};
assert.match(show(legacy), /مرحلهٔ دقیق از اجراکننده دریافت نشده/);
assert.doesNotMatch(show(legacy), /<progress/);
assert.equal(get('rebuild-open').disabled, true);
const phase = { phase: 4, done: 34, total: 40, skipped: 3, healthy: 20, failed: 14, at: now };
const live = { ...legacy, liveRun: { current: phase, heartbeatAt: now, ended: false, events: [phase] } };
assert.match(show(live), /آزمون اتصال و تأخیر/);
assert.match(show(live), /value="92.5"/);
assert.match(show(live), /۳ ورودی بدون آزمون اتصال کنار گذاشته شد/);
assert.doesNotMatch(show(live, false), /class="badge ok">زنده/);
assert.match(show(live, false), /ارتباط با داشبورد قطع شده/);
const collection = {...phase, phase:1, done:20, total:100, healthy:14};
assert.match(show({...live, liveRun:{...live.liveRun, current: collection}}), /۲۰ از ۱۰۰ منبع بررسی شد · ۱۴ پاسخ معتبر/);
const ended = { phase: 7, done: 13, at: now };
assert.match(show({...legacy, worker:{running:false}, liveRun:{current:ended, ended:true, events:[ended]}}),
  /انتشار گیت‌هاب جداگانه بررسی می‌شود/);
assert.equal(get('rebuild-open').disabled, false);
console.log('Dashboard status: legacy, live, stale, collecting and completed fixtures passed.');
