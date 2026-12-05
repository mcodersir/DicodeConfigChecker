'use strict';

const byId = id => document.getElementById(id);
const number = new Intl.NumberFormat('fa-IR', { maximumFractionDigits: 1 });
const date = new Intl.DateTimeFormat('fa-IR', { dateStyle: 'short', timeStyle: 'short', timeZone: 'Asia/Tehran' });
const format = value => value == null ? '—' : number.format(value);
const age = value => value ? date.format(new Date(value)) : '—';
const ms = value => value == null ? '—' : `${format(value)} میلی‌ثانیه`;
const percent = value => value == null ? '—' : `${format(value * 100)}٪`;
const metric = (label, value) => {
  const box = document.createElement('div');
  const term = document.createElement('dt');
  const definition = document.createElement('dd');
  term.textContent = label;
  definition.textContent = value;
  box.append(term, definition);
  return box;
};
const preference = matchMedia('(prefers-color-scheme: dark)');
let selectedTheme = localStorage.getItem('dicode-checker-theme') || (preference.matches ? 'dark' : 'light');
let currentHistory = [];
document.documentElement.dataset.theme = selectedTheme;
byId('theme').onclick = () => {
  selectedTheme = selectedTheme === 'dark' ? 'light' : 'dark';
  document.documentElement.dataset.theme = selectedTheme;
  localStorage.setItem('dicode-checker-theme', selectedTheme);
  renderCharts();
};
byId('copy').onclick = async () => {
  try {
    await navigator.clipboard.writeText(byId('download').href);
    byId('feedback').textContent = 'لینک کپی شد.';
  } catch {
    byId('feedback').textContent = 'از لینک دانلود برای کپی آدرس استفاده کنید.';
  }
};

function renderCharts() {
  chart('latency', 'averageMs', ms, null);
  chart('rate', 'successRate', percent, 1);
}

function chart(id, field, label, ceiling) {
  const canvas = byId(id);
  const ratio = window.devicePixelRatio || 1;
  canvas.width = canvas.clientWidth * ratio;
  canvas.height = canvas.clientHeight * ratio;
  const context = canvas.getContext('2d');
  const values = currentHistory.map(point => point[field]);
  const valid = values.filter(value => Number.isFinite(value));
  const note = valid.length ? `${label(valid[0])} تا ${label(valid.at(-1))} در ${format(valid.length)} دوره` : 'هنوز داده‌ای ثبت نشده است.';
  byId(`${id}-note`).textContent = note;
  canvas.setAttribute('aria-label', note);
  if (!valid.length) return;
  const max = ceiling ?? Math.max(...valid, 1);
  context.strokeStyle = getComputedStyle(document.documentElement).getPropertyValue('--accent').trim();
  context.lineWidth = 2 * ratio;
  context.beginPath();
  let joined = false;
  values.forEach((value, index) => {
    if (!Number.isFinite(value)) { joined = false; return; }
    const x = 5 * ratio + index * (canvas.width - 10 * ratio) / Math.max(1, values.length - 1);
    const y = canvas.height - 5 * ratio - value / max * (canvas.height - 10 * ratio);
    if (joined) context.lineTo(x, y);
    else { context.moveTo(x, y); context.lineTo(x + 2 * ratio, y); }
    joined = true;
  });
  context.stroke();
}

async function refresh() {
  try {
    const response = await fetch('/api/status', { cache: 'no-store' });
    if (!response.ok) throw new Error();
    const { stale, stats, error, report, history } = await response.json();
    byId('status').textContent = !stats ? 'هنوز تست موفقی ثبت نشده' : stale ? 'آخرین نتیجه قدیمی است' : 'آخرین تست معتبر است';
    byId('error').hidden = !error;
    byId('error').textContent = error ? `کد خطای آخرین اجرا · ${error}` : '';
    if (stats) {
      byId('runner').textContent = `اندازه‌گیری از ${stats.runner} انجام شده و تأخیر کاربران ممکن است متفاوت باشد.`;
      byId('metrics').replaceChildren(
        metric('آخرین جمع‌آوری', age(stats.collectedAt)), metric('آخرین تست معتبر', age(stats.checkedAt)),
        metric('تست بعدی تا حدود', age(stats.nextCheckAt)), metric('جمع‌آوری‌شده', format(stats.collected)),
        metric('سالم', format(stats.healthy)), metric('ناموفق', format(stats.failed)),
        metric('زیر ۵۰۰ میلی‌ثانیه', format(stats.belowThreshold)), metric('منتخب', format(stats.selected)),
        metric('کمترین تأخیر', ms(stats.minimumMs)), metric('بیشترین تأخیر', ms(stats.maximumMs)),
        metric('میانگین تأخیر', ms(stats.averageMs)), metric('Xray', stats.xray), metric('sing-box', stats.singBox)
      );
    }
    const totals = new Map();
    const rows = report.map(row => {
      for (const value of [row.protocol, row.country || '🌐']) totals.set(value, (totals.get(value) || 0) + 1);
      const element = document.createElement('tr');
      for (const value of [row.name, row.protocol, ms(row.medianMs), `${format(row.finalSuccesses)} از ${format(row.attempts)}`, ms(row.spreadMs)]) {
        const cell = document.createElement('td');
        cell.textContent = value;
        element.append(cell);
      }
      return element;
    });
    byId('results').replaceChildren(...rows);
    byId('breakdown').textContent = rows.length ? [...totals].map(([key, count]) => `${key} (${format(count)})`).join('، ') : 'کانفیگ منتخبی برای نمایش وجود ندارد.';
    currentHistory = history;
    renderCharts();
  } catch {
    byId('status').textContent = 'دریافت وضعیت چکر ناموفق بود.';
  }
}

addEventListener('resize', renderCharts);
refresh();
setInterval(refresh, 60_000);
