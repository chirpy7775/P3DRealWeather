using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using LockheedMartin.Prepar3D.SimConnect;

namespace P3DRealWeather
{
    sealed class AircraftState
    {
        public double Lat, Lon, AltFt, GroundFt, AglFt, WindDir, WindKt, TempC, SlpHpa;
        public bool OnGround, InCloud;
        public DateTime Utc;
    }

    /// <summary>
    /// Owns the SimConnect connection on its own thread. Reconnects forever, never throws to the caller.
    /// All SimConnect calls happen on this thread (SimConnect is not thread safe).
    /// </summary>
    sealed class SimLink
    {
        enum DEF { Ac }
        enum REQ { Ac, Ping }
        enum EVT { SimStart, FlightLoaded, PositionChanged, WeatherMode, Crashed, Pause, Sim, FlightSaved }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct AcData { public double lat, lon, alt, gnd, agl, onGround, wdir, wkt, temp, slp, inCloud; }

        readonly ConcurrentQueue<Action<SimConnect>> outq = new ConcurrentQueue<Action<SimConnect>>();
        Thread thread;
        volatile bool stop, quit;
        volatile AircraftState ac;
        DateTime lastAlive, lastPing;

        public volatile bool Connected;
        /// <summary>Simulation paused / a flight is running (not in the menus).</summary>
        public volatile bool Paused, SimRunning;
        public string SimName = "";
        public AircraftState Aircraft { get { return ac; } }
        public DateTime LastInjectUtc { get; private set; }

        /// <summary>Raised on the SimConnect thread: connected, disconnected, flightloaded, positionchanged, simstart, weathermode:N, invalidmetar.</summary>
        public event Action<string> SimEvent;

        public void Start()
        {
            thread = new Thread(Loop) { IsBackground = true, Name = "SimConnect" };
            thread.Start();
        }

        public void Stop()
        {
            stop = true;
            if (thread != null) thread.Join(3000);
        }

        /// <summary>Queue a global weather injection.</summary>
        public void Inject(string metar, bool setGlobalMode)
        {
            outq.Enqueue(sc =>
            {
                if (setGlobalMode)
                {
                    sc.WeatherSetModeGlobal();
                    sc.WeatherSetDynamicUpdateRate(0);
                }
                sc.WeatherSetObservation(0, metar);
                LastInjectUtc = DateTime.UtcNow;
            });
        }

        /// <summary>Queue a flight save; P3D answers with the "flightsaved:path" event.</summary>
        public void SaveFlight(string name, string title, string description)
        {
            outq.Enqueue(sc => sc.FlightSave(name, title, description, 0));
        }

        void Raise(string e)
        {
            var h = SimEvent;
            if (h == null) return;
            try { h(e); } catch (Exception ex) { Log.Error("event handler: " + ex); }
        }

        void Loop()
        {
            bool loggedWaiting = false;
            while (!stop)
            {
                SimConnect sc = null;
                var ev = new AutoResetEvent(false);
                try
                {
                    try { sc = new SimConnect("P3DRealWeather", IntPtr.Zero, 0, ev, 0); }
                    catch (COMException)
                    {
                        if (!loggedWaiting) { Log.Info("Waiting for Prepar3D..."); loggedWaiting = true; }
                        Sleep(5000);
                        continue;
                    }
                    loggedWaiting = false;
                    quit = false;
                    Setup(sc);
                    lastAlive = lastPing = DateTime.UtcNow;
                    while (!stop && !quit)
                    {
                        if (ev.WaitOne(250)) sc.ReceiveMessage();
                        Action<SimConnect> a;
                        while (outq.TryDequeue(out a)) a(sc);
                        var now = DateTime.UtcNow;
                        if (now - lastPing > TimeSpan.FromSeconds(15))
                        {
                            sc.RequestSystemState(REQ.Ping, "Sim");
                            lastPing = now;
                        }
                        if (now - lastAlive > TimeSpan.FromSeconds(60))
                        {
                            Log.Warn("Simulator not responding for 60 s, reconnecting");
                            break;
                        }
                    }
                }
                catch (Exception e)
                {
                    Log.Warn("SimConnect connection lost: " + e.Message);
                }
                finally
                {
                    bool was = Connected;
                    Connected = false;
                    Paused = SimRunning = false;
                    ac = null;
                    Action<SimConnect> dummy;
                    while (outq.TryDequeue(out dummy)) { }
                    if (sc != null) { try { sc.Dispose(); } catch { } }
                    ev.Dispose();
                    if (was) { Log.Info("Disconnected from simulator"); Raise("disconnected"); }
                }
                if (!stop) Sleep(3000);
            }
        }

