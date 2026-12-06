using System.Text.Json;

internal static class StatusPage
{
    private const string DashboardToken = "__CODE__";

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

    public static string DashboardHtml(string code) => WrapPage(
        """
        <div id="root"><p class="muted">در حال بارگذاری…</p></div>
        <script>
        const code = "__CODE__";
        const el = id => document.getElementById(id);
        function fa(n) { return (n ?? 0).toLocaleString('fa-IR'); }
        function tehran(iso) {
          if (!iso) return '—';
          return new Date(iso).toLocaleString('fa-IR', { timeZone: 'Asia/Tehran', dateStyle: 'short', timeStyle: 'medium' });
        }
        function since(iso) {
          if (!iso) return '—';
          const s = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
          if (s < 90) return 'همین الان';
          if (s < 3600) return Math.floor(s / 60) + ' دقیقه پیش';
          if (s < 86400) return Math.floor(s / 3600) + ' ساعت پیش';
          return Math.floor(s / 86400) + ' روز پیش';
        }
        function dot(ok) { return ok ? '<span class="ok">●</span>' : '<span class="bad">●</span>'; }
        async function refresh() {
          try {
            const r = await fetch('/healch/data/' + encodeURIComponent(code), { cache: 'no-store' });
            if (!r.ok) throw 0;
            const d = await r.json();
            const serviceOk = !d.health.error;
            const tested = d.progress.tested, total = d.progress.total;
            const percent = total > 0 ? Math.min(100, tested * 100 / total) : 0;
            el('root').innerHTML = `
            <h1><span class="${serviceOk ? 'ok' : 'bad'}">●</span> سرویس ${serviceOk ? 'سالم است' : 'دارای خطا'}</h1>
            <p class="muted">${serviceOk ? 'دور آزمون به‌طور عادی در جریان است.' : 'آخرین خطا: ' + d.health.error + ' — ' + tehran(d.health.updatedAt)}</p>
            <div class="grid">
              <div class="card">
                <h2>پیشرفت تست</h2>
                <div class="bar"><div class="fill" style="width:${percent.toFixed(1)}%"></div></div>
                <p class="big">${fa(tested)} <span class="muted">از ${fa(total)}</span> <span class="pct">(${percent.toFixed(1)}٪)</span></p>
                <p>${dot(true)} سالم: <b>${fa(d.progress.healthy)}</b> &nbsp; ${dot(false)} مرد: <b>${fa(d.progress.failed)}</b></p>
                <p class="muted">آخرین نوشتن چک‌پوینت: ${since(d.progress.checkpointWriteAt)}</p>
              </div>
              <div class="card">
                <h2>دور آزمون</h2>
                <p>${d.worker.running ? '<span class="ok">●</span> در حال اجرا' : '<span class="muted">●</span> در این لحظه دور فعالی نیست'}</p>
                <p class="muted">زمان‌بندی: دور آزمون هر ساعت — جمع‌آوری تازه هر ${d.collection.ttlHours} ساعت</p>
                <p class="muted">جمع‌آوری بعدی تا: ${since(d.collection.nextRefreshAt)}</p>
              </div>
              <div class="card">
                <h2>جمع‌آوری کانفیگ از تلگرام</h2>
                <p>آخرین جمع‌آوری: <b>${since(d.collection.updatedAt)}</b> (${tehran(d.collection.updatedAt)})</p>
                <p>${fa(d.collection.unique)} کانفیگ یکتا از ${fa(d.collection.sources)} منبع (تکمیل‌شده: ${fa(d.collection.completedSources)})</p>
              </div>
              <div class="card">
                <h2>انتشار ساب</h2>
                <p>${d.publication.stale ? '<span class="bad">●</span> قدیمی' : '<span class="ok">●</span> به‌روز'}</p>
                <p>آخرین انتشار: <b>${since(d.publication.checkedAt)}</b> — منتخب: <b>${fa(d.publication.selected)}</b> کانفیگ</p>
                <p class="muted">آزمون‌شدهٔ دور انتشار: ${fa(d.publication.tested)} — سالم: ${fa(d.publication.healthy)} — زیر ${'۵۰۰'}ms: ${fa(d.publication.belowThreshold)}</p>
                <p><a href="${d.publication.subscriptionUrl}" target="_blank" rel="noopener">لینک ساب (sub.txt) ↗</a></p>
              </div>
              <div class="card">
                <h2>پایگاه کشورها (GeoIP)</h2>
                <p>${d.geoip.ready ? '<span class="ok">●</span> آماده' : '<span class="bad">●</span> در دسترس نیست'}</p>
                <p class="muted">${d.geoip.ready ? 'بروزرسانی: ' + since(d.geoip.updatedAt) + ' (' + d.geoip.ageHours.toFixed(1) + ' ساعت)' : '—'}</p>
              </div>
              <div class="card wide">
                <h2>تاریخچهٔ انتشار</h2>
                <table>
                  <tr><th>زمان</th><th>منتخب</th><th>میانگین تأخیر</th><th>نرخ موفقیت</th></tr>
                  ${d.history.slice(-12).reverse().map(h =>
                    `<tr><td>${tehran(h.checkedAt)}</td><td>${fa(h.selected)}</td><td>${h.averageMs == null ? '—' : fa(Math.round(h.averageMs)) + ' ms'}</td><td>${(h.successRate * 100).toFixed(0)}٪</td></tr>`).join('')}
                </table>
              </div>
            </div>
            <p class="foot muted">به‌روزرسانی خودکار هر ۱۵ ثانیه — زمان‌ها به وقت تهران</p>`;
          } catch (e) {
            el('root').innerHTML = '<p class="bad">دریافت وضعیت ناموفق بود.</p>';
          }
        }
        refresh();
        setInterval(refresh, 15000);
        </script>
        """).Replace(DashboardToken, code);

