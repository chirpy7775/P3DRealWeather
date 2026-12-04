using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace P3DRealWeather
{
    sealed class MetarCloud
    {
        public string Cover;   // FEW SCT BKN OVC VV
        public int BaseFtAgl;
        public string Kind;    // "", CB, TCU
    }

    sealed class MetarObs
    {
        public string Icao, Raw;
        public double Lat, Lon, ElevM;
        public DateTime ObsUtc;
        public double? TempC, DewC, AltimHpa, VisM;
        public double? WindDir;      // null = variable / unknown
        public double WindKt, GustKt;
        public bool Cavok;
        public string Wx = "";
        public List<MetarCloud> Clouds = new List<MetarCloud>();
    }

    /// <summary>Worldwide METARs from the aviationweather.gov cache file (one download covers the whole planet).</summary>
    sealed class MetarStore
    {
        const string UrlGz = "https://aviationweather.gov/data/cache/metars.cache.csv.gz";
        const string UrlPlain = "https://aviationweather.gov/data/cache/metars.cache.csv";

        volatile MetarObs[] stations = new MetarObs[0];
        public MetarObs[] Stations { get { return stations; } }
        public DateTime LastSuccessUtc { get; private set; }
        public string LastError { get; private set; }

        string CacheFile { get { return Path.Combine(Paths.CacheDir, "metars.cache.csv.gz"); } }

        public bool LoadDiskCache()
        {
            try
            {
                var fi = new FileInfo(CacheFile);
                if (!fi.Exists || DateTime.UtcNow - fi.LastWriteTimeUtc > TimeSpan.FromHours(3)) return false;
                var list = Parse(Gunzip(File.ReadAllBytes(CacheFile)));
                if (list.Length < 100) return false;
                stations = list;
                LastSuccessUtc = fi.LastWriteTimeUtc;
                Log.Info(Inv.F("METAR: loaded {0} stations from disk cache ({1:F0} min old)", list.Length, (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes));
                return true;
            }
            catch (Exception e) { Log.Warn("METAR disk cache unreadable: " + e.Message); return false; }
        }

        /// <summary>Blocking download; returns true on success.</summary>
        public bool Refresh()
        {
            string text = null;
            byte[] gz = null;
            try
            {
                gz = Http.Get(UrlGz, 45000);
                text = Gunzip(gz);
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Log.Warn("METAR download (gz) failed: " + e.Message);
                try { text = Encoding.UTF8.GetString(Http.Get(UrlPlain, 60000)); gz = null; }
                catch (Exception e2) { LastError = e2.Message; Log.Warn("METAR download (plain) failed: " + e2.Message); return false; }
            }
            try
            {
                var list = Parse(text);
                if (list.Length < 100) { LastError = "too few stations (" + list.Length + ")"; Log.Warn("METAR: " + LastError); return false; }
                stations = list;
                LastSuccessUtc = DateTime.UtcNow;
                LastError = null;
                try
                {
                    if (gz == null) using (var ms = new MemoryStream()) { using (var z = new GZipStream(ms, CompressionMode.Compress)) { var b = Encoding.UTF8.GetBytes(text); z.Write(b, 0, b.Length); } gz = ms.ToArray(); }
                    string tmp = CacheFile + ".tmp";
                    File.WriteAllBytes(tmp, gz);
                    if (File.Exists(CacheFile)) File.Delete(CacheFile);
                    File.Move(tmp, CacheFile);
                }
                catch { }
                Log.Info("METAR: " + list.Length + " stations");
                return true;
            }
            catch (Exception e) { LastError = e.Message; Log.Error("METAR parse failed: " + e); return false; }
        }

        static string Gunzip(byte[] gz)
        {
            using (var z = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress))
            using (var r = new StreamReader(z, Encoding.UTF8)) return r.ReadToEnd();
        }

        static readonly Regex reWind = new Regex(@"^(\d{3}|VRB)(\d{2,3})(?:G(\d{2,3}))?(KT|MPS|KMH)$");
        static readonly Regex reCloud = new Regex(@"^(FEW|SCT|BKN|OVC|VV)(\d{3})(CB|TCU|///)?$");

        public static MetarObs[] Parse(string csv)
        {
            var result = new List<MetarObs>(6000);
            var lines = csv.Split('\n');
            int iRaw = -1, iId = -1, iTime = -1, iLat = -1, iLon = -1, iT = -1, iTd = -1, iVis = -1, iAlt = -1, iWx = -1, iElev = -1, iSlp = -1;
            int header = -1;
            for (int n = 0; n < lines.Length && n < 20; n++)
                if (lines[n].StartsWith("raw_text")) { header = n; break; }
            if (header < 0) throw new FormatException("METAR CSV header not found");
            var h = SplitCsv(lines[header].Trim());
            for (int i = 0; i < h.Count; i++)
            {
                switch (h[i])
                {
                    case "raw_text": iRaw = i; break;
                    case "station_id": iId = i; break;
                    case "observation_time": iTime = i; break;
                    case "latitude": iLat = i; break;
                    case "longitude": iLon = i; break;
                    case "temp_c": iT = i; break;
                    case "dewpoint_c": iTd = i; break;
                    case "visibility_statute_mi": iVis = i; break;
                    case "altim_in_hg": iAlt = i; break;
                    case "sea_level_pressure_mb": iSlp = i; break;
                    case "wx_string": iWx = i; break;
                    case "elevation_m": iElev = i; break;
                }
            }
            DateTime now = DateTime.UtcNow;
            for (int n = header + 1; n < lines.Length; n++)
            {
                var line = lines[n].Trim();
                if (line.Length == 0) continue;
                try
                {
                    var f = SplitCsv(line);
                    if (f.Count <= Math.Max(iLon, iId)) continue;
                    var o = new MetarObs();
                    o.Icao = f[iId];
                    o.Raw = iRaw >= 0 ? f[iRaw] : "";
                    double v;
                    if (!Inv.TryD(f[iLat], out o.Lat) || !Inv.TryD(f[iLon], out o.Lon)) continue;
                    if (iElev >= 0 && Inv.TryD(Get(f, iElev), out v)) o.ElevM = v;
                    DateTime t;
                    if (!DateTime.TryParse(Get(f, iTime), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) continue;
                    o.ObsUtc = t;
                    if ((now - t).TotalHours > 3) continue;
                    if (Inv.TryD(Get(f, iT), out v)) o.TempC = v;
                    if (Inv.TryD(Get(f, iTd), out v)) o.DewC = v;
                    if (Inv.TryD(Get(f, iAlt), out v) && v > 25 && v < 33) o.AltimHpa = v * 33.8639;
                    else if (Inv.TryD(Get(f, iSlp), out v) && v > 850 && v < 1100) o.AltimHpa = v;
                    string vis = Get(f, iVis);
                    if (vis.EndsWith("+")) o.VisM = 30000;
                    else if (Inv.TryD(vis, out v)) o.VisM = v >= 6 ? Math.Max(v * 1609.34, 10000) : v * 1609.34;
                    o.Wx = Get(f, iWx);
                    ParseRaw(o);
                    if (o.Cavok) o.VisM = 30000;
                    result.Add(o);
                }
                catch { }
            }
            return result.ToArray();
        }

        static string Get(List<string> f, int i) { return i >= 0 && i < f.Count ? f[i] : ""; }

        static void ParseRaw(MetarObs o)
        {
            var tok = o.Raw.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            bool windDone = false;
            for (int i = 0; i < tok.Length; i++)
            {
                string t = tok[i];
                if (t == "RMK" || t == "TEMPO" || t == "BECMG" || t == "NOSIG") break;
                if (!windDone)
                {
                    var m = reWind.Match(t);
                    if (m.Success)
                    {
                        windDone = true;
                        double k = m.Groups[4].Value == "MPS" ? 1.94384 : m.Groups[4].Value == "KMH" ? 0.539957 : 1.0;
                        o.WindDir = m.Groups[1].Value == "VRB" ? (double?)null : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                        o.WindKt = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * k;
                        if (m.Groups[3].Success) o.GustKt = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * k;
                        if (o.WindKt == 0 && o.WindDir.HasValue && o.WindDir.Value == 0) o.WindDir = 0;
                        continue;
                    }
                }
                if (t == "CAVOK") { o.Cavok = true; continue; }
                var c = reCloud.Match(t);
                if (c.Success)
                {
                    o.Clouds.Add(new MetarCloud
                    {
                        Cover = c.Groups[1].Value,
                        BaseFtAgl = int.Parse(c.Groups[2].Value, CultureInfo.InvariantCulture) * 100,
                        Kind = c.Groups[3].Success && c.Groups[3].Value != "///" ? c.Groups[3].Value : ""
                    });
                }
            }
        }

        static List<string> SplitCsv(string line)
        {
            var r = new List<string>(48);
            var sb = new StringBuilder();
            bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (q)
                {
                    if (ch == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = false; }
                    else sb.Append(ch);
                }
                else if (ch == '"') q = true;
                else if (ch == ',') { r.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
            r.Add(sb.ToString());
            return r;
        }
    }
}
