#!/usr/bin/env python3
"""Builds src/climate.bin: long-term monthly mean winds and temperatures aloft, used where no GFS data is available.

Source: NCEP/NCAR Reanalysis 1, monthly long-term means 1991-2020 (NOAA PSL, public domain), read as plain text over OPeNDAP.
Only the Python standard library is needed:  python3 tools/make_climate.py src/climate.bin

Output (gzip): magic "P3DRWCLIM1", then signed bytes [var u,v,t][month 1..12][level][lat 90N..90S step 5][lon 0E..350E step 10];
u, v in m/s (u = towards east, v = towards north), t in degC. Each lon row is delta coded (first value, then differences).
"""
import gzip, re, sys, urllib.request

URL = "https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis.derived/pressure/{0}.mon.ltm.1991-2020.nc.ascii?{0}[0:1:11][2:1:10][0:1:72][0:1:143]"
SRC_LEVELS = [850, 700, 600, 500, 400, 300, 250, 200, 150]  # level indices 2..10 of the dataset
LEVELS = [850, 700, 500, 400, 300, 250, 200, 150]            # must match Climate.Levels in src/Climate.cs
NLAT, NLON = 37, 36                                          # 5 deg latitude from 90N, 10 deg longitude from 0E


def fetch(var):
    text = urllib.request.urlopen(URL.format(var), timeout=300).read().decode("ascii")
    data = [[[None] * 73 for _ in SRC_LEVELS] for _ in range(12)]
    for m in re.finditer(r"^\[(\d+)\]\[(\d+)\]\[(\d+)\], (.*)$", text, re.M):
        t, l, y = int(m.group(1)), int(m.group(2)), int(m.group(3))
        row = [float(x) for x in m.group(4).split(",")]
        if len(row) != 144 or any(abs(x) > 1000 for x in row):
            sys.exit("bad row %s %s %s in %s" % (t, l, y, var))
        data[t][l][y] = row
    if any(r is None for mo in data for lv in mo for r in lv):
        sys.exit("incomplete data for " + var)
    return data


def regrid(row2p5):
    """2.5 deg row -> 10 deg row: box mean over +-5 deg (weights 0.5,1,1,1,0.5), so narrow features keep their average."""
    out = []
    for j in range(NLON):
        c = j * 4
        s = sum(row2p5[(c + k) % 144] * (0.5 if abs(k) == 2 else 1.0) for k in range(-2, 3))
        out.append(s / 4.0)
    return out


def main():
    out_path = sys.argv[1]
    body = bytearray()
    for var in ("uwnd", "vwnd", "air"):
        data = fetch(var)
        for month in range(12):
            for lv in LEVELS:
                field = data[month][SRC_LEVELS.index(lv)]
                for y in range(NLAT):
                    q = [int(round(x)) for x in regrid(field[y * 2])]
                    if any(x < -127 or x > 127 for x in q):
                        sys.exit("value out of range in " + var)
                    prev = 0
                    for x in q:
                        body.append((x - prev) & 0xFF)
                        prev = x
        print(var, "ok", file=sys.stderr)
    with open(out_path, "wb") as f:
        f.write(gzip.compress(b"P3DRWCLIM1" + bytes(body), 9, mtime=0))


if __name__ == "__main__":
    main()