    public static async Task<object> BuildDataAsync(string data, CancellationToken token)
    {
        var health = await ReadAsync<RunHealth>(data, CloudRun.HealthFile, token);
        var publication = await ReadAsync<Publication>(data, CloudRun.SnapshotFile, token);
        var collection = await ReadAsync<CollectionCache>(data, CloudRun.CollectionCacheFile, token);
        var checkpoint = await ReadCheckpointSummaryAsync(data, token);
        var running = WorkerRunning(data);
        var now = DateTimeOffset.UtcNow;
        var ttlHours = double.TryParse(Environment.GetEnvironmentVariable("DICODE_COLLECTION_TTL_HOURS"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 12;
        var collectionUpdated = collection?.UpdatedAt;
        var csvPath = Path.Combine(data, "country.csv");
        var geoReady = File.Exists(csvPath);
        var geoAge = geoReady ? (now - File.GetLastWriteTimeUtc(csvPath)).TotalHours : 0;
        var stale = publication is null || publication.Stats.NextCheckAt.AddMinutes(15) < now
            || (health is { Error: not null } && health.UpdatedAt >= publication.Stats.CheckedAt);
        return new
        {
            now,
            tehran = ToTehran(now),
            worker = new { running },
            health = new { health?.UpdatedAt, health?.Error },
            progress = new
            {
                healthy = checkpoint.Healthy,
                failed = checkpoint.Failed,
                tested = checkpoint.Tested,
                total = collection?.Unique ?? checkpoint.Tested,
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
                nextCheckAt = publication?.Stats.NextCheckAt,
                selected = publication?.Stats.Selected ?? 0,
                tested = publication?.Stats.Tested ?? 0,
                healthy = publication?.Stats.Healthy ?? 0,
                belowThreshold = publication?.Stats.BelowThreshold ?? 0,
                collected = publication?.Stats.Collected ?? 0,
                eligible = publication?.Stats.Eligible ?? 0,
                successRate = publication?.Stats.SuccessRate,
                stale,
                subscriptionUrl = "https://raw.githubusercontent.com/mcodersir/DicodeConfigChecker/refs/heads/main/sub.txt"
            },
            geoip = new { ready = geoReady, updatedAt = geoReady ? File.GetLastWriteTimeUtc(csvPath) : (DateTimeOffset?)null, ageHours = geoAge },
            history = publication?.History ?? []
        };
    }

    private static async Task<(int Healthy, int Failed, int Tested, string? UpdatedAt, DateTimeOffset? WriteAt)> ReadCheckpointSummaryAsync(string data, CancellationToken token)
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
            if (root.TryGetProperty("healthy", out var healthyNode)) healthy = healthyNode.ValueKind == JsonValueKind.Object ? CountProperties(healthyNode) : 0;
            if (root.TryGetProperty("failed", out var failedNode)) failed = failedNode.ValueKind == JsonValueKind.Object ? CountProperties(failedNode) : 0;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { }
        return (healthy, failed, healthy + failed, updatedAt, writeAt);
    }

    private static int CountProperties(JsonElement element)
    {
        var count = 0;
        foreach (var _ in element.EnumerateObject()) count++;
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
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static object ToTehran(DateTimeOffset value)
    {
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran");
            return TimeZoneInfo.ConvertTime(value, zone);
        }
        catch (TimeZoneNotFoundException) { return value; }
        catch (InvalidTimeZoneException) { return value; }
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
          :root { color-scheme: dark; }
          * { box-sizing: border-box; }
          body { margin: 0; padding: 24px 16px; background: #0f1420; color: #e7edf5;
                 font-family: Vazirmatn, Tahoma, 'Segoe UI', sans-serif; }
          main { max-width: 940px; margin: 0 auto; }
          h1 { font-size: 1.35rem; margin: 0 0 6px; }
          h2 { font-size: 1.02rem; margin: 0 0 10px; color: #9fb3d1; }
          .card { background: #171e2c; border: 1px solid #232d40; border-radius: 14px; padding: 16px 18px; margin: 12px 0; }
          .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 12px; }
          .grid .card { margin: 0; }
          .card.wide { grid-column: 1 / -1; }
          .muted { color: #8494ad; font-size: .9rem; }
          .big { font-size: 1.5rem; margin: 10px 0 6px; }
          .pct { color: #8494ad; font-size: 1rem; }
          .ok { color: #34d399; } .bad { color: #f87171; }
          .bar { height: 10px; background: #232d40; border-radius: 6px; overflow: hidden; margin: 12px 0 4px; }
          .fill { height: 100%; background: linear-gradient(90deg, #2dd4bf, #34d399); }
          input { width: 100%; padding: 11px 14px; border-radius: 10px; border: 1px solid #2c3850;
                  background: #0f1420; color: #e7edf5; font-size: 1rem; margin: 10px 0; }
          button { width: 100%; padding: 11px 14px; border-radius: 10px; border: 0; cursor: pointer;
                   background: #2dd4bf; color: #06241f; font-size: 1rem; font-weight: 700; }
          table { width: 100%; border-collapse: collapse; font-size: .9rem; }
          th, td { text-align: right; padding: 7px 8px; border-bottom: 1px solid #232d40; }
          th { color: #8494ad; font-weight: 600; }
          a { color: #2dd4bf; text-decoration: none; }
          .foot { text-align: center; }
        </style>
        </head>
        <body><main>
        """ + body + """
        </main></body></html>
        """;
}
