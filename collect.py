"""Collect closed Warframe.market transactions for arcane and relic variants."""
import argparse
import datetime as dt
from decimal import Decimal
import http.client
import json
import os
from pathlib import Path
import tempfile
import time
from urllib.parse import quote

HOST = "api.warframe.market"
HEADERS = {
    "User-Agent": "WFInfo-Linux/market-data (+https://github.com/wuuthradd/WFInfo-Linux)",
    "Accept": "application/json",
    "Platform": "pc",
    "Crossplay": "true",
    "Language": "en",
}
INTERVAL = 0.34  # No more than three starts in any rolling second.


class Market:
    def __init__(self):
        self.connection = http.client.HTTPSConnection(HOST, timeout=30)
        self.last_start = None

    def get(self, path):
        if self.last_start is not None:
            time.sleep(max(0, INTERVAL - (time.monotonic() - self.last_start)))
        self.last_start = time.monotonic()
        self.connection.request("GET", path, headers=HEADERS)
        response = self.connection.getresponse()
        if response.status != 200:
            # Stop this run, including on 429/403/509. No subsequent request
            # before Retry-After, no alternate endpoint or proxy.
            raise RuntimeError(
                f"HTTP {response.status} {path}; Retry-After={response.getheader('Retry-After')!r}"
            )
        return json.loads(response.read())


def variants(item):
    tags = item["tags"]
    if "arcane_enhancement" in tags:
        rank = item.get("maxRank")
        if type(rank) is not int or rank < 0:
            raise ValueError(f"Invalid arcane maximum rank: {item['slug']}")
        return "arcane", sorted({0, rank})
    if "relic" in tags:
        subtypes = item["subtypes"]
        if not subtypes or len(set(subtypes)) != len(subtypes):
            raise ValueError(f"Invalid relic refinements: {item['slug']}")
        return "relic", subtypes
    return None


def summarize(item, payload):
    kind, wanted = variants(item)
    groups = {}
    rows = payload["payload"]["statistics_closed"]["48hours"]
    if not isinstance(rows, list):
        raise ValueError("Invalid closed statistics")
    for row in rows:
        variant = row.get("mod_rank" if kind == "arcane" else "subtype")
        if variant not in wanted:
            # Intermediate arcane ranks are outside the requested scope.
            if kind == "arcane" and type(variant) is int and 0 <= variant <= item["maxRank"]:
                continue
            raise ValueError(f"Unexpected variant: {item['slug']} {variant!r}")
        volume = row["volume"]
        if type(volume) is not int or volume < 0:
            raise ValueError("Invalid volume")
        if not volume:
            continue
        price = Decimal(str(row["wa_price"]))
        if not price.is_finite() or price <= 0:
            raise ValueError("Invalid weighted price")
        stamp = dt.datetime.fromisoformat(row["datetime"].replace("Z", "+00:00"))
        if stamp.tzinfo is None:
            raise ValueError("Missing timezone")
        total, value, latest = groups.get(variant, (0, Decimal(0), stamp))
        groups[variant] = (total + volume, value + volume * price, max(latest, stamp))
    return [
        {
            "variant": variant,
            "average48h": float(round(groups[variant][1] / groups[variant][0], 6)),
            "volume48h": groups[variant][0],
            "latestBucket": groups[variant][2].astimezone(dt.timezone.utc).isoformat(),
        }
        for variant in wanted if variant in groups
    ]


def collect(get):
    catalog = get("/v2/items")["data"]
    if not isinstance(catalog, list) or not catalog:
        raise ValueError("Empty or malformed catalogue")
    selected = {}
    for item in catalog:
        if variants(item) is not None:
            slug = item["slug"]
            if slug in selected or not slug:
                raise ValueError("Duplicate or missing slug")
            selected[slug] = item
    if not any("arcane_enhancement" in x["tags"] for x in selected.values()) or not any(
        "relic" in x["tags"] for x in selected.values()
    ):
        raise ValueError("Catalogue incomplete: missing arcane or relic category")
    items = {}
    for slug, item in sorted(selected.items()):
        kind, wanted = variants(item)
        data = get(f"/v1/items/{quote(slug, safe='')}/statistics")
        items[slug] = {"kind": kind, "variants": summarize(item, data)}
    return {
        "schemaVersion": 1,
        "generatedAt": dt.datetime.now(dt.timezone.utc).isoformat(),
        "source": "warframe.market/v1/items/{slug}/statistics",
        "platform": "pc",
        "crossplay": True,
        "window": "48hours",
        "method": "sum(volume * wa_price) / sum(volume)",
        "items": items,
    }


def publish(output, get):
    # Construction/validation must complete before the existing file can change.
    result = collect(get)
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    fd, temp = tempfile.mkstemp(dir=output.parent, prefix=".prices-")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as stream:
            json.dump(result, stream, separators=(",", ":"), allow_nan=False)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temp, output)
    finally:
        if os.path.exists(temp):
            os.unlink(temp)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=Path("data/prices.json"))
    args = parser.parse_args()
    market = Market()
    try:
        result = publish(args.output, market.get)
        print(f"Published {len(result['items'])} items to {args.output}")
    finally:
        market.connection.close()


if __name__ == "__main__":
    main()
