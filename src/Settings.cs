using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace P3DRealWeather
{
    /// <summary>User settings, stored as key=value lines in P3DRealWeather.ini next to the exe.</summary>
    sealed class Settings
    {
        public bool Enabled = true;
        /// <summary>Minimum seconds between two injections (each injection can redraw clouds).</summary>
        public int MinUpdateIntervalSec = 60;
        /// <summary>Inject when wind near the aircraft deviates from what the sim has by at least this much.</summary>
        public double WindTriggerKt = 3;
        /// <summary>Largest wind change applied in one injection (per layer, vector magnitude).</summary>
        public double MaxWindStepKt = 4;
        public double MaxTempStepC = 2;
        public double MaxQnhStepHpa = 1;
        /// <summary>Clouds/visibility/precipitation are changed at most this often.</summary>
        public int CloudMinIntervalMin = 5;
        /// <summary>Refresh everything at least this often even if nothing crossed a threshold.</summary>
        public int MaxIntervalMin = 20;
        public bool Gusts = false;
        public bool CloudTurbulence = false;
        public bool Icing = false;
        /// <summary>Use the airport METAR for clouds/visibility when this close to a reporting station.</summary>
        public double MetarCloudRadiusNm = 30;
        /// <summary>Flight autosave (separate from the weather switch).</summary>
        public bool AutoSaveEnabled = false;
        public int AutoSaveIntervalMin = 10;
        public int AutoSaveFiles = 10;
        public bool AutoSaveOnGround = false;

        static string FilePath { get { return Path.Combine(Paths.DataDir, "P3DRealWeather.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) { s.Save(); return s; }
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in File.ReadAllLines(FilePath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                s.Enabled = B(d, "Enabled", s.Enabled);
                s.MinUpdateIntervalSec = (int)N(d, "MinUpdateIntervalSec", s.MinUpdateIntervalSec, 15, 1800);
                s.WindTriggerKt = N(d, "WindTriggerKt", s.WindTriggerKt, 1, 30);
                s.MaxWindStepKt = N(d, "MaxWindStepKt", s.MaxWindStepKt, 1, 50);
                s.MaxTempStepC = N(d, "MaxTempStepC", s.MaxTempStepC, 0.5, 20);
                s.MaxQnhStepHpa = N(d, "MaxQnhStepHpa", s.MaxQnhStepHpa, 0.5, 20);
                s.CloudMinIntervalMin = (int)N(d, "CloudMinIntervalMin", s.CloudMinIntervalMin, 1, 120);
                s.MaxIntervalMin = (int)N(d, "MaxIntervalMin", s.MaxIntervalMin, 2, 240);
                s.Gusts = B(d, "Gusts", s.Gusts);
                s.CloudTurbulence = B(d, "CloudTurbulence", s.CloudTurbulence);
                s.Icing = B(d, "Icing", s.Icing);
                s.MetarCloudRadiusNm = N(d, "MetarCloudRadiusNm", s.MetarCloudRadiusNm, 5, 100);
                s.AutoSaveEnabled = B(d, "AutoSaveEnabled", s.AutoSaveEnabled);
                s.AutoSaveIntervalMin = (int)N(d, "AutoSaveIntervalMin", s.AutoSaveIntervalMin, 1, 240);
                s.AutoSaveFiles = (int)N(d, "AutoSaveFiles", s.AutoSaveFiles, 1, 100);
                s.AutoSaveOnGround = B(d, "AutoSaveOnGround", s.AutoSaveOnGround);
            }
            catch (Exception e) { Log.Warn("Settings load failed, using defaults: " + e.Message); }
            return s;
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("; P3DRealWeather settings");
                sb.AppendLine("Enabled=" + (Enabled ? "1" : "0"));
                sb.AppendLine("; minimum seconds between injections (every injection may redraw clouds in P3D)");
                sb.AppendLine("MinUpdateIntervalSec=" + MinUpdateIntervalSec);
                sb.AppendLine("; inject when wind near the aircraft differs from real by at least this many knots");
                sb.AppendLine("WindTriggerKt=" + Inv.F("{0}", WindTriggerKt));
                sb.AppendLine("; largest wind change per injection, knots (keeps the autopilot calm)");
                sb.AppendLine("MaxWindStepKt=" + Inv.F("{0}", MaxWindStepKt));
                sb.AppendLine("MaxTempStepC=" + Inv.F("{0}", MaxTempStepC));
                sb.AppendLine("MaxQnhStepHpa=" + Inv.F("{0}", MaxQnhStepHpa));
                sb.AppendLine("CloudMinIntervalMin=" + CloudMinIntervalMin);
                sb.AppendLine("MaxIntervalMin=" + MaxIntervalMin);
                sb.AppendLine("Gusts=" + (Gusts ? "1" : "0"));
                sb.AppendLine("CloudTurbulence=" + (CloudTurbulence ? "1" : "0"));
                sb.AppendLine("Icing=" + (Icing ? "1" : "0"));
                sb.AppendLine("MetarCloudRadiusNm=" + Inv.F("{0}", MetarCloudRadiusNm));
                sb.AppendLine("; flight autosave: every N minutes of flying, keep the newest N files (P3DRW AutoSave *)");
                sb.AppendLine("AutoSaveEnabled=" + (AutoSaveEnabled ? "1" : "0"));
                sb.AppendLine("AutoSaveIntervalMin=" + AutoSaveIntervalMin);
                sb.AppendLine("AutoSaveFiles=" + AutoSaveFiles);
                sb.AppendLine("AutoSaveOnGround=" + (AutoSaveOnGround ? "1" : "0"));
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch (Exception e) { Log.Warn("Settings save failed: " + e.Message); }
        }

        public Settings Clone() { return (Settings)MemberwiseClone(); }

        static bool B(Dictionary<string, string> d, string k, bool def)
        {
            string v;
            if (!d.TryGetValue(k, out v)) return def;
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        static double N(Dictionary<string, string> d, string k, double def, double min, double max)
        {
            string v; double x;
            if (!d.TryGetValue(k, out v) || !Inv.TryD(v, out x)) return def;
            return Math.Max(min, Math.Min(max, x));
        }
    }
}
