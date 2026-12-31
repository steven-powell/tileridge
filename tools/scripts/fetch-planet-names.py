"""Builds the named-feature tables that TileRidge.Planets embeds.

The IAU Gazetteer of Planetary Nomenclature is the authority for every named feature on every
body, and the USGS publishes it as one shapefile per body. Its web pages answer a CSV request
with 24 MB of HTML, so there is no runtime feed worth having - and a planetarium wants the names
offline anyway. This runs once, by hand, when the nomenclature changes.

Run it from the repository root:

    python3 -I tools/scripts/fetch-planet-names.py

What it writes is a compact CSV per body under src/TileRidge.Planets/Data, embedded into the
package. Two things are done here rather than at runtime:

  * Longitude is turned from the gazetteer's 0..360 east into the -180..180 the map uses. Getting
    that backwards would put every label on the far side of the world, which is exactly the kind
    of fault that still looks plausible on screen.
  * Features are kept largest-first and capped, because a planetarium label is for recognising a
    place, not for cataloguing it. Mars alone has over two thousand named craters.
"""

import csv
import io
import os
import struct
import sys
import urllib.request
import zipfile

ROOT = "https://asc-planetarynames-data.s3.us-west-2.amazonaws.com"
AGENT = "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)"

# The bodies TileRidge.Planets has imagery for, by their gazetteer name.
BODIES = [
    "MERCURY", "VENUS", "MOON", "MARS", "PHOBOS",
    "VESTA", "CERES", "IO", "EUROPA", "GANYMEDE", "TITAN", "ENCELADUS",
]

# How many names to keep per body. Enough to recognise the world at a glance, and to go on
# naming things once you have zoomed into a region - at 271 m a pixel a label wants features
# around ten kilometres across, and the four hundred largest on Mars stop at two hundred. The
# Moon's full catalogue is nine thousand, which is a gazetteer rather than a map legend.
KEEP = 1500


def read_dbf(data):
    """Rows of a dBASE III table as dicts of stripped strings."""
    count, header_len, record_len = struct.unpack("<IHH", data[4:12])
    fields = []
    at = 32
    while data[at] != 0x0D:
        name = data[at:at + 11].split(b"\0")[0].decode("latin-1")
        length = data[at + 16]
        fields.append((name, length))
        at += 32

    rows = []
    for r in range(count):
        record = data[header_len + r * record_len: header_len + (r + 1) * record_len]
        if not record:
            break
        at = 1  # the deletion flag
        row = {}
        for name, length in fields:
            row[name] = record[at:at + length].decode("latin-1").strip()
            at += length
        rows.append(row)
    return rows


def number(text, default=0.0):
    try:
        return float(text)
    except (TypeError, ValueError):
        return default


def main():
    out_dir = os.path.join("src", "TileRidge.Planets", "Data")
    os.makedirs(out_dir, exist_ok=True)

    for body in BODIES:
        url = f"{ROOT}/{body}_nomenclature_center_pts.zip"
        request = urllib.request.Request(url, headers={"User-Agent": AGENT})
        try:
            with urllib.request.urlopen(request, timeout=90) as response:
                blob = response.read()
        except Exception as error:                                  # noqa: BLE001
            print(f"  {body:11} FAILED: {error}")
            continue

        archive = zipfile.ZipFile(io.BytesIO(blob))
        dbf = next(n for n in archive.namelist() if n.lower().endswith(".dbf"))
        rows = read_dbf(archive.read(dbf))

        kept = []
        for row in rows:
            name = row.get("clean_name") or row.get("name")
            if not name:
                continue
            lon = number(row.get("center_lon"))
            lat = number(row.get("center_lat"))
            # The gazetteer is 0..360 positive east; the map is -180..180.
            if lon > 180.0:
                lon -= 360.0
            kept.append((
                name,
                round(lon, 4),
                round(lat, 4),
                round(number(row.get("diameter")), 2),
                row.get("code", ""),
                row.get("type", "").split(",")[0],
            ))

        kept.sort(key=lambda f: -f[3])
        kept = kept[:KEEP]

        path = os.path.join(out_dir, f"{body.capitalize()}.csv")
        # CRLF, like every other blob here - see .gitattributes. Written with LF these come
        # back from the next checkout as CRLF and the run after this one rewrites all ten.
        with open(path, "w", encoding="utf-8", newline="") as handle:
            writer = csv.writer(handle, lineterminator="\r\n")
            writer.writerow(["name", "lon", "lat", "diameter_km", "code", "type"])
            writer.writerows(kept)
        print(f"  {body:11} {len(rows):5} named, kept {len(kept):4} -> {path}")


if __name__ == "__main__":
    sys.exit(main())
