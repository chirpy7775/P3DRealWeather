using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;

namespace P3DRealWeather
{
    static class Program
    {
        const string SimConnectDll = "LockheedMartin.Prepar3D.SimConnect";

        [STAThread]
        static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbedded;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("Unhandled exception: " + e.ExceptionObject);
            return Run(args);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int Run(string[] args)
        {
            if (args.Length >= 3 && args[0] == "--preview")
            {
                Log.ToConsole = false;
                double lat = double.Parse(args[1], CultureInfo.InvariantCulture), lon = double.Parse(args[2], CultureInfo.InvariantCulture);
                double alt = args.Length > 3 ? double.Parse(args[3], CultureInfo.InvariantCulture) : 35000;
                double gnd = args.Length > 4 ? double.Parse(args[4], CultureInfo.InvariantCulture) : 0;
                double? trk = args.Length > 5 ? (double?)double.Parse(args[5], CultureInfo.InvariantCulture) : null;
                Console.WriteLine(Engine.Preview(lat, lon, alt, gnd, trk));
                return 0;
            }

            bool created;
            using (var mutex = new Mutex(true, "P3DRealWeather_SingleInstance", out created))
            {
                if (!created)
                {
                    if (Array.IndexOf(args, "--console") < 0)
                        MessageBox.Show("P3DRealWeather is already running.", "P3DRealWeather", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }
                var settings = Settings.Load();
                var engine = new Engine(settings);

                if (Array.IndexOf(args, "--console") >= 0)
                {
                    Log.ToConsole = true;
                    Engine.StatusLogSec = 30;
                    int seconds = 0;
                    int i = Array.IndexOf(args, "--seconds");
                    if (i >= 0 && i + 1 < args.Length) seconds = int.Parse(args[i + 1]);
                    engine.Start();
                    var end = DateTime.UtcNow.AddSeconds(seconds > 0 ? seconds : int.MaxValue / 2);
                    string stopFile = Path.Combine(Paths.DataDir, "P3DRealWeather.stop");
                    while (DateTime.UtcNow < end && !File.Exists(stopFile)) Thread.Sleep(500);
                    try { File.Delete(stopFile); } catch { }
                    engine.Stop();
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Error("UI exception: " + e.Exception);
                engine.Start();
                Application.Run(new MainForm(engine));
                engine.Stop();
                return 0;
            }
        }

        /// <summary>The P3D managed SimConnect assembly is embedded in the exe; extract it once to %LOCALAPPDATA% and load it.</summary>
        static Assembly ResolveEmbedded(object sender, ResolveEventArgs e)
        {
            if (!e.Name.StartsWith(SimConnectDll, StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                using (var rs = Assembly.GetExecutingAssembly().GetManifestResourceStream(SimConnectDll + ".dll"))
                {
                    if (rs == null) return null;
                    var bytes = new byte[rs.Length];
                    int off = 0;
                    while (off < bytes.Length) { int n = rs.Read(bytes, off, bytes.Length - off); if (n <= 0) break; off += n; }
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P3DRealWeather", "lib_" + bytes.Length);
                    string path = Path.Combine(dir, SimConnectDll + ".dll");
                    if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length)
                    {
                        Directory.CreateDirectory(dir);
                        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        File.WriteAllBytes(tmp, bytes);
                        try { if (File.Exists(path)) File.Delete(path); File.Move(tmp, path); }
                        catch { try { File.Delete(tmp); } catch { } }
                    }
                    return Assembly.LoadFrom(path);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Cannot load SimConnect library: " + ex.Message);
                return null;
            }
        }
    }
}
