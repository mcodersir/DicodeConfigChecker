using System.Text.Json;

internal static class StatusPage
{
    public static string FormHtml() => WrapPage(
        """
        <div class="card login">
          <h1>وضعیت چکر دیکُد</h1>
          <p class="muted">برای مشاهدهٔ جزئیات، رمز را وارد کنید.</p>
          <form onsubmit="var v=document.getElementById('pw').value.trim(); if(v) window.location='/healch/'+encodeURIComponent(v); return false;">
            <input id="pw" type="password" inputmode="numeric" autocomplete="off" placeholder="رمز" autofocus>
            <button type="submit">نمایش وضعیت</button>
          </form>
        </div>
        """);

    public static string DashboardHtml() => WrapPage(
        """
        <header class="mast">
          <div class="brand"><span class="mark icon icon-pulse" aria-hidden="true"></span><div><h1>چکر دیکد</h1><p class="muted">پایش جمع‌آوری، آزمون و انتشار کانفیگ</p></div></div>
          <div class="actions">
            <a class="action" href="https://raw.githubusercontent.com/mcodersir/DicodeConfigChecker/refs/heads/main/sub.txt" target="_blank" rel="noopener noreferrer"><span class="icon icon-link" aria-hidden="true"></span>باز کردن ساب</a>
            <button type="button" class="action" id="rebuild-open"><span class="icon icon-refresh" aria-hidden="true"></span>بازسازی</button>
          </div>
        </header>
        <dialog id="rebuild-dialog" aria-labelledby="rebuild-title">
          <form id="rebuild-form">
            <h2 id="rebuild-title">بازسازی ساب</h2>
            <p class="muted">جمع‌آوری تازه از تلگرام، آزمون دوباره و ارسال نتیجهٔ معتبر برای انتشار.</p>
            <label for="rebuild-key">کلید اجرای چکر</label>
            <input id="rebuild-key" type="password" maxlength="128" required autocomplete="off">
            <div class="actions"><button type="submit" class="action" id="rebuild-submit">شروع بازسازی</button>
              <button type="button" class="action" id="rebuild-cancel">انصراف</button></div>
          </form>
        </dialog>
        <p id="rebuild-message" class="muted" role="status" hidden></p>
        <p id="sync" class="muted" role="status">در حال دریافت وضعیت…</p>
        <div id="root" aria-busy="true"></div>
        <footer class="muted">زمان‌ها به وقت تهران · به‌روزرسانی خودکار هر ۵ ثانیه</footer>
        <script>
        const el = id => document.getElementById(id);
        const statusCode = location.pathname.split('/').filter(Boolean).at(-1);
        const statusPath = '/healch/data/' + statusCode;
        const repoStats = 'https://raw.githubusercontent.com/mcodersir/DicodeConfigChecker/refs/heads/main/stats.json';
        const number = new Intl.NumberFormat('fa-IR', { maximumFractionDigits: 1 });
        const date = new Intl.DateTimeFormat('fa-IR', { timeZone: 'Asia/Tehran', dateStyle: 'short', timeStyle: 'short' });
        const fa = n => Number.isFinite(n) ? number.format(n) : '—';
        const at = iso => iso && Number.isFinite(Date.parse(iso)) ? date.format(new Date(iso)) : '—';
        const duration = minutes => minutes < 60 ? fa(minutes) + ' دقیقه' : fa(minutes / 60) + ' ساعت';
        function nextRefresh(iso, now) {
          if (!iso) return 'هنوز مشخص نیست';
          const minutes = Math.ceil((Date.parse(iso) - Date.parse(now)) / 60000);
          return minutes <= 0 ? 'موعد گذشته · در اولین اجرای بعدی بررسی می‌شود' : duration(minutes) + ' دیگر';
        }
        const errorNames = {
          telegram_tunnel_unavailable: 'تونل تلگرام به پیش‌نمایش کانال دسترسی پیدا نکرد',
          telegram_subscription_unreachable: 'دریافت ساب تونل تلگرام ناموفق بود',
          telegram_subscription_invalid: 'ساختار ساب تونل تلگرام معتبر نبود',
          cycle_timeout: 'مهلت دور آزمون به پایان رسید',
          cycle_failed: 'دور آزمون با خطا پایان یافت',
          core_missing: 'هستهٔ تست در دسترس نبود',
          core_batch_unavailable: 'راه‌اندازی دستهٔ تست ناموفق بود',
          witness_unavailable: 'سرویس تشخیص IP خروجی پاسخ نداد'
        };
        const phaseNames = [
          'آماده‌سازی هسته‌ها و مسیر آزمون', 'جمع‌آوری منابع تلگرام و اشتراک‌ها',
          'خواندن فهرست ذخیره‌شده', 'بررسی آدرس‌های ورودی', 'آزمون اتصال و تأخیر',
          'آزمون دوباره و سنجش سرعت منتخب‌ها', 'اعتبارسنجی و ذخیرهٔ نتیجه',
          'نتیجه ذخیره شد؛ انتشار گیت‌هاب جداگانه بررسی می‌شود', 'منتخب معتبر پیدا نشد؛ ساب قبلی حفظ می‌شود',
          'زمان دور تمام شد؛ پیشرفت برای دور بعد ذخیره شد',
          'مهلت دور بدون ذخیرهٔ پیشرفت پایان یافت', 'دور با خطا تمام شد', 'دور لغو شد'
        ];
        const phaseName = id => Number.isInteger(id) && phaseNames[id] ? phaseNames[id] : 'مرحله نامشخص';
        const errors = code => Object.hasOwn(errorNames, code) ? errorNames[code] : 'خطای ثبت‌شدهٔ چکر';
        const metric = (label, value) => `<div class="metric"><span>${label}</span><strong>${value}</strong></div>`;
        const badge = (label, tone) => `<span class="badge ${tone}">${label}</span>`;
        let dashboard, github, githubChecked = 0, githubAvailable = false, busy = false, submitting = false;

        function render(d, fresh = true) {
          const { worker: w, health: h, progress: p, collection: c, publication: b, geoip: g } = d;
          const errorAfterCollection = h.error && (!c.updatedAt || Date.parse(h.updatedAt) >= Date.parse(c.updatedAt));
          const run = d.liveRun;
          const live = fresh && w.running && run?.current && !run.ended &&
            Date.parse(d.now) - Date.parse(run.heartbeatAt) < 40000;
          const phase = run?.current;
          const button = el('rebuild-open');
          button.disabled = w.running || submitting;
          button.title = w.running ? 'یک دور فعال است. پس از پایان آن بازسازی دوباره ممکن است.' : '';
          const showTest = live && phase.phase === 4;
          const done = showTest ? phase.done : (!w.running && p.total != null ? p.tested : null);
          const total = showTest ? phase.total : (!w.running ? p.total : null);
          const skipped = showTest ? phase.skipped : null;
          const handled = showTest && Number.isFinite(done) ? done + (skipped || 0) : done;
          const percent = Number.isFinite(handled) && total > 0 ? Math.min(100, 100 * handled / total) : null;
          const stageTitle = live ? phaseName(phase.phase)
            : !fresh ? 'ارتباط با داشبورد قطع شده؛ آخرین وضعیت ذخیره‌شده'
            : w.running ? 'دور فعال است؛ مرحلهٔ دقیق از اجراکننده دریافت نشده'
            : run?.ended && phase ? phaseName(phase.phase) : 'پیشرفت ذخیره‌شدهٔ چک‌پوینت';
          function stageTally(value) {
            if (!Number.isFinite(value?.done)) return '';
            if (value.phase === 7) return fa(value.done) + ' منتخب';
            const main = value.total == null ? fa(value.done) : fa(value.done) + ' از ' + fa(value.total);
            if (value.phase === 1) return main + ' منبع بررسی شد · ' + fa(value.healthy) + ' پاسخ معتبر';
            return main + (value.skipped > 0 ? ' · ' + fa(value.skipped) + ' کنار گذاشته شد' : '');
          }
          const events = Array.isArray(run?.events) ? run.events.slice(-30).reverse() : [];
          const githubLabel = !githubAvailable ? (github ? 'آخرین پاسخ ذخیره‌شده' : 'وضعیت گیت‌هاب در دسترس نیست')
            : 'آمار نسخهٔ منتشرشده در گیت‌هاب';
          const lastError = h.error ? `<div class="notice"><strong>${w.running ? 'خطای دور قبلی' : 'آخرین خطای ثبت‌شده'}</strong>
            <p>${errors(h.error)} <span class="muted">· ${at(h.updatedAt)}</span></p>
            ${c.updatedAt && Date.parse(c.updatedAt) > Date.parse(h.updatedAt)
              ? '<p class="muted">پس از این خطا یک جمع‌آوری موفق ثبت شده است.</p>' : ''}</div>` : '';
          el('root').innerHTML = `
          <section class="hero card">
            <div class="section"><div><h2>دور آزمون</h2><p class="muted">${stageTitle}</p></div>
              ${w.running ? badge('در حال اجرا', 'ok') : errorAfterCollection ? badge('متوقف پس از خطا', 'warn') : badge('آمادهٔ اجرای بعدی', '')}</div>
            ${showTest || total != null ? `
            <div class="progress-label"><strong>${fa(done)} <small>آزمون از ${fa(total)}</small></strong><b>${percent === null ? '—' : fa(percent) + '٪'}</b></div>
            <progress max="100" ${percent === null ? '' : 'value="' + percent + '"'} aria-label="پیشرفت آزمون"></progress>
            <div class="metrics">${metric('سالم', fa(showTest ? phase.healthy : p.healthy))}${metric('ناموفق', fa(showTest ? phase.failed : p.failed))}${metric('باقی‌مانده', fa(Math.max(0, total-handled)))}</div>
            ` : live && stageTally(phase) ? `<p>${stageTally(phase)}</p>` : ''}
            ${w.running ? '<p class="muted">بازسازی تا پایان دور فعال غیرفعال است.</p>' : ''}
            ${showTest && skipped > 0 ? `<p class="muted">${fa(skipped)} ورودی بدون آزمون اتصال کنار گذاشته شد.</p>` : ''}
            ${live ? `<p class="muted">آخرین نشانهٔ اجرای پردازش · ${at(run.heartbeatAt)}</p>` : ''}
            <p class="muted">آخرین ذخیرهٔ پیشرفت · ${at(p.checkpointWriteAt)} ${w.parallelism ? '· تا ' + fa(w.parallelism) + ' آزمون اتصال و ' + fa(w.downloadParallelism) + ' دانلود هم‌زمان' : ''}</p>
          </section>
          <section class="card"><div class="section"><div><h2>لاگ زندهٔ دور</h2><p class="muted">آخرین ۳۰ رویداد · دریافت دوباره هر ۵ ثانیه</p></div>
            ${live ? badge('زنده', 'ok') : badge('آخرین رویدادهای ثبت‌شده', '')}</div>
            ${events.length ? `<ol class="run-events">${events.map(e => `<li><strong>${phaseName(e.phase)}</strong> <span class="muted">${at(e.at)} ${stageTally(e)}</span></li>`).join('')}</ol>`
              : '<p class="muted">هنوز رویدادی ثبت نشده. یک دور قدیمی ممکن است بدون لاگ مرحله‌ای ادامه داشته باشد.</p>'}</section>
          ${lastError}
          <div class="grid">
            <section class="card"><div class="section"><h2>جمع‌آوری منابع</h2>${c.updatedAt ? badge('دریافت شده', 'ok') : badge('در انتظار داده', 'warn')}</div>
              <div class="metrics">${metric('کانفیگ یکتا', fa(c.unique))}${metric('منابع پاسخ‌داده', c.sources == null ? '—' : fa(c.completedSources) + ' / ' + fa(c.sources))}</div>
              <dl><dt>آخرین دریافت موفق</dt><dd>${at(c.updatedAt)}</dd><dt>موعد جمع‌آوری تازه</dt><dd>${nextRefresh(c.nextRefreshAt,d.now)}</dd>
              <dt>فاصلهٔ تنظیم‌شدهٔ جمع‌آوری</dt><dd>${fa(c.ttlHours)} ساعت</dd></dl>
            </section>
            <section class="card"><div class="section"><h2>ساب عمومی</h2>${badge(githubLabel, githubAvailable ? 'ok' : 'warn')}</div>
              <div class="metrics">${metric('کانفیگ منتشرشده', fa(github?.selected))}${metric('میانگین پینگ', github?.averageMs == null ? '—' : fa(github.averageMs) + ' ms')}</div>
              <dl><dt>زمان تست نسخهٔ منتشرشده</dt><dd>${at(github?.checkedAt)}</dd><dt>فاصلهٔ هدف آزمون</dt><dd>${b.intervalMinutes == null ? '—' : duration(b.intervalMinutes)}</dd></dl>
            </section>
            <section class="card"><div class="section"><h2>آخرین نتیجهٔ چکر</h2>
              ${!b.checkedAt ? badge('در انتظار اولین نتیجه', 'warn') : b.selected === 0 ? badge('خروجی صفر · ساب حفظ می‌شود', 'warn') : badge('نتیجهٔ ثبت‌شده', '')}</div>
              <div class="metrics">${metric('آزمون‌شده',fa(b.tested))}${metric('زیر ۵۰۰ ms',fa(b.belowThreshold))}${metric('منتخب',fa(b.selected))}</div>
              <p class="muted">زمان پایان · ${at(b.checkedAt)} ${b.checkedAt && b.selected > 0 ? '· بدون سرعت ثبت‌شده: ' + fa(b.pingOnly) : ''}</p>
            </section>
            <section class="card"><div class="section"><h2>پایگاه کشورها</h2>${g.ready ? badge('آماده', 'ok') : badge('در دسترس نیست', 'warn')}</div>
              <dl><dt>آخرین به‌روزرسانی GeoIP</dt><dd>${at(g.updatedAt)}</dd></dl>
            </section>
          </div>
          <section class="card history"><div class="section"><div><h2>تاریخچهٔ نتایج آزمون</h2><p class="muted">خروجی محلی هر دور، پیش از بررسی انتشار در گیت‌هاب</p></div></div>
          ${d.history.length ? `<div class="scroll"><table><thead><tr><th>پایان آزمون</th><th>منتخب</th><th>میانگین پینگ</th><th>نرخ موفقیت</th></tr></thead><tbody>
            ${d.history.slice(-12).reverse().map(v=>`<tr><td>${at(v.checkedAt)}</td><td>${fa(v.selected)}</td><td>${v.averageMs == null ? '—' : fa(v.averageMs) + ' ms'}</td><td>${fa(v.successRate * 100)}٪</td></tr>`).join('')}
            </tbody></table></div>` : '<p class="muted">هنوز نتیجه‌ای ثبت نشده است.</p>'}</section>`;
          el('root').setAttribute('aria-busy','false');
        }
        async function read(url) {
          const r = await fetch(url, { signal: AbortSignal.timeout(8000), referrerPolicy: 'no-referrer' });
          if (!r.ok) throw new Error('status');
          return r.json();
        }
        async function refresh() {
          if (busy) return;
          busy = true;
          try {
            const updateGitHub = Date.now() - githubChecked >= 60000;
            const [live, published] = await Promise.allSettled([read(statusPath),
              updateGitHub ? read(repoStats) : Promise.resolve(github)]);
            if (updateGitHub) {
              githubChecked = Date.now();
              githubAvailable = published.status === 'fulfilled' && Number.isInteger(published.value?.selected);
              if (githubAvailable) github = published.value;
            }
            if (live.status === 'fulfilled') dashboard = live.value;
            if (dashboard) render(dashboard, live.status === 'fulfilled');
            el('sync').textContent = live.status === 'fulfilled' ? 'آخرین دریافت وضعیت · ' + at(dashboard.now)
              : dashboard ? 'دریافت تازه ناموفق بود. آخرین وضعیت دریافت‌شده نمایش داده می‌شود.'
              : 'دریافت وضعیت ناموفق بود. دوباره تلاش می‌شود.';
          } finally { busy = false; }
        }
        const modal = el('rebuild-dialog');
        const keyField = el('rebuild-key');
        const message = el('rebuild-message');
        el('rebuild-open').onclick = () => modal.showModal();
        el('rebuild-cancel').onclick = () => modal.close();
        modal.addEventListener('close', () => { keyField.value = ''; });
        el('rebuild-form').onsubmit = async event => {
          event.preventDefault();
          const key = keyField.value.trim();
          keyField.value = '';
          modal.close();
          const button = el('rebuild-open');
          submitting = true;
          button.disabled = true;
          message.hidden = false;
          message.textContent = 'در حال ارسال درخواست بازسازی…';
          try {
            const response = await fetch('/healch/rebuild/' + statusCode, {
              method: 'POST', headers: { Authorization: 'Bearer ' + key },
              signal: AbortSignal.timeout(8000), referrerPolicy: 'no-referrer'
            });
            message.textContent = response.status === 202 ? 'درخواست بازسازی پذیرفته شد. پس از شروع پردازش، مرحله در همین صفحه نمایش داده می‌شود.'
              : response.status === 409 ? 'یک دور فعال است. پس از پایان آن می‌توانید بازسازی کنید.'
              : response.status === 403 ? 'کلید اجرای چکر تأیید نشد.'
              : 'شروع بازسازی ممکن نشد. وضعیت دور را بررسی کنید.';
          } catch {
            message.textContent = 'پاسخ درخواست دریافت نشد. پیش از تلاش دوباره وضعیت دور را بررسی کنید.';
          } finally {
            submitting = false;
            button.disabled = !!dashboard?.worker.running;
            refresh();
          }
        };
        refresh();
        setInterval(refresh, 5000);
        </script>
        """);

