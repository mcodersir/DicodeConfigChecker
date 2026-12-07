import base64
import datetime as dt
import unittest

from publish import validate


class PublicationTest(unittest.TestCase):
    def setUp(self):
        self.now = dt.datetime.now(dt.timezone.utc)
        checked = (self.now - dt.timedelta(minutes=1)).isoformat()
        future = (self.now + dt.timedelta(minutes=45)).isoformat()
        self.bundle = {
            "stats": dict(checkedAt=checked, collectedAt=checked, nextCheckAt=future, runner="p",
                          collected=30, sources=1, completedSources=1, eligible=30, unresolvable=0, tested=30, healthy=21, failed=9,
                          belowThreshold=21, selected=1, minimumMs=40, maximumMs=40, averageMs=40, successRate=.7,
                          xray="Xray", singBox="sing-box", intervalMinutes=60),
            "report": [dict(name="🇩🇪 t.me/dicodeir - 1", protocol="vless", country="DE", medianMs=40, averageMs=42,
                            spreadMs=5, successes=3, attempts=3, finalMedianMs=40, finalSuccesses=2, downloadMbps=7.5)],
            "history": [dict(checkedAt=checked, selected=1, averageMs=40, successRate=.7)],
        }
        self.set_subscription("vless://id@example.org:443#%F0%9F%87%A9%F0%9F%87%AA%20t.me%2Fdicodeir%20-%201\n")

    def set_subscription(self, sub):
        self.bundle["subscription"] = sub
        self.bundle["subscriptionBase64"] = base64.b64encode(sub.encode()).decode()

    def test_valid(self):
        result = validate(self.bundle, self.now)
        self.assertEqual(len(result), 5)
        self.assertNotIn("example.org", str(result["report.json"]))

    def test_invalid_threshold(self):
        self.bundle["report"][0].update(medianMs=500, finalMedianMs=500)
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_slow_download_is_eligible(self):
        self.bundle["report"][0]["downloadMbps"] = 0.49
        validate(self.bundle, self.now)

    def test_rank_by_download_speed(self):
        self.bundle["stats"]["selected"] = 2
        first = self.bundle["report"][0]
        second = dict(first, name=first["name"].replace("- 1", "- 2"), medianMs=30, finalMedianMs=30,
                      downloadMbps=0.49)
        self.bundle["report"].append(second)
        line = self.bundle["subscription"]
        self.set_subscription(line + line.replace("example.org", "example.net").replace("-%201", "-%202"))
        validate(self.bundle, self.now)
        second["downloadMbps"] = 8.0
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_latency_fallback_after_measured_speeds(self):
        self.bundle["stats"]["selected"] = 3
        first = self.bundle["report"][0]
        self.bundle["report"].extend([
            dict(first, name=first["name"].replace("- 1", "- 2"), medianMs=30, finalMedianMs=30,
                 downloadMbps=None),
            dict(first, name=first["name"].replace("- 1", "- 3"), downloadMbps=None),
        ])
        line = self.bundle["subscription"]
        self.set_subscription(line + line.replace("example.org", "example.net").replace("-%201", "-%202")
                              + line.replace("example.org", "example.com").replace("-%201", "-%203"))
        validate(self.bundle, self.now)
        self.bundle["report"][2].update(medianMs=29, finalMedianMs=29)
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)
        self.bundle["report"][2].update(medianMs=40, finalMedianMs=40, downloadMbps=1.5)
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_missing_download(self):
        self.bundle["report"][0]["downloadMbps"] = 0
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_incomplete_coverage(self):
        self.bundle["stats"]["eligible"] = 31
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_invalid_numbering(self):
        self.set_subscription(self.bundle["subscription"].replace("-%201", "-%202"))
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_old_output(self):
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now + dt.timedelta(hours=2))

    def test_over_limit(self):
        self.bundle["stats"]["selected"] = 21
        self.bundle["report"] *= 21
        self.set_subscription(self.bundle["subscription"] * 21)
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)

    def test_empty_cannot_replace_subscription(self):
        self.bundle["stats"]["selected"] = 0
        self.bundle["report"] = []
        self.set_subscription("")
        with self.assertRaises(ValueError):
            validate(self.bundle, self.now)


if __name__ == "__main__":
    unittest.main()
