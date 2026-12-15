using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace P3DRealWeather
{
    /// <summary>
    /// Saves the flight every N minutes of flying (pause, menus and, optionally, ground time do not count)
    /// and keeps only the newest N autosaves, like FSUIPC's AutoSave. Independent of the weather on/off switch.
    /// Runs on the engine thread; the save itself is queued to the SimConnect thread.
    /// </summary>
    sealed class AutoSave
    {
        /// <summary>Only files with this prefix are ever deleted.</summary>
        public const string Prefix = "P3DRW AutoSave ";
        /// <summary>"Save flight now" files: not part of the rotation, never deleted.</summary>
        public const string ManualPrefix = "P3DRW Save ";

        readonly Settings set;
        readonly SimLink sim;
        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastT, flownSec;
        volatile bool resetPending;
        volatile string savedPath, manualPath;     // set on the SimConnect thread when P3D confirms our save
        DateTime lastSaveUtc, lastManualUtc;
        string lastFile = "", lastManual = "", folder = "", lastError;
        volatile string status = "";

        public string Status { get { return status; } }

        public AutoSave(Settings s, SimLink sim)
        {
            set = s;
            this.sim = sim;
            sim.SimEvent += e =>
            {
                if (e == "flightloaded" || e == "positionchanged" || e == "disconnected") resetPending = true;
                else if (e.StartsWith("flightsaved:"))
                {
                    string p = e.Substring("flightsaved:".Length);
                    if (Path.GetFileName(p).StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) savedPath = p;
                    else if (Path.GetFileName(p).StartsWith(ManualPrefix, StringComparison.OrdinalIgnoreCase)) manualPath = p;
                }
            };
        }

        public bool CanSaveNow { get { return sim.Connected && sim.SimRunning; } }

        /// <summary>"Save flight now" button: saves immediately; once P3D confirms the save the autosave interval starts again.</summary>
        public void SaveNow()
        {
            if (!CanSaveNow) return;
            var t = DateTime.Now;
            string name = ManualPrefix + t.ToString("yyyy-MM-dd HHmmss");
            Log.Info("Saving flight: " + name);
            sim.SaveFlight(name, "Saved " + t.ToString("yyyy-MM-dd HH:mm"), "Saved by P3DRealWeather");
        }

        /// <summary>Called every couple of seconds.</summary>
        public void Tick()
        {
            double now = clock.Elapsed.TotalSeconds, dt = Math.Min(now - lastT, 10);
            lastT = now;
            if (resetPending) { resetPending = false; flownSec = 0; }   // a fresh flight gets a full interval first

            string p = savedPath;
            if (p != null)
            {
                savedPath = null;
                lastSaveUtc = DateTime.UtcNow;
                lastFile = Path.GetFileNameWithoutExtension(p);
                folder = Path.GetDirectoryName(p) ?? "";
                Log.Info("Flight autosaved: " + p);
                Cleanup(folder);
            }
            p = manualPath;
            if (p != null)
            {
                manualPath = null;
                flownSec = 0;
                lastManualUtc = DateTime.UtcNow;
                lastManual = Path.GetFileNameWithoutExtension(p);
                folder = Path.GetDirectoryName(p) ?? "";
                Log.Info("Flight saved: " + p);
            }

            var ac = sim.Connected ? sim.Aircraft : null;
            string state;
            if (!set.AutoSaveEnabled) state = "Off";
            else if (!sim.Connected) state = "Waiting for Prepar3D";
            else if (!sim.SimRunning) state = "Waiting - not in a flight";
            else if (sim.Paused) state = "Waiting - simulator paused";
            else if (ac == null || (DateTime.UtcNow - ac.Utc).TotalSeconds > 10) state = "Waiting for aircraft data";
            else if (ac.OnGround && !set.AutoSaveOnGround) state = "Waiting - on the ground (saving on ground is off)";
            else
            {
                flownSec += dt;
                double left = set.AutoSaveIntervalMin * 60 - flownSec;
                if (left <= 0)
                {
                    flownSec = 0;
                    var t = DateTime.Now;
                    string name = Prefix + t.ToString("yyyy-MM-dd HHmmss");
                    Log.Info("Autosaving flight: " + name);
                    sim.SaveFlight(name, "AutoSave " + t.ToString("yyyy-MM-dd HH:mm"), "Saved automatically by P3DRealWeather");
                    left = set.AutoSaveIntervalMin * 60;
                }
                state = Inv.F("Active - next save in {0}:{1:00}", (int)left / 60, (int)left % 60);
            }

            status = "State       : " + state + "\r\n" +
                     "Last save   : " + (lastSaveUtc == default(DateTime) ? "none yet" : lastSaveUtc.ToLocalTime().ToString("HH:mm:ss") + "  " + lastFile) + "\r\n" +
                     (lastManualUtc == default(DateTime) ? "" : "Saved now   : " + lastManualUtc.ToLocalTime().ToString("HH:mm:ss") + "  " + lastManual + "\r\n") +
                     "Folder      : " + (folder.Length > 0 ? folder : "the simulator's flights folder (Documents\\Prepar3D v4 Files)") +
                     (lastError != null ? "\r\nCleanup     : " + lastError : "");
        }

        /// <summary>Deletes our oldest autosaves (all files sharing the name: .fxml, .wx, ...) beyond the configured count.</summary>
        void Cleanup(string dir)
        {
            try
            {
                var di = new DirectoryInfo(dir);
                var old = di.GetFiles(Prefix + "*.fxml")
                    .Where(f => f.Extension.Equals(".fxml", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)   // names carry a sortable timestamp
                    .Skip(set.AutoSaveFiles)
                    .Select(f => Path.GetFileNameWithoutExtension(f.Name));
                foreach (var name in old)
                    foreach (var f in di.GetFiles(name + ".*").Where(f => Path.GetFileNameWithoutExtension(f.Name).Equals(name, StringComparison.OrdinalIgnoreCase)))
                    {
                        f.Delete();
                        Log.Info("Old autosave deleted: " + f.Name);
                    }
                lastError = null;
            }
            catch (Exception e) { lastError = e.Message; Log.Warn("Autosave cleanup failed: " + e.Message); }
        }
    }
}