    public static async Task<object> BuildDataAsync(string data, CancellationToken token)
    {
        var health = await ReadAsync<RunHealth>(data, CloudRun.HealthFile, token);
        var publication = await ReadAsync<Publication>(data, CloudRun.SnapshotFile, token);
        var liveRun = await ReadAsync<RunJournalState>(data, RunJournal.FileName, token);
        var collection = await ReadAsync<CollectionCache>(data, CloudRun.CollectionCacheFile, token);
        var running = WorkerRunning(data);
        var fingerprints = (running ? [] : collection?.Raw ?? [])
            .Select(raw => CloudSources.Parse(raw, "status"))
            .OfType<Dicode.ConfigChecker.Core.Candidate>()
            .Select(CloudSources.Fingerprint)
            .ToHashSet(StringComparer.Ordinal);
        var checkpointPath = Path.Combine(data, CloudRun.CheckpointFile);
        var checkpoint = running
            ? (Healthy: 0, Failed: 0, Tested: 0, UpdatedAt: (string?)null,
                WriteAt: File.Exists(checkpointPath) ? File.GetLastWriteTimeUtc(checkpointPath) : (DateTimeOffset?)null)
            : await ReadCheckpointSummaryAsync(data, fingerprints, token);
        var now = DateTimeOffset.UtcNow;
        var ttlHours = double.TryParse(Environment.GetEnvironmentVariable("DICODE_COLLECTION_TTL_HOURS"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 12;
        if (!double.IsFinite(ttlHours) || ttlHours < 0 || ttlHours > 8760) ttlHours = 12;
        var settingsFile = Environment.GetEnvironmentVariable("DICODE_SETTINGS")
            ?? Path.Combine(AppContext.BaseDirectory, "sources.json");
        var settings = await ReadAsync<SourceSettings>(Path.GetDirectoryName(Path.GetFullPath(settingsFile))!,
            Path.GetFileName(settingsFile), token);
        var collectionUpdated = collection?.UpdatedAt;
        var csvPath = Path.Combine(data, "country.csv");
        var geoReady = File.Exists(csvPath);
        var geoAge = geoReady ? (now - File.GetLastWriteTimeUtc(csvPath)).TotalHours : 0;
        return new
        {
            now,
            liveRun,
            worker = new { running, settings?.Parallelism, downloadParallelism = settings is null ? (int?)null : Math.Min(4, settings.Parallelism) },
            health = new { health?.UpdatedAt, health?.Error },
            progress = new
            {
                healthy = checkpoint.Healthy,
                failed = checkpoint.Failed,
                tested = checkpoint.Tested,
                total = collection is null || running ? (int?)null : fingerprints.Count,
                checkpointWriteAt = checkpoint.WriteAt
            },
            collection = new
            {
                collection?.UpdatedAt,
                collection?.Unique,
                collection?.Sources,
                collection?.CompletedSources,
                ttlHours,
                nextRefreshAt = collectionUpdated.HasValue ? collectionUpdated.Value.AddHours(ttlHours) : (DateTimeOffset?)null
            },
            publication = new
            {
                checkedAt = publication?.Stats.CheckedAt,
                intervalMinutes = settings?.IntervalMinutes ?? publication?.Stats.IntervalMinutes,
                selected = publication?.Stats.Selected,
                tested = publication?.Stats.Tested,
                belowThreshold = publication?.Stats.BelowThreshold,
                pingOnly = publication?.Report.Count(row => row.DownloadMbps is null)
            },
            geoip = new { ready = geoReady, updatedAt = geoReady ? File.GetLastWriteTimeUtc(csvPath) : (DateTimeOffset?)null, ageHours = geoAge },
            history = publication?.History ?? []
        };
    }

    private static async Task<(int Healthy, int Failed, int Tested, string? UpdatedAt, DateTimeOffset? WriteAt)> ReadCheckpointSummaryAsync(string data, HashSet<string> candidates, CancellationToken token)
    {
        var file = Path.Combine(data, CloudRun.CheckpointFile);
        var writeAt = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : (DateTimeOffset?)null;
        int healthy = 0, failed = 0;
        string? updatedAt = null;
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = document.RootElement;
            if (root.TryGetProperty("updatedAt", out var updated)) updatedAt = updated.GetString();
            if (root.TryGetProperty("healthy", out var healthyNode)) healthy = healthyNode.ValueKind == JsonValueKind.Object ? CountMatching(healthyNode, candidates) : 0;
            if (root.TryGetProperty("failed", out var failedNode)) failed = failedNode.ValueKind == JsonValueKind.Object ? CountMatching(failedNode, candidates) : 0;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { }
        return (healthy, failed, healthy + failed, updatedAt, writeAt);
    }

    private static int CountMatching(JsonElement element, HashSet<string> candidates)
    {
        var count = 0;
        foreach (var property in element.EnumerateObject())
            if (candidates.Contains(property.Name)) count++;
        return count;
    }

    private static async Task<T?> ReadAsync<T>(string data, string name, CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(Path.Combine(data, name), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, true);
            return await JsonSerializer.DeserializeAsync<T>(stream, CloudRun.Json, token);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        catch (JsonException) { return default; }
    }

    private static bool WorkerRunning(string data)
    {
        Directory.CreateDirectory(data);
        try
        {
            using var probe = new FileStream(Path.Combine(data, ".lock"), FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string WrapPage(string body) => """
        <!DOCTYPE html>
        <html lang="fa" dir="rtl">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow">
        <title>وضعیت چکر دیکُد</title>
        <style>
          @font-face { font-family: Vazirmatn; src: url('/healch/vazirmatn.ttf') format('truetype'); font-display: swap; }
          :root { color-scheme: dark; --bg: #0c1119; --surface: #141d29; --border: #2b3b4e;
                  --text: #eff5fb; --muted: #a9bacb; --accent: #6ae5cc; --warn: #ffd091; }
          @media (prefers-color-scheme: light) {
            :root { color-scheme: light; --bg: #edf4f7; --surface: #fff; --border: #c6d6df;
                    --text: #182b3e; --muted: #436075; --accent: #006c5b; --warn: #874700; }
          }
          * { box-sizing: border-box; }
          body { margin: 0; padding: 28px clamp(14px, 4vw, 42px); background: var(--bg); color: var(--text);
                 font: 1rem/1.65 Vazirmatn, Tahoma, 'Segoe UI', sans-serif; }
          main { max-width: 1030px; margin: auto; }
          .mast, .brand, .section, .progress-label { display: flex; align-items: center; gap: 12px; }
          .mast, .section, .progress-label { justify-content: space-between; flex-wrap: wrap; }
          .brand { min-width: 0; }
          .mark { width: 44px; height: 44px; border: 1px solid var(--border); border-radius: 14px; display: grid;
                  place-items: center; font: 700 1.3rem system-ui; color: var(--accent); background: var(--surface); }
          h1, h2, p { margin: 0; }
          h1 { font-size: 1.6rem; } h2 { font-size: 1.12rem; }
          .muted, dt, .metric span, small { color: var(--muted); font-size: .85rem; }
          #sync { margin: 1.45rem 0 .65rem; }
          .card, .notice { border: 1px solid var(--border); border-radius: 8px; padding: clamp(14px, 3vw, 24px); background: var(--surface); }
          .hero { border-block-start: 2px solid var(--accent); }
          .notice { margin-top: 12px; border-inline-start: 3px solid var(--warn); }
          .notice strong, .warn { color: var(--warn); }
          .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 350px), 1fr)); gap: 12px; margin: 12px 0; }
          .metrics { display: flex; flex-wrap: wrap; gap: 8px; margin: 14px 0; }
          .metric { flex: 1 1 100px; padding: 8px 11px; border-inline-start: 1px solid var(--border); }
          .metric strong { display: block; font-size: 1.2rem; }
          .progress-label { margin-top: 16px; }
          .progress-label strong { font-size: 1.55rem; }
          .progress-label b, .ok, a { color: var(--accent); }
          progress { width: 100%; height: 12px; accent-color: var(--accent); }
          .badge, .action { padding: 5px 10px; border: 1px solid var(--border); border-radius: 6px;
                            font-size: .82rem; text-decoration: none; }
          dl { display: grid; grid-template-columns: minmax(0, .9fr) minmax(0, 1fr); gap: 6px 12px; }
          dd { margin: 0; font-size: .88rem; }
          .scroll { overflow-x: auto; }
          table { width: 100%; border-collapse: collapse; font-size: .86rem; white-space: nowrap; margin-top: 12px; }
          th, td { padding: 9px 10px; border-bottom: 1px solid var(--border); text-align: start; }
          th { color: var(--muted); }
          .actions { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
          .actions .action { width: auto; min-height: 36px; display: inline-flex; align-items: center; gap: 7px; }
          .action:disabled { opacity: .46; cursor: default; }
          .action:focus-visible, input:focus-visible { outline: 2px solid var(--accent); outline-offset: 3px; }
          .icon { display: inline-block; position: relative; flex: none; width: 14px; height: 14px; color: var(--accent); }
          .icon::before, .icon::after { content: ''; position: absolute; }
          .mark.icon { width: 34px; height: 34px; border-radius: 7px; }
          .icon-pulse::before { inset: 12px 7px 11px; border-block-end: 1px solid; transform: skewY(-32deg); }
          .icon-pulse::after { inset: 8px 14px 8px; border-inline-end: 1px solid; transform: skewX(-20deg); }
          .icon-refresh::before { inset: 1px; border: 1px solid; border-inline-end-color: transparent; border-radius: 50%; }
          .icon-refresh::after { inset: 0 0 auto auto; width: 4px; height: 4px; border-inline-start: 1px solid; border-block-end: 1px solid; transform: rotate(12deg); }
          .icon-link::before { inset: 4px 3px 1px 1px; border: 1px solid; border-radius: 2px; }
          .icon-link::after { inset: 1px 1px auto auto; width: 5px; height: 5px; border-block-start: 1px solid; border-inline-start: 1px solid; box-shadow: 1px -1px var(--surface); }
          dialog { width: min(390px, calc(100vw - 28px)); color: var(--text); background: var(--surface);
                   border: 1px solid var(--border); padding: 22px; border-radius: 8px; }
          dialog::backdrop { background: rgb(5 10 16 / .64); }
          dialog label { display: block; margin-top: 12px; }
          footer { margin-top: 14px; text-align: center; }
          .login { max-width: 400px; margin: 10vh auto; }
          input, button { width: 100%; padding: 10px 12px; border: 1px solid var(--border); border-radius: 10px; font: inherit; }
          input { margin: 10px 0; background: var(--bg); color: var(--text); }
          button { background: var(--surface); color: var(--accent); cursor: pointer; font-weight: 700; }
        </style>
        </head>
        <body><main>
        """ + body + """
        </main></body></html>
        """;
}
