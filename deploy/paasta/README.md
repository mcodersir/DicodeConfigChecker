# Dicode Cloud Config Checker

## Architecture and deployment

Paasta runs the .NET 8 headless checker and the dashboard. GitHub Actions
only validates and publishes files. The subscription address is
[the existing GitHub Raw URL](https://raw.githubusercontent.com/mcodersir/DicodeConfigChecker/refs/heads/main/sub.txt).

Build `deploy/paasta/Dockerfile` using the repository root as the build context
on Linux amd64. Use two isolated workloads with this image. The web workload
serves on port 8080 with `/healthz` and uses read-only access to the snapshot
volume. The Cron workload runs `dotnet /app/DicodeConfigChecker.Cloud.dll check`
(for platforms that override only Docker CMD, pass `check`) and has write
access to the snapshot volume. A writable snapshot volume cannot be shared
with the existing website. Ensure the provider supports both workloads
accessing the same volume or an equivalent isolated deployment before rollout.

Keep the production website origin and its existing mapping. Route
`p.dicode.ir` to the checker web service within the project after checking it
on a temporary HTTPS origin. Set `DICODE_PUBLIC_HOST` to enforce the assigned
host. Use a one-off job and inspect the resulting publication before enabling
the schedule. Verify actual TLS traffic for approved TCP and UDP fixtures from
Paasta. The sing-box process needs supported Linux route notifications. The
local sandbox may deny them even when the configuration passes `sing-box check`.

- Review cost coverage and Paasta's acceptable use policy before creating
  any workload. Paasta meters the actual runtime of Cron jobs.
- Keep the worker away from site credentials, data, services, metadata, private
  networks, and the publication key. Require platform-level egress enforcement,
  a distinct network boundary, and CPU and RAM limits. Allow DNS and the required
  public destinations, including UDP. Set `DICODE_ISOLATED_WORKER=1` on the Cron
  after enforcing these boundaries. It is an operator assertion about the
  environment. The checker also pins publicly resolved IPs and rejects denied
  ranges. Add any public IP ranges that belong to sensitive infrastructure to
  `blockedNetworks`.
- Mount `/data` for JSON snapshots. Optionally point `DICODE_DATA_DIR` to another
  absolute path. Mount the source settings as `DICODE_SETTINGS`, and populate
  `authorizedChannels` and `subscriptions` only with owner-approved public
  redistribution sources. Every public channel in `channels.txt` is considered
  for collection metrics. By default, the public channels in the repository list supply candidates.
  Set `useRepositoryChannels` to `false` to restrict selection to the explicit allowlist. Private, authenticated, or invite-only sources are excluded.
- The direct subscription from [barry-far/v2ray-config](https://github.com/barry-far/v2ray-config)
  uses its aggregate feed. Its supported profiles share the validation, deduplication
  and ranking pipeline with Telegram. The upstream project publishes the feed under
  its [MIT license](https://github.com/barry-far/v2ray-config/blob/main/LICENSE),
  copyright (c) 2025 barry-far.
- The public [MatinGhanbari/v2ray-configs](https://github.com/MatinGhanbari/v2ray-configs)
  V2Ray super-subscription is an additional candidate source, not a separate public
  output. Its supported entries pass the same checks before selection. See the upstream
  [MIT license](https://github.com/MatinGhanbari/v2ray-configs/blob/main/LICENSE).
- Provide a licensed local GeoIP country CSV via `DICODE_GEOIP_CSV`. One
  usable format is the free DB-IP Country Lite CSV with unquoted IPv4 and
  IPv6 ranges in the form `startIP,endIP,CC`. Apply its attribution terms when
  deployed. Unknown country displays 🌐. The country input is the exit IP
  returned through the validated tunnel.
- Configure Paasta Cron every six hours (`0 */6 * * *`) by default. Change
  `intervalMinutes` alongside the Paasta Cron configuration when changing the
  period. GitHub's publication polling runs every 15 minutes and can also be
  changed in the workflow. One-off Paasta runs and manual GitHub publication
  are independent.
- Set one random read-only `DICODE_READ_KEY` in the web workload and the matching
  GitHub Actions secret. The Cron worker needs neither this key nor a GitHub
  token. Verify `/api/publication` and the existing website. Set the GitHub repo
  Actions variable `DICODE_PUBLISH_ENABLED` to `false` when pausing publication. Publication
  runs on `main` and uses the built-in GitHub token. A rejected non-fast-forward
  update leaves the earlier files intact and can be retried.
- For event-driven publication, set the web workload secret
  `DICODE_PUBLISH_DISPATCH_TOKEN` to a fine-grained GitHub token restricted to
  `mcodersir/DicodeConfigChecker` with repository **Actions: Read and write**.
  The web workload dispatches the existing publishing workflow after a valid,
  non-empty cycle. It persists the last accepted cycle on `/data` and retries
  failed requests. The validation and write jobs still use GitHub Actions
  permissions. Keep this secret out of the Cron worker and repository files.
- The publication uses one JSON envelope produced via an atomic rename.
  A stale cycle returns HTTP 503 at the publication endpoint. A valid cycle
  with no eligible profiles can publish an empty subscription. If the
  subscription stays identical, GitHub does not add a periodic commit.
  The live dashboard still shows the latest telemetry read from Paasta.

Three measured HTTPS requests per candidate go through a dedicated SOCKS route.
Only a validated public exit address, distinct from the direct address, counts.
At least two successes with a stable exit are required in each round. The
finalists repeat all three requests independently and must stay below 500 ms
in both rounds. Every collected eligible candidate is checked, except those
whose endpoints fail public DNS/IP validation. A cycle that exceeds its runtime
budget does not replace the previous snapshot. Each finalist also downloads two
512 KiB HTTPS ranges through its test tunnel in sequence. Both must finish, and
the slower result must reach at least 0.5 Mbps. Finalists are ranked primarily by
median latency with download speed as the tiebreaker; the selected top 20 are
displayed in ascending order of final median.
The public report includes aggregate outcomes and per-selected metrics,
without server addresses, outbound credentials, or raw source content.

```sh
dotnet build src/DicodeConfigChecker.Cloud -c Release
dotnet run --project tests/DicodeConfigChecker.Cloud.Tests -c Release
python3 -m unittest discover -s scripts/p -p 'test_*.py'
```

For real core fixtures, pass the full directory that contains the verified
Linux core binaries to the test command after `--`. The Xray smoke test opens
a local SOCKS listener. The sing-box test validates its strict Hysteria2
configuration. On a suitable Linux host, run the full sing-box startup smoke
test with `DICODE_RUN_SINGBOX_INTEGRATION=1`. Production measurements from Paasta
describe that runner's routes and latency.

## راه‌اندازی فارسی

موتور .NET و داشبورد روی پاستاکلود اجرا می‌شوند. گیت‌هاب فقط خروجی معتبر
را از داشبورد می‌گیرد و با یک commit در همان ساب منتشر می‌کند.
داشبورد را ابتدا روی یک آدرس آزمایشی HTTPS بررسی کنید. سپس تنها
`p.dicode.ir` را به سرویس وب چکر نگاشت کنید تا مسیر فعلی سایت اصلی برقرار بماند.

1. Dockerfile این پوشه را با ریشهٔ مخزن به‌عنوان build context بسازید.
   وب‌سرویس پورت 8080 و مسیر سلامت `/healthz` دارد. Cron جداگانه فرمان
   `dotnet /app/DicodeConfigChecker.Cloud.dll check` را اجرا می‌کند.
2. پوشش هزینهٔ Cron و مجاز بودن این نوع تست را در پاستا بررسی کنید. محیط
   Cron باید شبکه و محدودیت CPU و RAM جدا داشته باشد. دسترسی به شبکهٔ
   داخلی، سرویس Metadata، سایت تولید و کلیدهای سایت را از سمت زیرساخت
   ببندید. پس از تأیید جداسازی، `DICODE_ISOLATED_WORKER=1` را برای موتور
   فعال کنید. بخش تست به TCP و UDP خروجی نیاز دارد.
3. پوشهٔ خروجی `/data` را با دسترسی نوشتن برای Cron و خواندن برای وب‌سرویس
   وصل کنید. منبع پیش‌فرض کانال‌های عمومی `channels.txt` است. منابع مجاز دیگر را در
   `sources.json` اضافه کنید. دادهٔ GeoIP را با ساختار `startIP,endIP,CC` و رعایت مجوز سازنده
   از طریق `DICODE_GEOIP_CSV` تنظیم کنید. کشور نامعلوم با 🌐 نمایش داده می‌شود.
4. زمان‌بندی پیش‌فرض یک ساعت است. برای تغییر دوره، `intervalMinutes`،
   زمان‌بندی Cron پاستا و در صورت نیاز زمان بررسی گیت‌هاب را هم‌زمان تنظیم
   کنید. یک Job آزمایشی اجرا کنید و داشبورد، سایت اصلی و خروجی کامل را
   بررسی کنید.
5. مقدار تصادفی `DICODE_READ_KEY` را فقط در وب‌سرویس و GitHub Actions
   Secrets ذخیره کنید. برای توقف انتشار، متغیر `DICODE_PUBLISH_ENABLED` را
   روی `false` بگذارید. موتور برای اجرای تست هیچ توکن گیت‌هابی لازم ندارد.

هنگام خرابی منبع تأییدشده یا زیرساخت، خروجی معتبر قبلی موقتاً حفظ می‌شود
و داشبورد وضعیت قدیمی را نشان می‌دهد. اگر یک دورهٔ معتبر واقعاً هیچ
کانفیگ واجد شرایطی پیدا نکند، اشتراک خالی منتشر می‌شود. عدد تأخیر از
موقعیت پاستاکلود اندازه‌گیری می‌شود و می‌تواند با اتصال کاربران متفاوت باشد.
