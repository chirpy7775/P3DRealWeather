using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace P3DRealWeather
{
    /// <summary>Immutable snapshot for the UI.</summary>
    sealed class EngineStatus
    {
        public bool Enabled, SimConnected;
        public string SimName = "";
        public AircraftState Ac;
        public double? TrackDeg;
        public int MetarCount; public DateTime MetarTime; public string MetarError;
        public int ModelNodes; public DateTime ModelTime; public string ModelError; public bool ModelCoverage; public bool ModelStale;
        public WxState Target, Injected;
        public string InjectedMetar = "";
        public DateTime LastInjectUtc;
        public string LastReason = "";
        public int InjectCount;
        public string State = "";
    }

    sealed class Engine
    {
        readonly Settings set;
        readonly SimLink sim = new SimLink();
        readonly MetarStore metar = new MetarStore();
        readonly ModelGrid grid = new ModelGrid();
        Thread thread;
        volatile bool stop;
        volatile EngineStatus status = new EngineStatus();
        public EngineStatus Status { get { return status; } }
        public Settings Settings { get { return set; } }
        public readonly AutoSave AutoSave;

        // force requests come from other threads
        readonly object forceSync = new object();
        string forceReason;
        DateTime forceSinceUtc;
        bool forceSetMode;
        DateTime lastModeReassertUtc = DateTime.MinValue;
        volatile bool safeMode;   // after P3D rejected a METAR: drop present-weather groups

        // engine-thread state
        readonly Stopwatch clock = Stopwatch.StartNew();
        WxState injected;
        string injectedMetar = "";
        double lastInjectT = -1e9, lastVisualT = -1e9, lastForceT = -1e9;
        string lastReason = "";
        int injectCount;
        string cloudStation;
        AircraftState prevAc;
        readonly Queue<AircraftState> trackHist = new Queue<AircraftState>();
        double? track;
        double mismatchSinceT = -1;
        DateTime lastPruneUtc = DateTime.UtcNow;
        double lastStatusLogT = -1e9;
        /// <summary>How often a one-line status goes to the log (diagnostics for long flights).</summary>
        public static int StatusLogSec = 300;

        volatile bool metarBusy, modelBusy;
        DateTime nextMetarUtc = DateTime.MinValue, nextModelUtc = DateTime.MinValue;
        int metarFails, modelFails;

        public Engine(Settings s) { set = s; AutoSave = new AutoSave(s, sim); }

        double Now { get { return clock.Elapsed.TotalSeconds; } }

        public void Start()
        {
            Log.Info("P3DRealWeather starting, data folder: " + Paths.DataDir);
            metar.LoadDiskCache();
            grid.LoadDiskCache();
            sim.SimEvent += OnSimEvent;
            sim.Start();
            thread = new Thread(Loop) { IsBackground = true, Name = "Engine" };
            thread.Start();
        }

        public void Stop()
        {
            stop = true;
            sim.Stop();
            if (thread != null) thread.Join(3000);
        }

        public void SetEnabled(bool on)
        {
            set.Enabled = on;
            set.Save();
            Log.Info(on ? "Real weather ENABLED" : "Real weather DISABLED (weather left as is)");
            if (on) RequestForce("enabled", true);
        }

        public void UpdateNow() { RequestForce("manual update", true); }

        void RequestForce(string reason, bool setMode)
        {
            lock (forceSync)
            {
                if (forceReason == null) forceSinceUtc = DateTime.UtcNow;
                forceReason = forceReason == null ? reason : forceReason;
                forceSetMode |= setMode;
            }
        }

        void OnSimEvent(string e)
        {
            if (e == "connected") RequestForce("simulator connected", true);
            else if (e == "flightloaded") RequestForce("flight loaded", true);
            else if (e == "positionchanged") RequestForce("aircraft repositioned", true);
            else if (e == "simstart") { if (injected == null) RequestForce("simulation started", true); }
            else if (e == "disconnected") { injected = null; }
            else if (e == "invalidmetar")
            {
                if (!safeMode) { safeMode = true; Log.Warn("P3D rejected the METAR, switching to simplified format"); RequestForce("retry simplified", false); }
            }
            else if (e.StartsWith("weathermode:"))
            {
                // 3 = global. Anything else means somebody (user / scenario / other program) changed the mode.
                if (e != "weathermode:3" && set.Enabled && (DateTime.UtcNow - lastModeReassertUtc).TotalSeconds > 60)
                {
                    lastModeReassertUtc = DateTime.UtcNow;
                    Log.Warn("Weather mode was changed in the simulator (" + e + "), restoring real weather");
                    RequestForce("weather mode changed", true);
                }
            }
        }

        void Loop()
        {
            while (!stop)
            {
                try { Tick(); }
                catch (Exception e) { Log.Error("Engine tick failed: " + e); }
                try { AutoSave.Tick(); }
                catch (Exception e) { Log.Error("Autosave tick failed: " + e); }
                for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
            }
        }

        void Tick()
        {
            var ac = sim.Connected ? sim.Aircraft : null;
            if (ac != null && Math.Abs(ac.Lat) < 1e-6 && Math.Abs(ac.Lon) < 1e-6) ac = null;  // sim still loading
            UpdateTrack(ac);
            ScheduleDownloads(ac);

            string state;
            ModelColumn col = null;
            WxState target = null;
            if (!sim.Connected) state = "Waiting for Prepar3D";
            else if (ac == null) state = "Waiting for aircraft data";
            else
            {
                DetectJump(ac);
                col = grid.ColumnAt(ac.Lat, ac.Lon, DateTime.UtcNow);
                if (col == null && metar.Stations.Length == 0) state = "Waiting for weather data";
                else
                {
                    target = WxBuilder.Build(ac.Lat, ac.Lon, ac.GroundFt / Met.FtPerM, col, metar.Stations, set, ref cloudStation);
                    if (col == null && injected != null)
                    {
                        // no model data here: winds aloft are long-term means (if that table is missing, hold the last ones);
                        // with no METAR either (e.g. far over the ocean) hold the last surface weather instead of guessing
                        bool avg = target.Aloft.Count > 0;
                        var aloft = avg ? target.Aloft : injected.Aloft.Select(l => l.Clone()).ToList();
                        if (!target.HasStationData) { target = injected.Clone(); target.GroundM = ac.GroundFt / Met.FtPerM; target.Source = "NO DATA - holding last surface weather" + (avg ? ", average winds aloft" : ""); }
                        target.Aloft = aloft;
                    }
                    if (safeMode) target.Wx.Clear();
                    if (!set.Enabled) state = "Disabled";
                    else state = Decide(ac, col, target);
                }
            }
            if (ac == null) prevAc = null;
            Publish(ac, col, target, state);
            if (Now - lastStatusLogT >= StatusLogSec)
            {
                lastStatusLogT = Now;
                LogStatus(ac, target, state);
            }
        }

        string Decide(AircraftState ac, ModelColumn col, WxState target)
        {
            double now = Now;
            string fr; bool fMode; DateTime fSince;
            lock (forceSync) { fr = forceReason; fMode = forceSetMode; fSince = forceSinceUtc; }
            if (injected == null && fr == null) { fr = "initial"; fMode = true; fSince = DateTime.UtcNow; lock (forceSync) { forceReason = fr; forceSetMode = true; forceSinceUtc = fSince; } }

            WxState next = null;
            string reason = null;
            bool visual = false;
            double acAltM = ac.AltFt / Met.FtPerM;

            if (fr != null)
            {
                // give the model download a moment so the first injection already has winds aloft
                // P3D reports "position changed" before the new position arrives: give the data a few seconds
                if ((DateTime.UtcNow - fSince).TotalSeconds < 4) return "Applying...";
                // wait only while the download can work: after a failure (offline, HTTP 429) apply METAR + average winds aloft now
                if (!grid.HasCoverage(ac.Lat, ac.Lon) && modelFails == 0 && (DateTime.UtcNow - fSince).TotalSeconds < 60)
                {
                    if (!modelBusy) nextModelUtc = DateTime.MinValue;
                    return "Downloading weather for this position...";
                }
                next = target.Clone();
                reason = fr;
                visual = true;
            }
            else
            {
                double since = now - lastInjectT;
                bool settling = now - lastForceT < 120;   // just loaded / repositioned: no need to be gentle yet
                if (since < (settling ? 15 : set.MinUpdateIntervalSec)) { CheckSimMatches(ac, now); return "Live"; }
                double windDiff = WindDiff(injected, target, acAltM, ac.OnGround);
                double tempDiff = Math.Abs(target.TempAt(acAltM) - injected.TempAt(acAltM));
                double qnhDiff = Math.Abs(target.Qnh - injected.Qnh);
                bool visDiff = WxState.VisualDiffers(injected, target);
                bool visualAllowed = now - lastVisualT >= set.CloudMinIntervalMin * 60;
                if (windDiff >= set.WindTriggerKt) reason = Inv.F("wind {0:F1} kt off", windDiff);
                else if (tempDiff >= 2) reason = Inv.F("temperature {0:F1} C off", tempDiff);
                else if (qnhDiff >= (ac.AltFt < 18000 ? 1.0 : 3.0)) reason = Inv.F("pressure {0:F1} hPa off", qnhDiff);
                else if (visDiff && visualAllowed) reason = "clouds/visibility changed";
                else if (since >= set.MaxIntervalMin * 60 && (windDiff >= 1 || tempDiff >= 0.5 || qnhDiff >= 0.5 || visDiff)) reason = "periodic refresh";
                if (settling && reason == null && (windDiff >= 2 || tempDiff >= 1 || visDiff)) reason = "settling after reposition";
                if (reason == null) { CheckSimMatches(ac, now); return "Live"; }
                visual = (visDiff && visualAllowed) || settling;
                next = settling ? target.Clone() : Step(injected, target, visual, acAltM);
            }

            string m = MetarComposer.Compose(next, set);
            if (fr == null && Body(m) == Body(injectedMetar)) { lastInjectT = now; return "Live"; }
            sim.Inject(m, fMode || injected == null);
            if (fr != null) { lock (forceSync) { forceReason = null; forceSetMode = false; } lastForceT = now; }
            injected = next;
            injectedMetar = m;
            lastInjectT = now;
            if (visual) lastVisualT = now;
            lastReason = reason;
            injectCount++;
            mismatchSinceT = -1;
            Log.Info("Inject (" + reason + "): " + m);
            return "Live";
        }

        static string Body(string metar)
        {
            // ignore the timestamp when comparing
            int a = metar.IndexOf(' '), b = a >= 0 ? metar.IndexOf(' ', a + 1) : -1;
            return b > 0 ? metar.Substring(b) : metar;
        }

        /// <summary>Largest wind difference between two profiles, weighted towards the aircraft's altitude.</summary>
        static double WindDiff(WxState a, WxState b, double acAltM, bool onGround)
        {
            var alts = new List<double> { acAltM, acAltM - 600, acAltM + 600, acAltM - 1500, acAltM + 1500, acAltM - 3000, acAltM + 3000, b.GroundM };
            alts.AddRange(b.Aloft.Select(l => l.AltM));
            double max = 0;
            foreach (double h in alts)
            {
                if (h < b.GroundM) continue;
                double au, av, bu, bv;
                a.WindAt(h, out au, out av);
                b.WindAt(h, out bu, out bv);
                double d = Math.Sqrt((au - bu) * (au - bu) + (av - bv) * (av - bv));
                double dist = Math.Abs(h - acAltM);
                double wgt = dist <= 1500 ? 1.0 : dist <= 4000 ? 0.6 : 0.35;
                max = Math.Max(max, d * wgt);
            }
            return max;
        }

        /// <summary>Move from prev towards target, limiting how much wind/temperature/pressure can change at once.</summary>
        WxState Step(WxState prev, WxState target, bool allowVisual, double acAltM)
        {
            var n = target.Clone();
            double u, v;
            Clamp(prev.SfcU, prev.SfcV, target.SfcU, target.SfcV, set.MaxWindStepKt, out u, out v);
            n.SfcU = u; n.SfcV = v;
            foreach (var l in n.Aloft)
            {
                double pu, pv;
                prev.WindAt(l.AltM, out pu, out pv);
                Clamp(pu, pv, l.U, l.V, set.MaxWindStepKt, out u, out v);
                l.U = u; l.V = v;
                l.T = ClampS(prev.TempAt(l.AltM), l.T, set.MaxTempStepC);
                l.Td = Math.Min(l.T, ClampS(prev.DewAt(l.AltM), l.Td, set.MaxTempStepC * 2));
            }
            // layers are limited at their own altitudes; between layers P3D blends by direction, which can add a little.
            // Make sure the change the aircraft actually feels stays within the limit too.
            double au, av, bu, bv;
            prev.WindAt(acAltM, out au, out av);
            n.WindAt(acAltM, out bu, out bv);
            double felt = Math.Sqrt((bu - au) * (bu - au) + (bv - av) * (bv - av));
            if (felt > set.MaxWindStepKt)
            {
                double k = set.MaxWindStepKt / felt;
                n.SfcU = prev.SfcU + (n.SfcU - prev.SfcU) * k;
                n.SfcV = prev.SfcV + (n.SfcV - prev.SfcV) * k;
                foreach (var l in n.Aloft)
                {
                    double pu, pv;
                    prev.WindAt(l.AltM, out pu, out pv);
                    l.U = pu + (l.U - pu) * k;
                    l.V = pv + (l.V - pv) * k;
                }
            }
            n.SfcT = ClampS(prev.SfcT, target.SfcT, set.MaxTempStepC);
            n.SfcTd = Math.Min(n.SfcT, ClampS(prev.SfcTd, target.SfcTd, set.MaxTempStepC * 2));
            n.Qnh = ClampS(prev.Qnh, target.Qnh, set.MaxQnhStepHpa);
            if (!allowVisual)
            {
                n.Clouds = prev.Clouds.Select(c => c.Clone()).ToList();
                n.VisM = prev.VisM;
                n.Wx = new List<string>(prev.Wx);
            }
            return n;
        }

        static void Clamp(double pu, double pv, double tu, double tv, double maxStep, out double u, out double v)
        {
            double du = tu - pu, dv = tv - pv, d = Math.Sqrt(du * du + dv * dv);
            if (d > maxStep) { du *= maxStep / d; dv *= maxStep / d; }
            u = pu + du; v = pv + dv;
        }

        static double ClampS(double p, double t, double max) { return p + Math.Max(-max, Math.Min(max, t - p)); }

        /// <summary>Self-check: if the simulator's wind/temperature stop matching what we injected, re-assert.</summary>
        void CheckSimMatches(AircraftState ac, double now)
        {
            if (injected == null || now - lastInjectT < 10) return;
            double eu, ev, su, sv;
            double altM = ac.AltFt / Met.FtPerM;
            injected.WindAt(altM, out eu, out ev);
            Met.ToUV(ac.WindDir, ac.WindKt, out su, out sv);
            double wd = Math.Sqrt((eu - su) * (eu - su) + (ev - sv) * (ev - sv));
            double td = Math.Abs(injected.TempAt(altM) - ac.TempC);
            bool bad = wd > 10 + injected.GustKt || td > 5;
            if (!bad) { mismatchSinceT = -1; return; }
            if (mismatchSinceT < 0) { mismatchSinceT = now; return; }
            if (now - mismatchSinceT > 30 && (DateTime.UtcNow - lastModeReassertUtc).TotalSeconds > 120)
            {
                lastModeReassertUtc = DateTime.UtcNow;
                Log.Warn(Inv.F("Simulator weather differs from injected (wind {0:F0} kt, temp {1:F0} C off) - re-applying", wd, td));
                mismatchSinceT = -1;
                RequestForce("simulator weather was overridden", true);
            }
        }

        void DetectJump(AircraftState ac)
        {
            var p = prevAc;
            prevAc = ac;
            if (p == null) return;
            double dt = Math.Max(1, (ac.Utc - p.Utc).TotalSeconds);
            double dist = Geo.DistNm(p.Lat, p.Lon, ac.Lat, ac.Lon);
            if (dist > 20 + dt * 0.5 || Math.Abs(ac.AltFt - p.AltFt) > 8000 + dt * 150)
            {
                Log.Info(Inv.F("Aircraft moved {0:F0} nm / {1:F0} ft in {2:F0} s", dist, ac.AltFt - p.AltFt, dt));
                RequestForce("aircraft moved", false);
                if (!modelBusy && modelFails == 0) nextModelUtc = DateTime.MinValue;
                trackHist.Clear();
                track = null;
            }
        }

        void UpdateTrack(AircraftState ac)
        {
            if (ac == null) return;
            if (trackHist.Count == 0 || (ac.Utc - trackHist.Last().Utc).TotalSeconds >= 20) trackHist.Enqueue(ac);
            while (trackHist.Count > 12) trackHist.Dequeue();
            var first = trackHist.Peek();
            double d = Geo.DistNm(first.Lat, first.Lon, ac.Lat, ac.Lon);
            if (d > 3 && !ac.OnGround) track = Geo.BearingDeg(first.Lat, first.Lon, ac.Lat, ac.Lon);
            else if (ac.OnGround) track = null;
        }

        void ScheduleDownloads(AircraftState ac)
        {
            var nowUtc = DateTime.UtcNow;
            if (!metarBusy && nowUtc >= nextMetarUtc)
            {
                metarBusy = true;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    bool ok = false;
                    try { ok = metar.Refresh(); }
                    catch (Exception e) { Log.Error("METAR refresh: " + e); }
                    finally
                    {
                        metarFails = ok ? 0 : metarFails + 1;
                        nextMetarUtc = DateTime.UtcNow + (ok ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, metarFails - 1))));
                        metarBusy = false;
                    }
                });
            }
            if (ac != null && !modelBusy && nowUtc >= nextModelUtc)
            {
                var missing = grid.MissingNodes(ac.Lat, ac.Lon, track, TimeSpan.FromHours(3), 30);
                if (missing.Count > 0)
                {
                    modelBusy = true;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        bool ok = false;
                        try { ok = grid.Fetch(missing); }
                        catch (Exception e) { Log.Error("Model fetch: " + e); }
                        finally
                        {
                            modelFails = ok ? 0 : modelFails + 1;
                            bool limited = grid.LastError != null && grid.LastError.Contains("429");
                            nextModelUtc = DateTime.UtcNow + (ok ? TimeSpan.FromSeconds(35) : limited ? TimeSpan.FromMinutes(3) : TimeSpan.FromSeconds(Math.Min(300, 20 * Math.Pow(2, modelFails - 1))));
                            modelBusy = false;
                        }
                    });
                }
                else nextModelUtc = nowUtc + TimeSpan.FromSeconds(20);
            }
            if (ac != null && (nowUtc - lastPruneUtc).TotalMinutes > 10)
            {
                grid.Prune(ac.Lat, ac.Lon, 2500);
                lastPruneUtc = nowUtc;
            }
        }

        void LogStatus(AircraftState ac, WxState target, string state)
        {
            if (ac == null) { Log.Info("Status: " + state + (sim.Connected ? "" : " (simulator not connected)")); return; }
            double altM = ac.AltFt / Met.FtPerM, u, v, d, sp;
            string real = "", inj = "";
            if (target != null) { target.WindAt(altM, out u, out v); Met.FromUV(u, v, out d, out sp); real = Inv.F(" real {0:000}/{1:F0} {2:F0}C", d, sp, target.TempAt(altM)); }
            if (injected != null) { injected.WindAt(altM, out u, out v); Met.FromUV(u, v, out d, out sp); inj = Inv.F(" injected {0:000}/{1:F0} {2:F0}C", d, sp, injected.TempAt(altM)); }
            Log.Info(Inv.F("Status: {0} pos {1:F3},{2:F3} {3:F0}ft sim {4:000}/{5:F0} {6:F0}C{7}{8} metar {9} nodes {10}{11}",
                state, ac.Lat, ac.Lon, ac.AltFt, ac.WindDir, ac.WindKt, ac.TempC, real, inj, metar.Stations.Length, grid.NodeCount,
                target != null ? " [" + target.Source + "]" : ""));
        }

        void Publish(AircraftState ac, ModelColumn col, WxState target, string state)
        {
            status = new EngineStatus
            {
                Enabled = set.Enabled,
                SimConnected = sim.Connected,
                SimName = sim.SimName,
                Ac = ac,
                TrackDeg = track,
                MetarCount = metar.Stations.Length,
                MetarTime = metar.LastSuccessUtc,
                MetarError = metar.LastError,
                ModelNodes = grid.NodeCount,
                ModelTime = grid.LastSuccessUtc,
                ModelError = grid.LastError,
                ModelCoverage = col != null,
                ModelStale = col != null && col.Stale,
                Target = target,
                Injected = injected,
                InjectedMetar = injectedMetar,
                LastInjectUtc = sim.LastInjectUtc,
                LastReason = lastReason,
                InjectCount = injectCount,
                State = state
            };
        }

        // ---------------- offline test helper ----------------
        /// <summary>Downloads data and prints the METAR that would be injected at a position (no simulator needed).</summary>
        public static string Preview(double lat, double lon, double altFt, double groundFt, double? trackDeg)
        {
            var s = Settings.Load();
            var m = new MetarStore();
            if (!m.Refresh()) m.LoadDiskCache();
            var g = new ModelGrid();
            g.LoadDiskCache();
            var miss = g.MissingNodes(lat, lon, trackDeg, TimeSpan.FromHours(3), 30);
            g.Fetch(miss);
            var col = g.ColumnAt(lat, lon, DateTime.UtcNow);
            string cs = null;
            var w = WxBuilder.Build(lat, lon, groundFt / Met.FtPerM, col, m.Stations, s, ref cs);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Source: " + w.Source);
            sb.AppendLine(MetarComposer.Compose(w, s));
            for (int fl = 0; fl <= 450; fl += 50)
            {
                double u, v, d, sp;
                double h = fl * 100 / Met.FtPerM;
                w.WindAt(h, out u, out v);
                Met.FromUV(u, v, out d, out sp);
                sb.AppendLine(Inv.F("FL{0:000}  {1:000}/{2:000}  {3,6:F1}C  ISA{4:+0;-0}", fl, d, sp, w.TempAt(h), w.TempAt(h) - Met.IsaTempC(h)));
            }
            return sb.ToString();
        }
    }
}
