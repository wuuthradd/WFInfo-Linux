import json
from pathlib import Path
import tempfile
import unittest

from collect import publish, summarize

ARCANE = {"slug": "arcane_test", "tags": ["arcane_enhancement"], "maxRank": 5}
RELIC = {"slug": "lith_test_relic", "tags": ["relic"], "subtypes": ["intact", "exceptional", "flawless", "radiant"]}


def point(**values):
    return {"datetime": "2026-12-31T00:00:00+00:00", "volume": 2, "wa_price": 15, **values}


def payload(*rows):
    return {"payload": {"statistics_closed": {"48hours": list(rows)}}}


class CollectorTests(unittest.TestCase):
    def test_weighted_average_and_rank_scope(self):
        rows = summarize(ARCANE, payload(
            point(mod_rank=0, volume=2, wa_price=10, avg_price=999),
            point(mod_rank=0, volume=3, wa_price=20, avg_price=999),
            point(mod_rank=2), point(mod_rank=5)
        ))
        self.assertEqual([x["variant"] for x in rows], [0, 5])
        self.assertEqual(rows[0]["average48h"], 16)
        self.assertEqual(rows[0]["volume48h"], 5)

    def test_relic_all_refinements(self):
        rows = summarize(RELIC, payload(*(point(subtype=x) for x in RELIC["subtypes"])))
        self.assertEqual([x["variant"] for x in rows], RELIC["subtypes"])

    def test_no_sales(self):
        self.assertEqual(summarize(RELIC, payload()), [])
        self.assertEqual(summarize(ARCANE, payload(point(mod_rank=0, volume=0))), [])

    def test_bad_schema(self):
        with self.assertRaises(KeyError):
            summarize(ARCANE, payload({"mod_rank": 0, "volume": 1, "avg_price": 10}))
        with self.assertRaises(ValueError):
            summarize(RELIC, payload(point(subtype="invalid")))

    def test_successful_and_failed_publication(self):
        def get(path):
            if path == "/v2/items":
                return {"data": [ARCANE, RELIC, {"slug": "prime", "tags": ["prime"]}]}
            return payload(point(mod_rank=0)) if "arcane" in path else payload()
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "prices.json"
            publish(output, get)
            old = output.read_bytes()
            data = json.loads(old)
            self.assertEqual(set(data["items"]), {"arcane_test", "lith_test_relic"})
            self.assertEqual(data["items"]["lith_test_relic"]["variants"], [])
            def fail(path):
                if "lith" in path:
                    raise RuntimeError("HTTP 429 Retry-After=60")
                return get(path)
            with self.assertRaises(RuntimeError):
                publish(output, fail)
            self.assertEqual(output.read_bytes(), old)
            self.assertEqual(list(Path(directory).iterdir()), [output])


if __name__ == "__main__":
    unittest.main()
