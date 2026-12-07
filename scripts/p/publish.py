"""Validate one p cycle and prepare the five repository files."""
import argparse
import base64
import datetime as dt
import json
import math
import re
from pathlib import Path
from urllib.parse import unquote, urlsplit

PROTOCOLS = {"vless", "vmess", "trojan", "ss", "tuic", "hysteria2"}
FLAG = r"(?:🌐|[🇦-🇿]{2})"


def require(condition):
    if not condition:
        raise ValueError("Invalid publication")


def b64_decode(text):
    return base64.b64decode(text + "=" * (-len(text) % 4), altchars=b"-_", validate=True)


def decode_profile(line):
    if line.startswith("vmess://"):
        config = json.loads(b64_decode(line[8:]))
        require(isinstance(config, dict) and config.get("add") and config.get("id"))
        return "vmess", config.get("ps")
    uri = urlsplit(line)
    require(uri.netloc and uri.hostname and uri.fragment and not uri.path.startswith("//"))
    protocol = "hysteria2" if uri.scheme == "hy2" else uri.scheme
    require(protocol == "ss" or uri.username is not None)
    if uri.port is not None:
        require(0 < uri.port <= 65535)
    return protocol, unquote(uri.fragment, errors="strict")


def validate(bundle, now):
    stats = bundle["stats"]
    rows = bundle["report"]
    history = bundle["history"]
    subscription = bundle["subscription"]
    base64_text = bundle["subscriptionBase64"]
    require(isinstance(subscription, str) and "\r" not in subscription)
    require(not subscription or subscription.endswith("\n"))
    require(base64.b64encode(subscription.encode()).decode() == base64_text)
    lines = subscription.splitlines()
    require(1 <= len(lines) <= 20 and len(set(lines)) == len(rows) == len(lines) == stats["selected"])
    checked = dt.datetime.fromisoformat(stats["checkedAt"])
    next_check = dt.datetime.fromisoformat(stats["nextCheckAt"])
    require(checked <= now + dt.timedelta(minutes=3) and now <= next_check + dt.timedelta(minutes=15))
    require(dt.timedelta() < next_check - checked <= dt.timedelta(days=1))
    require(0 <= stats["selected"] <= stats["belowThreshold"] <= stats["healthy"] <= stats["tested"])
    require(stats["healthy"] + stats["failed"] == stats["tested"])
    require(stats["tested"] + stats["unresolvable"] == stats["eligible"] <= stats["collected"])

    last_speed = math.inf
    last_fallback_median = 0
    for index, (line, row) in enumerate(zip(lines, rows), 1):
        require(8 <= len(line) <= 8192 and not any(c.isspace() or ord(c) < 32 for c in line))
        protocol, name = decode_profile(line)
        require(protocol in PROTOCOLS and protocol == row["protocol"])
        require(name == row["name"] and re.fullmatch(rf"{FLAG} t\.me/dicodeir - {index}", name))
        country = row["country"]
        require(country is None or re.fullmatch(r"[A-Z]{2}", country))
        flag = "🌐" if country is None else "".join(chr(0x1F1E6 + ord(c) - ord("A")) for c in country)
        require(name == f"{flag} t.me/dicodeir - {index}")
        median = row["medianMs"]
        require(type(median) is int and median == row["finalMedianMs"] < 500 and median >= 1)
        require(row["attempts"] == 3 and row["successes"] in [2, 3] and row["finalSuccesses"] in [2, 3])
        speed = row["downloadMbps"]
        if speed is None:
            require(median >= last_fallback_median)
            last_fallback_median = median
        else:
            require(last_fallback_median == 0)
            require(type(speed) in (int, float) and math.isfinite(speed) and 0 < speed <= last_speed)
            last_speed = speed
    require(1 <= len(history) <= 96 and history[-1]["checkedAt"] == stats["checkedAt"])
    return {
        "sub.txt": subscription,
        "sub_base64.txt": base64_text + ("\n" if base64_text else ""),
        "report.json": public_rows(rows),
        "stats.json": public_stats(stats),
        "history.json": [{k: entry[k] for k in ("checkedAt", "selected", "averageMs", "successRate")} for entry in history],
    }


def public_rows(rows):
    keys = ("name", "protocol", "country", "medianMs", "averageMs", "spreadMs", "successes", "attempts",
            "finalMedianMs", "finalSuccesses", "downloadMbps")
    return [{key: row[key] for key in keys} for row in rows]


def public_stats(stats):
    keys = ("checkedAt", "collectedAt", "nextCheckAt", "runner", "collected", "sources", "completedSources",
            "tested", "healthy", "failed", "belowThreshold", "selected", "minimumMs", "maximumMs",
            "averageMs", "successRate", "xray", "singBox", "intervalMinutes", "eligible", "unresolvable")
    return {key: stats[key] for key in keys}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshot", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    require(args.snapshot.stat().st_size <= 1024 * 1024)
    output = validate(json.loads(args.snapshot.read_bytes()), dt.datetime.now(dt.timezone.utc))
    args.output.mkdir(parents=True, exist_ok=True)
    for name, value in output.items():
        content = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False, indent=2) + "\n"
        (args.output / name).write_bytes(content.encode("utf-8"))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, AttributeError):
        raise SystemExit("Snapshot validation failed.") from None
