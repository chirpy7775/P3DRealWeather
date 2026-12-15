using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace P3DRealWeather
{
    /// <summary>
    /// Long-term monthly mean winds and temperatures aloft (NCEP/NCAR Reanalysis 1991-2020, NOAA PSL; table built by tools/make_climate.py).
    /// Used aloft where there is no GFS data, e.g. when started offline somewhere not flown before.
    /// </summary>
    static class Climate
    {
        static readonly int[] Levels = { 850, 700, 500, 400, 300, 250, 200, 150 };   // all of them are in ModelColumn.Levels
        const int NL = 8, NLat = 37, NLon = 36, NVar = 3;   // u, v (m/s), t (C); 5 deg latitude from 90N, 10 deg longitude from 0E
        const string Magic = "P3DRWCLIM1";
        const double KtPerMs = 1.943844, Isa850M = 1457, RdOverG = 287.05 / 9.80665;
        static readonly object sync = new object();
        static sbyte[] data;   // [var][month][level][lat][lon]
        static bool loadFailed;

        static bool Load()
        {
            lock (sync)
            {
                if (data != null || loadFailed) return data != null;
                try
                {
                    byte[] b;
                    using (var rs = Assembly.GetExecutingAssembly().GetManifestResourceStream("climate.bin"))
                    {
                        if (rs == null) throw new InvalidDataException("climate.bin is not embedded in the exe");
                        using (var gz = new GZipStream(rs, CompressionMode.Decompress))
                        using (var ms = new MemoryStream()) { gz.CopyTo(ms); b = ms.ToArray(); }
                    }
                    int n = NVar * 12 * NL * NLat * NLon, h = Magic.Length;
                    if (b.Length != h + n || Encoding.ASCII.GetString(b, 0, h) != Magic) throw new InvalidDataException("unexpected format");
                    var d = new sbyte[n];
                    for (int r = 0; r < n; r += NLon)   // each longitude row is delta coded
                    {
                        int p = 0;
                        for (int x = 0; x < NLon; x++) { p = (p + b[h + r + x]) & 0xFF; d[r + x] = (sbyte)p; }
                    }
                    data = d;
                }
                catch (Exception e) { loadFailed = true; Log.Warn("Climate table unavailable: " + e.Message); }
                return data != null;
            }
        }

        /// <summary>Upper-air column (winds in knots as U/V, temperatures, heights) from the monthly means; surface fields are NaN. Null if the table is unavailable.</summary>
        public static ModelColumn ColumnAt(double lat, double lon, DateTime utc)
        {
            if (!Load()) return null;
            // monthly means are taken as valid mid-month
            double m = utc.Month - 1 + (utc.Day - 1 + utc.TimeOfDay.TotalDays) / DateTime.DaysInMonth(utc.Year, utc.Month) - 0.5;
            int mf = (int)Math.Floor(m), m0 = (mf + 12) % 12, m1 = (mf + 13) % 12;
            double fm = m - mf;
            double y = Math.Max(0, Math.Min(NLat - 1, (90 - lat) / 5)), x = ((lon % 360) + 360) % 360 / 10;
            int y0 = Math.Min(NLat - 2, (int)y), x0 = (int)x % NLon, x1 = (x0 + 1) % NLon;
            double fy = y - y0, fx = x - Math.Floor(x);
            Func<int, int, int, double> plane = (v, mo, l) =>
            {
                int b = ((v * 12 + mo) * NL + l) * NLat * NLon;
                double top = data[b + y0 * NLon + x0] * (1 - fx) + data[b + y0 * NLon + x1] * fx;
                double bot = data[b + (y0 + 1) * NLon + x0] * (1 - fx) + data[b + (y0 + 1) * NLon + x1] * fx;
                return top * (1 - fy) + bot * fy;
            };
            Func<int, int, double> at = (v, l) => plane(v, m0, l) * (1 - fm) + plane(v, m1, l) * fm;

            var c = new ModelColumn { T2 = double.NaN, Td2 = double.NaN, Mslp = double.NaN, U10 = double.NaN, V10 = double.NaN, Gust = double.NaN,
                                      Vis = double.NaN, Precip = double.NaN, Snow = double.NaN, CcLow = double.NaN, CcMid = double.NaN, CcHigh = double.NaN,
                                      Wcode = double.NaN, ValidUtc = utc };
            for (int i = 0; i < ModelColumn.NL; i++) c.T[i] = c.U[i] = c.V[i] = c.Gh[i] = c.Rh[i] = c.Cc[i] = double.NaN;
            double gh = Isa850M, prevT = 0;
            for (int l = 0; l < NL; l++)
            {
                int i = Array.IndexOf(ModelColumn.Levels, Levels[l]);
                double t = at(2, l);
                if (l > 0) gh += RdOverG * ((t + prevT) / 2 + 273.15) * Math.Log((double)Levels[l - 1] / Levels[l]);   // hypsometric
                c.U[i] = at(0, l) * KtPerMs;
                c.V[i] = at(1, l) * KtPerMs;
                c.T[i] = t;
                c.Gh[i] = gh;
                prevT = t;
            }
            return c;
        }
    }
}
