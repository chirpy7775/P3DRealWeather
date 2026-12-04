// Test helper: flies the user aircraft (in slew) along a great circle and records the simulator's ambient wind every second.
// usage: mover route lat1 lon1 lat2 lon2 altFt gsKt durationSec csvFile [shotEverySec]
//        mover sweep lat lon fromFt toFt stepFt holdMs
using System; using System.Threading; using System.Runtime.InteropServices; using System.IO; using System.Globalization; using System.Text;
using LockheedMartin.Prepar3D.SimConnect;
enum DEF { Pos, LL, Init } enum REQ { Pos } enum EV { SlewOn, Grp }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct Pos { public double lat, lon, alt, gnd, wdir, wvel, temp, slp, incloud; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct LL { public double lat, lon, alt; }
class M {
  static Pos last; static int nData; static SimConnect sc; static AutoResetEvent ev = new AutoResetEvent(false);
  static CultureInfo C = CultureInfo.InvariantCulture;
  static void Pump(int ms) { var end = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < end) { if (ev.WaitOne(50)) sc.ReceiveMessage(); } }
  static double D(string s) { return double.Parse(s, C); }
  static int Main(string[] a) {
    Thread.CurrentThread.CurrentCulture = C;
    sc = new SimConnect("mover", IntPtr.Zero, 0, ev, 0);
    sc.OnRecvSimobjectData += (s, d) => { last = (Pos)d.dwData[0]; nData++; };
    string[] v = {"PLANE LATITUDE","degrees","PLANE LONGITUDE","degrees","PLANE ALTITUDE","feet","GROUND ALTITUDE","feet","AMBIENT WIND DIRECTION","degrees","AMBIENT WIND VELOCITY","knots","AMBIENT TEMPERATURE","celsius","SEA LEVEL PRESSURE","millibars","AMBIENT IN CLOUD","bool"};
    for (int i = 0; i < v.Length; i += 2) sc.AddToDataDefinition(DEF.Pos, v[i], v[i+1], SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
    sc.RegisterDataDefineStruct<Pos>(DEF.Pos);
    foreach (var n in new[]{"PLANE LATITUDE","PLANE LONGITUDE"}) sc.AddToDataDefinition(DEF.LL, n, "degrees", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
    sc.AddToDataDefinition(DEF.LL, "PLANE ALTITUDE", "feet", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
    sc.RegisterDataDefineStruct<LL>(DEF.LL);
    sc.AddToDataDefinition(DEF.Init, "Initial Position", null, SIMCONNECT_DATATYPE.INITPOSITION, 0, SimConnect.SIMCONNECT_UNUSED);
    sc.MapClientEventToSimEvent(EV.SlewOn, "SLEW_ON");
    sc.RequestDataOnSimObject(REQ.Pos, DEF.Pos, 0, SIMCONNECT_PERIOD.VISUAL_FRAME, 0, 0, 0, 0);
    Pump(1000);
    if (a[0] == "sweep") {
      double lat = D(a[1]), lon = D(a[2]), f = D(a[3]), t = D(a[4]), st = D(a[5]); int hold = int.Parse(a[6]);
      sc.TransmitClientEvent(0, EV.SlewOn, 0, EV.Grp, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
      for (double h = f; h <= t; h += st) { sc.SetDataOnSimObject(DEF.LL, 0, 0, new LL { lat = lat, lon = lon, alt = h }); Pump(hold);
        Console.WriteLine(string.Format(C, "SWEEP alt {0,6:F0} wind {1:000}/{2,5:F1} T {3,6:F1} SLP {4:F1}", last.alt, last.wdir, last.wvel, last.temp, last.slp)); }
      return 0;
    }
    // route
    double la1 = D(a[1]), lo1 = D(a[2]), la2 = D(a[3]), lo2 = D(a[4]), alt = D(a[5]), gs = D(a[6]); int dur = int.Parse(a[7]); string csv = a[8];
    int shotEvery = a.Length > 9 ? int.Parse(a[9]) : 0;
    double total = Dist(la1, lo1, la2, lo2);
    sc.SetDataOnSimObject(DEF.Init, 0, 0, new SIMCONNECT_DATA_INITPOSITION { Latitude = la1, Longitude = lo1, Altitude = alt, Heading = Brg(la1, lo1, la2, lo2), OnGround = 0, Airspeed = 250 });
    Pump(4000);
    sc.TransmitClientEvent(0, EV.SlewOn, 0, EV.Grp, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
    Pump(1000);
    var sb = new StringBuilder("t,lat,lon,alt,wdir,wkt,temp,slp,incloud\n");
    double pu = double.NaN, pv = 0, maxStep = 0; int n2 = 0, n5 = 0, n10 = 0, changes = 0;
    var t0 = DateTime.UtcNow; int lastShot = 0;
    for (int sec = 0; sec <= dur; sec++) {
      double frac = Math.Min(1, gs * sec / 3600.0 / total);
      double lat, lon; Interp(la1, lo1, la2, lo2, frac, out lat, out lon);
      sc.SetDataOnSimObject(DEF.LL, 0, 0, new LL { lat = lat, lon = lon, alt = alt });
      var target = t0.AddSeconds(sec + 1);
      while (DateTime.UtcNow < target) { if (ev.WaitOne(50)) sc.ReceiveMessage(); }
      double r = last.wdir * Math.PI / 180, u = -last.wvel * Math.Sin(r), vv = -last.wvel * Math.Cos(r);
      if (!double.IsNaN(pu)) { double dd = Math.Sqrt((u-pu)*(u-pu)+(vv-pv)*(vv-pv)); if (dd > 0.3) changes++; if (dd > 2) n2++; if (dd > 5) n5++; if (dd > 10) n10++; maxStep = Math.Max(maxStep, dd); }
      pu = u; pv = vv;
      sb.AppendFormat(C, "{0},{1:F4},{2:F4},{3:F0},{4:F0},{5:F1},{6:F1},{7:F1},{8}\n", sec, last.lat, last.lon, last.alt, last.wdir, last.wvel, last.temp, last.slp, last.incloud);
      if (shotEvery > 0 && sec - lastShot >= shotEvery) { lastShot = sec; sc.CaptureImage("route_" + sec.ToString("00000"), Path.GetFullPath("shots"), 2, null, false); }
      if (sec % 60 == 0) { File.WriteAllText(csv, sb.ToString()); Console.WriteLine(string.Format(C, "t={0} pos {1:F2},{2:F2} wind {3:000}/{4:F0} T {5:F0} maxStep {6:F1} >2kt:{7} >5kt:{8}", sec, lat, lon, last.wdir, last.wvel, last.temp, maxStep, n2, n5)); }
    }
    File.WriteAllText(csv, sb.ToString());
    Console.WriteLine(string.Format(C, "SUMMARY seconds={0} dist={1:F0}nm windChanges={2} maxStep1s={3:F1}kt steps>2kt={4} >5kt={5} >10kt={6}", dur, Math.Min(total, gs*dur/3600.0), changes, maxStep, n2, n5, n10));
    return 0;
  }
  static double R(double d) { return d * Math.PI / 180; }
  static double Dist(double a1, double o1, double a2, double o2) { return 3440.065 * Math.Acos(Math.Min(1, Math.Sin(R(a1))*Math.Sin(R(a2)) + Math.Cos(R(a1))*Math.Cos(R(a2))*Math.Cos(R(o2-o1)))); }
  static double Brg(double a1, double o1, double a2, double o2) { double y = Math.Sin(R(o2-o1))*Math.Cos(R(a2)), x = Math.Cos(R(a1))*Math.Sin(R(a2)) - Math.Sin(R(a1))*Math.Cos(R(a2))*Math.Cos(R(o2-o1)); return (Math.Atan2(y, x)*180/Math.PI + 360) % 360; }
  static void Interp(double a1, double o1, double a2, double o2, double f, out double lat, out double lon) {
    double d = Dist(a1, o1, a2, o2) / 3440.065; if (d < 1e-9) { lat = a1; lon = o1; return; }
    double A = Math.Sin((1-f)*d)/Math.Sin(d), B = Math.Sin(f*d)/Math.Sin(d);
    double x = A*Math.Cos(R(a1))*Math.Cos(R(o1)) + B*Math.Cos(R(a2))*Math.Cos(R(o2));
    double y = A*Math.Cos(R(a1))*Math.Sin(R(o1)) + B*Math.Cos(R(a2))*Math.Sin(R(o2));
    double z = A*Math.Sin(R(a1)) + B*Math.Sin(R(a2));
    lat = Math.Atan2(z, Math.Sqrt(x*x+y*y))*180/Math.PI; lon = Math.Atan2(y, x)*180/Math.PI; }
}
