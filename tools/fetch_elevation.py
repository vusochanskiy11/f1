"""Fetches terrain height along every circuit of the bundled GeoJSON from the Open-Meteo elevation API
(Copernicus DEM GLO-90) and writes f1-circuits-elevation.json next to it: one height per GeoJSON point.

Every third point is asked for and the rest are interpolated: the terrain model has a 90 m grid, so
denser sampling adds nothing, and it keeps within the free API's hourly limit (each point counts as a
call). Progress is kept in a .partial file, so a run that is stopped can be started again.

Run once after updating the GeoJSON:  python tools/fetch_elevation.py"""
import json, pathlib, time, urllib.error, urllib.request

STEP = 3
folder = pathlib.Path(__file__).resolve().parent.parent / "src" / "F1Compare.Web" / "wwwroot" / "circuits"
features = json.loads((folder / "f1-circuits.geojson").read_text(encoding="utf-8"))["features"]
partial = folder / "f1-circuits-elevation.partial.json"
known = json.loads(partial.read_text(encoding="utf-8")) if partial.exists() else {}

wanted = []
for f in features:
    fid, coords = f["properties"]["id"], f["geometry"]["coordinates"]
    picks = sorted(set(range(0, len(coords), STEP)) | {len(coords) - 1})
    wanted += [(fid, i, coords[i][0], coords[i][1]) for i in picks if f"{fid}:{i}" not in known]

print(len(known), "points known,", len(wanted), "to fetch", flush=True)
for start in range(0, len(wanted), 100):
    chunk = wanted[start:start + 100]
    url = ("https://api.open-meteo.com/v1/elevation?latitude=" + ",".join(f"{p[3]:.6f}" for p in chunk)
           + "&longitude=" + ",".join(f"{p[2]:.6f}" for p in chunk))
    for attempt in range(6):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "F1Track3D-tools/1.0"})
            with urllib.request.urlopen(req, timeout=30) as r:
                heights = json.load(r)["elevation"]
            break
        except urllib.error.HTTPError as e:
            print("waiting:", e.code, e.read()[:200], flush=True)
            time.sleep(60 * (attempt + 1))
    else:
        raise SystemExit("Open-Meteo keeps refusing; run again later, progress is saved.")
    for (fid, i, _, _), h in zip(chunk, heights):
        known[f"{fid}:{i}"] = round(h, 1)
    partial.write_text(json.dumps(known), encoding="utf-8")
    print(f"{start + len(chunk)}/{len(wanted)}", flush=True)
    # About 600 points a minute is allowed.
    time.sleep(11)

result = {}
for f in features:
    fid, n = f["properties"]["id"], len(f["geometry"]["coordinates"])
    at = sorted((int(k.split(":")[1]), v) for k, v in known.items() if k.split(":")[0] == fid)
    heights = []
    for i in range(n):
        lo = max((p for p in at if p[0] <= i), default=at[0])
        hi = min((p for p in at if p[0] >= i), default=at[-1])
        t = 0 if hi[0] == lo[0] else (i - lo[0]) / (hi[0] - lo[0])
        heights.append(round(lo[1] + (hi[1] - lo[1]) * t, 1))
    result[fid] = heights
(folder / "f1-circuits-elevation.json").write_text(json.dumps(result, separators=(",", ":")), encoding="utf-8")
partial.unlink()
print(len(result), "circuits written", flush=True)
