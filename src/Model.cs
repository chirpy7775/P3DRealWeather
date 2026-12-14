using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace P3DRealWeather
{
    /// <summary>Weather column (surface + pressure levels) at one place and time. Winds as U/V in knots.</summary>
    sealed class ModelColumn
    {
        public static readonly int[] Levels = { 1000, 925, 850, 700, 500, 400, 300, 250, 200, 150 };
        public const int NL = 10;
        public double T2, Td2, Mslp, U10, V10, Gust, Vis, Precip, Snow, CcLow, CcMid, CcHigh, Wcode;
        public double[] T = new double[NL], U = new double[NL], V = new double[NL], Gh = new double[NL], Rh = new double[NL], Cc = new double[NL];
        public DateTime ValidUtc;
        public bool Stale;
    }

    sealed class ModelNode
    {
        public int Row, Col;
        public double Lat, Lon;
        public DateTime FetchedUtc;
        public long[] Times;
        public float[][] Data;   // [var][hour], speed/direction already converted to U/V

        public long LastTime { get { return Times[Times.Length - 1]; } }
    }

    /// <summary>
    /// Global model data (GFS via open-meteo.com) on a coarse grid around the aircraft and ahead along its track.
    /// Each node holds an hourly forecast for 24 h, so short internet outages are bridged with forecast data.
    /// </summary>
    sealed class ModelGrid
    {
        // variable layout
        static readonly string[] SurfVars = { "temperature_2m", "dew_point_2m", "pressure_msl", "wind_speed_10m", "wind_direction_10m", "wind_gusts_10m", "visibility", "weather_code", "precipitation", "snowfall", "cloud_cover_low", "cloud_cover_mid", "cloud_cover_high" };
        static readonly string[] LevVars = { "temperature", "wind_speed", "wind_direction", "geopotential_height", "relative_humidity", "cloud_cover" };
        const int S_T2 = 0, S_TD2 = 1, S_MSLP = 2, S_WS = 3, S_WD = 4, S_GUST = 5, S_VIS = 6, S_WC = 7, S_PR = 8, S_SN = 9, S_CL = 10, S_CM = 11, S_CH = 12;
        static readonly int NS = SurfVars.Length;
        // level var k for level i is at NS + i*6 + k ; k: 0 T,1 WS(->U),2 WD(->V),3 GH,4 RH,5 CC
        static int LV(int level, int k) { return NS + level * LevVars.Length + k; }
        static readonly int NVar = NS + ModelColumn.NL * LevVars.Length;

        readonly object sync = new object();
        readonly Dictionary<long, ModelNode> nodes = new Dictionary<long, ModelNode>();
        public DateTime LastSuccessUtc { get; private set; }
        public string LastError { get; private set; }
        public int NodeCount { get { lock (sync) return nodes.Count; } }
        int modelChoice;   // 0 = gfs_seamless, 1 = best_match (fallback)

        // ---------------- grid geometry ----------------
        const double RowStep = 2.0;
        const int MinRow = -44, MaxRow = 44;   // lat -88..88
        static double RowLat(int r) { return r * RowStep; }
        static double LonStep(int r)
        {
            double a = Math.Abs(RowLat(r));
            return a <= 50 ? 2 : a <= 70 ? 4 : a <= 80 ? 8 : 20;
        }
        static int NCols(int r) { return (int)Math.Round(360.0 / LonStep(r)); }
        static long Key(int r, int c) { return ((long)(r + 1000) << 20) | (long)c; }

        static void Corners(double lat, double lon, List<KeyValuePair<long, double>> outW, List<int[]> outRc)
        {
            double rf = lat / RowStep;
            int r0 = (int)Math.Floor(rf);
            r0 = Math.Max(MinRow, Math.Min(MaxRow - 1, r0));
            double g = Math.Max(0, Math.Min(1, (lat - RowLat(r0)) / RowStep));
            for (int k = 0; k < 2; k++)
            {
                int r = r0 + k;
                double wr = k == 0 ? 1 - g : g;
                double step = LonStep(r);
                int n = NCols(r);
                double x = (Geo.NormLon(lon) + 180.0) / step;
                int c0 = (int)Math.Floor(x);
                double f = x - c0;
                c0 = ((c0 % n) + n) % n;
                int c1 = (c0 + 1) % n;
                if (outW != null)
                {
                    outW.Add(new KeyValuePair<long, double>(Key(r, c0), wr * (1 - f)));
                    outW.Add(new KeyValuePair<long, double>(Key(r, c1), wr * f));
                }
                if (outRc != null) { outRc.Add(new[] { r, c0 }); outRc.Add(new[] { r, c1 }); }
            }
        }

        // ---------------- interpolation ----------------
        /// <summary>Bilinear (space) + linear (time) interpolated column, or null if no data covers the point.</summary>
        public ModelColumn ColumnAt(double lat, double lon, DateTime utc)
        {
            var w = new List<KeyValuePair<long, double>>(4);
            Corners(lat, lon, w, null);
            var cols = new List<KeyValuePair<ModelColumn, double>>(4);
            lock (sync)
            {
                foreach (var kv in w)
                {
                    ModelNode nd;
                    if (kv.Value < 1e-9 || !nodes.TryGetValue(kv.Key, out nd)) continue;
                    cols.Add(new KeyValuePair<ModelColumn, double>(NodeColumn(nd, utc), kv.Value));
                }
            }
            if (cols.Count == 0) return null;
            return Combine(cols);
        }

        static ModelColumn NodeColumn(ModelNode nd, DateTime utc)
        {
            long t = (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            int i = 0;
            double f = 0;
            var ts = nd.Times;
            bool stale = false;
            if (t <= ts[0]) i = 0;
            else if (t >= ts[ts.Length - 1]) { i = ts.Length - 1; stale = t - ts[ts.Length - 1] > 3600; }
            else
            {
                while (i < ts.Length - 2 && ts[i + 1] <= t) i++;
                f = (double)(t - ts[i]) / (ts[i + 1] - ts[i]);
            }
            int j = Math.Min(i + 1, ts.Length - 1);
            Func<int, double> at = v =>
            {
                double a = nd.Data[v][i], b = nd.Data[v][j];
                if (double.IsNaN(a)) return b;
                if (double.IsNaN(b)) return a;
                return a + (b - a) * f;
            };
            var c = new ModelColumn();
            c.T2 = at(S_T2); c.Td2 = at(S_TD2); c.Mslp = at(S_MSLP); c.U10 = at(S_WS); c.V10 = at(S_WD);
            c.Gust = at(S_GUST); c.Vis = at(S_VIS); c.Precip = at(S_PR); c.Snow = at(S_SN);
            c.CcLow = at(S_CL); c.CcMid = at(S_CM); c.CcHigh = at(S_CH);
            c.Wcode = nd.Data[S_WC][f < 0.5 ? i : j];
            for (int l = 0; l < ModelColumn.NL; l++)
            {
                c.T[l] = at(LV(l, 0)); c.U[l] = at(LV(l, 1)); c.V[l] = at(LV(l, 2));
                c.Gh[l] = at(LV(l, 3)); c.Rh[l] = at(LV(l, 4)); c.Cc[l] = at(LV(l, 5));
            }
            c.ValidUtc = utc;
            c.Stale = stale;
            return c;
        }

        static ModelColumn Combine(List<KeyValuePair<ModelColumn, double>> cols)
        {
            var r = new ModelColumn();
            Func<Func<ModelColumn, double>, double> avg = sel =>
            {
                double s = 0, ws = 0;
                foreach (var kv in cols) { double v = sel(kv.Key); if (!double.IsNaN(v)) { s += v * kv.Value; ws += kv.Value; } }
                return ws > 0 ? s / ws : double.NaN;
            };
            r.T2 = avg(c => c.T2); r.Td2 = avg(c => c.Td2); r.Mslp = avg(c => c.Mslp); r.U10 = avg(c => c.U10); r.V10 = avg(c => c.V10);
            r.Gust = avg(c => c.Gust); r.Vis = avg(c => c.Vis); r.Precip = avg(c => c.Precip); r.Snow = avg(c => c.Snow);
            r.CcLow = avg(c => c.CcLow); r.CcMid = avg(c => c.CcMid); r.CcHigh = avg(c => c.CcHigh);
            r.Wcode = cols.OrderByDescending(kv => kv.Value).First().Key.Wcode;
            for (int l = 0; l < ModelColumn.NL; l++)
            {
                int L = l;
                r.T[l] = avg(c => c.T[L]); r.U[l] = avg(c => c.U[L]); r.V[l] = avg(c => c.V[L]);
                r.Gh[l] = avg(c => c.Gh[L]); r.Rh[l] = avg(c => c.Rh[L]); r.Cc[l] = avg(c => c.Cc[L]);
            }
            r.ValidUtc = cols[0].Key.ValidUtc;
            r.Stale = cols.Any(kv => kv.Key.Stale);
            return r;
        }

        // ---------------- which nodes are needed ----------------
        /// <summary>Nodes around the aircraft and along its track that are missing or older than maxAge.</summary>
        public List<int[]> MissingNodes(double lat, double lon, double? trackDeg, TimeSpan maxAge, int max)
        {
            var pts = new List<double[]>();
            pts.Add(new[] { lat, lon });
            for (int b = 0; b < 360; b += 45)
            {
                double la, lo;
                Geo.Dest(lat, lon, b, 110, out la, out lo);
                pts.Add(new[] { la, lo });
            }
            if (trackDeg.HasValue)
            {
                // dense up to ~1.5 h ahead, then sparser up to ~4 h ahead so an internet outage over the ocean is bridged
                for (int d = 60; d <= 1800; d += d < 720 ? 60 : 120)
                {
                    double la, lo;
                    Geo.Dest(lat, lon, trackDeg.Value, d, out la, out lo);
                    pts.Add(new[] { la, lo });
                }
            }
            var seen = new HashSet<long>();
            var res = new List<int[]>();
            var now = DateTime.UtcNow;
            lock (sync)
            {
                foreach (var p in pts)
                {
                    var rc = new List<int[]>(4);
                    Corners(p[0], p[1], null, rc);
                    foreach (var x in rc)
                    {
                        long k = Key(x[0], x[1]);
                        if (!seen.Add(k)) continue;
                        ModelNode nd;
                        if (nodes.TryGetValue(k, out nd) && now - nd.FetchedUtc < maxAge) continue;
                        res.Add(x);
                        if (res.Count >= max) return res;
                    }
                }
            }
            return res;
        }

        public bool HasCoverage(double lat, double lon)
        {
            var rc = new List<int[]>(4);
            Corners(lat, lon, null, rc);
            lock (sync) return rc.All(x => nodes.ContainsKey(Key(x[0], x[1])));
        }

        public void Prune(double lat, double lon, double keepNm)
        {
            lock (sync)
            {
                var drop = nodes.Where(kv => Geo.DistNm(lat, lon, kv.Value.Lat, kv.Value.Lon) > keepNm).Select(kv => kv.Key).ToList();
                foreach (var k in drop) nodes.Remove(k);
            }
        }

        // ---------------- download ----------------
        /// <summary>Blocking fetch of the given nodes (row, col). Returns true on success.</summary>
        public bool Fetch(List<int[]> want)
        {
            if (want.Count == 0) return true;
            var lats = new StringBuilder();
            var lons = new StringBuilder();
            var meta = new List<ModelNode>();
            foreach (var x in want)
            {
                var nd = new ModelNode { Row = x[0], Col = x[1], Lat = RowLat(x[0]), Lon = Geo.NormLon(-180.0 + x[1] * LonStep(x[0])) };
                meta.Add(nd);
                if (lats.Length > 0) { lats.Append(','); lons.Append(','); }
                lats.Append(Inv.F("{0:0.##}", nd.Lat));
                lons.Append(Inv.F("{0:0.##}", nd.Lon));
            }
            var vars = new StringBuilder(string.Join(",", SurfVars));
            foreach (int p in ModelColumn.Levels)
                foreach (var v in LevVars) vars.Append(',').Append(v).Append('_').Append(p).Append("hPa");
            string model = modelChoice == 0 ? "gfs_seamless" : "best_match";
            string url = "https://api.open-meteo.com/v1/forecast?latitude=" + lats + "&longitude=" + lons +
                         "&hourly=" + vars + "&models=" + model + "&wind_speed_unit=kn&past_hours=2&forecast_hours=24&timeformat=unixtime&cell_selection=nearest";
            try
            {
                byte[] body = Http.Get(url, 60000);
                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
                object root = ser.DeserializeObject(Encoding.UTF8.GetString(body));
                var arr = root as object[];
                if (arr == null) arr = new[] { root };
                if (arr.Length != meta.Count) throw new FormatException("expected " + meta.Count + " locations, got " + arr.Length);
                var now = DateTime.UtcNow;
                for (int i = 0; i < arr.Length; i++)
                {
                    var loc = (Dictionary<string, object>)arr[i];
                    var hourly = (Dictionary<string, object>)loc["hourly"];
                    var times = ((object[])hourly["time"]).Select(o => Convert.ToInt64(o)).ToArray();
                    if (times.Length < 2) throw new FormatException("no hourly data");
                    var data = new float[NVar][];
                    for (int v = 0; v < NVar; v++)
                    {
                        string name = v < NS ? SurfVars[v] : LevVars[(v - NS) % LevVars.Length] + "_" + ModelColumn.Levels[(v - NS) / LevVars.Length] + "hPa";
                        object o;
                        var a = new float[times.Length];
                        if (hourly.TryGetValue(name, out o) && o is object[])
                        {
                            var src = (object[])o;
                            for (int h = 0; h < a.Length; h++) a[h] = h < src.Length && src[h] != null ? (float)Convert.ToDouble(src[h]) : float.NaN;
                        }
                        else for (int h = 0; h < a.Length; h++) a[h] = float.NaN;
                        data[v] = a;
                    }
                    ToUV(data, S_WS, S_WD, times.Length);
                    for (int l = 0; l < ModelColumn.NL; l++) ToUV(data, LV(l, 1), LV(l, 2), times.Length);
                    meta[i].Times = times;
                    meta[i].Data = data;
                    meta[i].FetchedUtc = now;
                }
                lock (sync) foreach (var nd in meta) nodes[Key(nd.Row, nd.Col)] = nd;
                LastSuccessUtc = now;
                LastError = null;
                Log.Info(Inv.F("Model: fetched {0} grid nodes ({1}, {2} KB)", meta.Count, model, body.Length / 1024));
                SaveDiskCache();
                return true;
            }
            catch (Exception e)
            {
                int code = Http.StatusOf(e);
                LastError = (code > 0 ? "HTTP " + code + " " : "") + e.Message;
                Log.Warn("Model fetch failed (" + model + "): " + LastError);
                if (code == 400 || code >= 500) modelChoice = 1 - modelChoice;   // try the other model next time
                return false;
            }
        }

        // ---------------- disk cache (start without internet) ----------------
        const string CacheMagic = "P3DRW-GFS-1";
        static string CacheFile { get { return Path.Combine(Paths.CacheDir, "gfs.cache.bin.gz"); } }

        /// <summary>Loads the nodes saved by an earlier run whose forecast still reaches the present.</summary>
        public void LoadDiskCache()
        {
            try
            {
                if (!File.Exists(CacheFile)) return;
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                var list = new List<ModelNode>();
                using (var br = new BinaryReader(new GZipStream(File.OpenRead(CacheFile), CompressionMode.Decompress)))
                {
                    if (br.ReadString() != CacheMagic || br.ReadInt32() != NVar) return;   // other format: ignore
                    int n = br.ReadInt32();
                    for (int i = 0; i < n; i++)
                    {
                        var nd = new ModelNode { Row = br.ReadInt32(), Col = br.ReadInt32(), Lat = br.ReadDouble(), Lon = br.ReadDouble(), FetchedUtc = new DateTime(br.ReadInt64(), DateTimeKind.Utc) };
                        int h = br.ReadInt32();
                        if (h < 2 || h > 1000) throw new InvalidDataException("bad node");
                        nd.Times = new long[h];
                        for (int k = 0; k < h; k++) nd.Times[k] = br.ReadInt64();
                        nd.Data = new float[NVar][];
                        for (int v = 0; v < NVar; v++) { nd.Data[v] = new float[h]; for (int k = 0; k < h; k++) nd.Data[v][k] = br.ReadSingle(); }
                        if (nd.LastTime > now) list.Add(nd);   // skip nodes whose forecast has run out
                    }
                }
                if (list.Count == 0) return;
                lock (sync) foreach (var nd in list) if (!nodes.ContainsKey(Key(nd.Row, nd.Col))) nodes[Key(nd.Row, nd.Col)] = nd;
                LastSuccessUtc = list.Max(x => x.FetchedUtc);
                Log.Info(Inv.F("Model: loaded {0} grid nodes from disk cache ({1:F0} min old)", list.Count, (DateTime.UtcNow - LastSuccessUtc).TotalMinutes));
            }
            catch (Exception e) { Log.Warn("Model disk cache unreadable: " + e.Message); }
        }

        /// <summary>Writes all nodes in memory (nodes are never modified once fetched).</summary>
        void SaveDiskCache()
        {
            try
            {
                List<ModelNode> all;
                lock (sync) all = nodes.Values.ToList();
                string tmp = CacheFile + ".tmp";
                using (var bw = new BinaryWriter(new GZipStream(File.Create(tmp), CompressionMode.Compress)))
                {
                    bw.Write(CacheMagic); bw.Write(NVar); bw.Write(all.Count);
                    foreach (var nd in all)
                    {
                        bw.Write(nd.Row); bw.Write(nd.Col); bw.Write(nd.Lat); bw.Write(nd.Lon); bw.Write(nd.FetchedUtc.Ticks);
                        bw.Write(nd.Times.Length);
                        foreach (var t in nd.Times) bw.Write(t);
                        foreach (var a in nd.Data) foreach (var x in a) bw.Write(x);
                    }
                }
                if (File.Exists(CacheFile)) File.Delete(CacheFile);
                File.Move(tmp, CacheFile);
            }
            catch (Exception e) { Log.Warn("Model disk cache not saved: " + e.Message); }
        }

        static void ToUV(float[][] d, int iSpd, int iDir, int n)
        {
            for (int h = 0; h < n; h++)
            {
                double s = d[iSpd][h], dir = d[iDir][h];
                if (double.IsNaN(s) || double.IsNaN(dir)) { d[iSpd][h] = float.NaN; d[iDir][h] = float.NaN; continue; }
                double u, v;
                Met.ToUV(dir, s, out u, out v);
                d[iSpd][h] = (float)u;
                d[iDir][h] = (float)v;
            }
        }
    }
}