        void Sleep(int ms)
        {
            for (int i = 0; i < ms / 100 && !stop; i++) Thread.Sleep(100);
        }

        void Setup(SimConnect sc)
        {
            sc.OnRecvOpen += (s, d) =>
            {
                SimName = Inv.F("{0} {1}.{2}", d.szApplicationName.Replace("®", ""), d.dwApplicationVersionMajor, d.dwApplicationVersionMinor);
                Connected = true;
                lastAlive = DateTime.UtcNow;
                Log.Info("Connected to " + SimName);
                Raise("connected");
            };
            sc.OnRecvQuit += (s, d) => { Log.Info("Simulator is closing"); quit = true; };
            sc.OnRecvException += (s, d) =>
            {
                var ex = (SIMCONNECT_EXCEPTION)d.dwException;
                Log.Warn("SimConnect exception " + ex + " (send " + d.dwSendID + ")");
                if (ex == SIMCONNECT_EXCEPTION.WEATHER_INVALID_METAR) Raise("invalidmetar");
            };
            sc.OnRecvSimobjectData += (s, d) =>
            {
                if (d.dwRequestID != (uint)REQ.Ac || d.dwData == null || d.dwData.Length == 0) return;
                var a = (AcData)d.dwData[0];
                lastAlive = DateTime.UtcNow;
                ac = new AircraftState
                {
                    Lat = a.lat, Lon = a.lon, AltFt = a.alt, GroundFt = a.gnd, AglFt = a.agl, OnGround = a.onGround > 0.5,
                    WindDir = a.wdir, WindKt = a.wkt, TempC = a.temp, SlpHpa = a.slp, InCloud = a.inCloud > 0.5, Utc = DateTime.UtcNow
                };
            };
            sc.OnRecvSystemState += (s, d) => { lastAlive = DateTime.UtcNow; };
            sc.OnRecvEvent += (s, d) =>
            {
                lastAlive = DateTime.UtcNow;
                switch ((EVT)d.uEventID)
                {
                    case EVT.SimStart: Raise("simstart"); break;
                    case EVT.PositionChanged: Raise("positionchanged"); break;
                    case EVT.Crashed: Raise("positionchanged"); break;
                    case EVT.Pause: Paused = d.dwData != 0; break;
                    case EVT.Sim: SimRunning = d.dwData != 0; break;
                }
            };
            sc.OnRecvEventFilename += (s, d) =>
            {
                lastAlive = DateTime.UtcNow;
                if ((EVT)d.uEventID == EVT.FlightLoaded) { Log.Info("Flight loaded: " + d.szFileName); Raise("flightloaded"); }
                else if ((EVT)d.uEventID == EVT.FlightSaved) Raise("flightsaved:" + d.szFileName);
            };
            sc.OnRecvEventWeatherMode += (s, d) => { lastAlive = DateTime.UtcNow; Raise("weathermode:" + d.dwData); };

            string[] vars =
            {
                "PLANE LATITUDE", "degrees", "PLANE LONGITUDE", "degrees", "PLANE ALTITUDE", "feet", "GROUND ALTITUDE", "feet",
                "PLANE ALT ABOVE GROUND", "feet", "SIM ON GROUND", "bool", "AMBIENT WIND DIRECTION", "degrees", "AMBIENT WIND VELOCITY", "knots",
                "AMBIENT TEMPERATURE", "celsius", "SEA LEVEL PRESSURE", "millibars", "AMBIENT IN CLOUD", "bool"
            };
            for (int i = 0; i < vars.Length; i += 2)
                sc.AddToDataDefinition(DEF.Ac, vars[i], vars[i + 1], SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<AcData>(DEF.Ac);
            sc.RequestDataOnSimObject(REQ.Ac, DEF.Ac, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.SECOND, 0, 0, 0, 0);

            sc.SubscribeToSystemEvent(EVT.SimStart, "SimStart");
            sc.SubscribeToSystemEvent(EVT.FlightLoaded, "FlightLoaded");
            sc.SubscribeToSystemEvent(EVT.PositionChanged, "PositionChanged");
            sc.SubscribeToSystemEvent(EVT.WeatherMode, "WeatherModeChanged");
            sc.SubscribeToSystemEvent(EVT.Crashed, "CrashReset");
            sc.SubscribeToSystemEvent(EVT.Pause, "Pause");   // both also report the current state right away
            sc.SubscribeToSystemEvent(EVT.Sim, "Sim");
            sc.SubscribeToSystemEvent(EVT.FlightSaved, "FlightSaved");
        }
    }
}
