using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace P3DRealWeather
{
    static class Geo
    {
        public const double NmPerRad = 3440.065;
        static double Rad(double d) { return d * Math.PI / 180.0; }
        static double Deg(double r) { return r * 180.0 / Math.PI; }

        public static double DistNm(double lat1, double lon1, double lat2, double lon2)
        {
            double p1 = Rad(lat1), p2 = Rad(lat2), dp = p2 - p1, dl = Rad(lon2 - lon1);
            double a = Math.Sin(dp / 2) * Math.Sin(dp / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
            return 2 * NmPerRad * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
        }

        public static double BearingDeg(double lat1, double lon1, double lat2, double lon2)
        {
            double p1 = Rad(lat1), p2 = Rad(lat2), dl = Rad(lon2 - lon1);
            double y = Math.Sin(dl) * Math.Cos(p2);
            double x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
            return (Deg(Math.Atan2(y, x)) + 360.0) % 360.0;
        }

        public static void Dest(double lat, double lon, double brgDeg, double distNm, out double lat2, out double lon2)
        {
            double d = distNm / NmPerRad, b = Rad(brgDeg), p1 = Rad(lat), l1 = Rad(lon);
            double p2 = Math.Asin(Math.Sin(p1) * Math.Cos(d) + Math.Cos(p1) * Math.Sin(d) * Math.Cos(b));
            double l2 = l1 + Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(p1), Math.Cos(d) - Math.Sin(p1) * Math.Sin(p2));
            lat2 = Deg(p2);
            lon2 = NormLon(Deg(l2));
        }

        public static double NormLon(double lon)
        {
            while (lon < -180) lon += 360;
            while (lon >= 180) lon -= 360;
            return lon;
        }

        /// <summary>1 below r0, 0 above r1, smooth in between.</summary>
        public static double Taper(double d, double r0, double r1)
        {
            if (d <= r0) return 1;
            if (d >= r1) return 0;
            double x = (d - r0) / (r1 - r0);
            return 1 - x * x * (3 - 2 * x);
        }
    }

    static class Met
    {
        public const double FtPerM = 3.28084;

        /// <summary>Meteorological wind (from-direction, speed) to vector components (towards).</summary>
        public static void ToUV(double dirDeg, double spd, out double u, out double v)
        {
            double r = dirDeg * Math.PI / 180.0;
            u = -spd * Math.Sin(r);
            v = -spd * Math.Cos(r);
        }

        public static void FromUV(double u, double v, out double dirDeg, out double spd)
        {
            spd = Math.Sqrt(u * u + v * v);
            if (spd < 1e-6) { dirDeg = 0; return; }
            dirDeg = (Math.Atan2(-u, -v) * 180.0 / Math.PI + 360.0) % 360.0;
        }

        public static double DewFromRh(double tC, double rh)
        {
            rh = Math.Max(1, Math.Min(100, rh));
            const double a = 17.62, b = 243.12;
            double g = Math.Log(rh / 100.0) + a * tC / (b + tC);
            return b * g / (a - g);
        }

        public static double IsaTempC(double altM)
        {
            return altM < 11000 ? 15.0 - 0.0065 * altM : -56.5;
        }
    }

    static class Paths
    {
        public static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory;
        static string dataDir;

        /// <summary>Folder next to the exe when writable (portable), otherwise %LOCALAPPDATA%\P3DRealWeather.</summary>
        public static string DataDir
        {
            get
            {
                if (dataDir != null) return dataDir;
                try
                {
                    string probe = Path.Combine(ExeDir, ".p3drealweather_write_test");
                    File.WriteAllText(probe, "x");
                    File.Delete(probe);
                    dataDir = ExeDir;
                }
                catch
                {
                    dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P3DRealWeather");
                    Directory.CreateDirectory(dataDir);
                }
                return dataDir;
            }
        }

        public static string CacheDir
        {
            get { string d = Path.Combine(DataDir, "P3DRealWeather_cache"); Directory.CreateDirectory(d); return d; }
        }
    }

    static class Log
    {
        static readonly object sync = new object();
        static readonly LinkedList<string> ring = new LinkedList<string>();
        static int version;
        public static int Version { get { return version; } }
        public static bool ToConsole;

        static string FilePath { get { return Path.Combine(Paths.DataDir, "P3DRealWeather.log"); } }

        public static void Info(string msg) { Write("INFO ", msg); }
        public static void Warn(string msg) { Write("WARN ", msg); }
        public static void Error(string msg) { Write("ERROR", msg); }

        static void Write(string level, string msg)
        {
            string line = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) + " " + level + " " + msg;
            lock (sync)
            {
                ring.AddLast(line);
                while (ring.Count > 400) ring.RemoveFirst();
                version++;
                try
                {
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                    {
                        string old = FilePath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(FilePath, old);
                    }
                    File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
                if (ToConsole) { try { Console.WriteLine(line); } catch { } }
            }
        }

        public static string[] Recent()
        {
            lock (sync) { var a = new string[ring.Count]; ring.CopyTo(a, 0); return a; }
        }
    }

    static class Http
    {
        static Http()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288 /* Tls13 */; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = 8;
        }

        public static byte[] Get(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "P3DRealWeather/1.0 (Prepar3D weather injector)";
            req.AutomaticDecompression = DecompressionMethods.GZip;   // some servers send zlib-wrapped "deflate" that .NET cannot read
            req.KeepAlive = false;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        /// <summary>HTTP status code of a WebException, or 0.</summary>
        public static int StatusOf(Exception e)
        {
            var we = e as WebException;
            if (we != null && we.Response is HttpWebResponse) return (int)((HttpWebResponse)we.Response).StatusCode;
            return 0;
        }
    }

    static class Inv
    {
        public static readonly CultureInfo C = CultureInfo.InvariantCulture;
        public static string F(string fmt, params object[] a) { return string.Format(C, fmt, a); }
        public static bool TryD(string s, out double v)
        {
            return double.TryParse(s, NumberStyles.Float, C, out v);
        }
    }
}
