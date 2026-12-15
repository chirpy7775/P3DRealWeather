using System;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace P3DRealWeather
{
    sealed class MainForm : Form
    {
        readonly Engine engine;
        readonly CheckBox chkEnabled;
        readonly Button btnUpdate;
        readonly Label lblState;
        readonly TextBox txtStatus, txtLog;
        Label lblAutoSave;
        Button btnSaveNow;
        readonly Timer timer;
        int logVersion = -1;
        string lastStatus = "";

        public MainForm(Engine engine)
        {
            this.engine = engine;
            Text = "P3DRealWeather - real weather for Prepar3D";
            ClientSize = new Size(820, 640);
            MinimumSize = new Size(640, 480);
            Font = new Font("Segoe UI", 9f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var top = new Panel { Dock = DockStyle.Top, Height = 64, Padding = new Padding(8) };
            chkEnabled = new CheckBox
            {
                Appearance = Appearance.Button, Width = 250, Height = 46, Left = 8, Top = 9, TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 12f, FontStyle.Bold), FlatStyle = FlatStyle.Flat, Checked = engine.Settings.Enabled
            };
            chkEnabled.CheckedChanged += (s, e) => { engine.SetEnabled(chkEnabled.Checked); PaintToggle(); };
            btnUpdate = new Button { Text = "Update now", Width = 110, Height = 46, Left = 266, Top = 9 };
            btnUpdate.Click += (s, e) => engine.UpdateNow();
            lblState = new Label { Left = 390, Top = 9, Height = 46, Width = 420, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 11f, FontStyle.Bold) };
            top.Controls.AddRange(new Control[] { chkEnabled, btnUpdate, lblState });

            var tabs = new TabControl { Dock = DockStyle.Fill };
            var tStatus = new TabPage("Status");
            var tLog = new TabPage("Log");
            var tSet = new TabPage("Settings");
            var tSave = new TabPage("AutoSave");
            tabs.TabPages.AddRange(new[] { tStatus, tLog, tSet, tSave });

            txtStatus = MakeText();
            tStatus.Controls.Add(txtStatus);
            txtLog = MakeText();
            tLog.Controls.Add(txtLog);
            BuildSettings(tSet);
            BuildAutoSave(tSave);

            Controls.Add(tabs);
            Controls.Add(top);
            PaintToggle();

            timer = new Timer { Interval = 1000 };
            timer.Tick += (s, e) => RefreshUi();
            timer.Start();
            RefreshUi();
        }

        static TextBox MakeText()
        {
            return new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = new Font("Consolas", 9.5f), BackColor = Color.White
            };
        }

        void PaintToggle()
        {
            chkEnabled.Text = chkEnabled.Checked ? "REAL WEATHER: ON" : "REAL WEATHER: OFF";
            chkEnabled.BackColor = chkEnabled.Checked ? Color.FromArgb(46, 160, 67) : Color.FromArgb(170, 170, 170);
            chkEnabled.ForeColor = Color.White;
        }

        void BuildSettings(TabPage page)
        {
            var s = engine.Settings;
            var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(10) };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 430));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            Action<string, decimal, decimal, decimal, int, Action<decimal>> num = (label, val, min, max, dec, apply) =>
            {
                var l = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) };
                var n = new NumericUpDown { Minimum = min, Maximum = max, DecimalPlaces = dec, Value = Math.Max(min, Math.Min(max, val)), Width = 90, Increment = dec > 0 ? 0.5m : 1m };
                n.ValueChanged += (o, e) => { apply(n.Value); s.Save(); };
                p.Controls.Add(l); p.Controls.Add(n);
            };
            Action<string, bool, Action<bool>> chk = (label, val, apply) =>
            {
                var c = new CheckBox { Text = label, Checked = val, AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
                c.CheckedChanged += (o, e) => { apply(c.Checked); s.Save(); };
                p.Controls.Add(c); p.SetColumnSpan(c, 2);
            };
            num("Minimum time between injections, seconds", s.MinUpdateIntervalSec, 15, 1800, 0, v => s.MinUpdateIntervalSec = (int)v);
            num("Update when wind near aircraft is off by, knots", (decimal)s.WindTriggerKt, 1, 30, 1, v => s.WindTriggerKt = (double)v);
            num("Largest wind change per injection, knots", (decimal)s.MaxWindStepKt, 1, 50, 1, v => s.MaxWindStepKt = (double)v);
            num("Largest temperature change per injection, C", (decimal)s.MaxTempStepC, 0.5m, 20, 1, v => s.MaxTempStepC = (double)v);
            num("Clouds/visibility may change at most every, minutes", s.CloudMinIntervalMin, 1, 120, 0, v => s.CloudMinIntervalMin = (int)v);
            num("Refresh at least every, minutes", s.MaxIntervalMin, 2, 240, 0, v => s.MaxIntervalMin = (int)v);
            num("Use airport METAR clouds within, nm", (decimal)s.MetarCloudRadiusNm, 5, 100, 0, v => s.MetarCloudRadiusNm = (double)v);
            chk("Gusts near the ground (P3D gusts make the wind jumpy)", s.Gusts, v => s.Gusts = v);
            chk("Light turbulence inside clouds", s.CloudTurbulence, v => s.CloudTurbulence = v);
            chk("Icing in clouds", s.Icing, v => s.Icing = v);
            var note = new Label
            {
                AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(3, 16, 3, 3), ForeColor = Color.DimGray,
                Text = "Settings are saved to P3DRealWeather.ini next to the program and apply immediately.\r\n" +
                       "Every injection may make Prepar3D redraw the clouds, so the program only injects when the real weather " +
                       "around the aircraft has really changed, and moves the wind in small steps so the autopilot is never upset."
            };
            p.Controls.Add(note); p.SetColumnSpan(note, 2);
            page.Controls.Add(p);
        }

        void BuildAutoSave(TabPage page)
        {
            var s = engine.Settings;
            var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(10) };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 430));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            var on = new CheckBox { Text = "Save the flight automatically", Checked = s.AutoSaveEnabled, AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
            on.CheckedChanged += (o, e) => { s.AutoSaveEnabled = on.Checked; s.Save(); Log.Info(on.Checked ? "Autosave ENABLED" : "Autosave DISABLED"); };
            p.Controls.Add(on); p.SetColumnSpan(on, 2);
            Action<string, int, int, int, Action<int>> num = (label, val, min, max, apply) =>
            {
                var n = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, val)), Width = 90 };
                n.ValueChanged += (o, e) => { apply((int)n.Value); s.Save(); };
                p.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) });
                p.Controls.Add(n);
            };
            num("Save every, minutes of flying", s.AutoSaveIntervalMin, 1, 240, v => s.AutoSaveIntervalMin = v);
            num("Keep this many autosaves (older ones are deleted)", s.AutoSaveFiles, 1, 100, v => s.AutoSaveFiles = v);
            var ground = new CheckBox { Text = "Also save while on the ground", Checked = s.AutoSaveOnGround, AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
            ground.CheckedChanged += (o, e) => { s.AutoSaveOnGround = ground.Checked; s.Save(); };
            p.Controls.Add(ground); p.SetColumnSpan(ground, 2);
            btnSaveNow = new Button { Text = "Save flight now", AutoSize = true, Enabled = false, Margin = new Padding(3, 12, 3, 3) };
            btnSaveNow.Click += (o, e) => engine.AutoSave.SaveNow();
            p.Controls.Add(btnSaveNow); p.SetColumnSpan(btnSaveNow, 2);
            lblAutoSave = new Label { AutoSize = true, Font = new Font("Consolas", 9.5f), Margin = new Padding(3, 16, 3, 3) };
            p.Controls.Add(lblAutoSave); p.SetColumnSpan(lblAutoSave, 2);
            var note = new Label
            {
                AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(3, 16, 3, 3), ForeColor = Color.DimGray,
                Text = "Flights are saved as \"" + AutoSave.Prefix + "<date> <time>\" in the simulator's flights folder and can be loaded " +
                       "like any saved flight. Only time actually flying counts: pause, menus and (unless enabled) ground time do not. " +
                       "After loading a flight or moving the aircraft the full interval starts again. Only files named \"" + AutoSave.Prefix + "...\" are ever deleted. " +
                       "\"Save flight now\" saves as \"" + AutoSave.ManualPrefix + "<date> <time>\" (those files are kept) and starts the autosave interval again."
            };
            p.Controls.Add(note); p.SetColumnSpan(note, 2);
            page.Controls.Add(p);
        }

        void RefreshUi()
        {
            try
            {
                var st = engine.Status;
                if (lblAutoSave.Text != engine.AutoSave.Status) lblAutoSave.Text = engine.AutoSave.Status;
                btnSaveNow.Enabled = engine.AutoSave.CanSaveNow;
                lblState.Text = !st.Enabled ? "Disabled - weather is not touched" : st.State;
                lblState.ForeColor = st.State == "Live" && st.Enabled ? Color.FromArgb(30, 120, 40) : Color.FromArgb(160, 90, 0);
                string text = BuildStatus(st);
                if (text != lastStatus)
                {
                    lastStatus = text;
                    int pos = txtStatus.SelectionStart;
                    txtStatus.Text = text;
                    txtStatus.SelectionStart = Math.Min(pos, text.Length);
                }
                if (Log.Version != logVersion)
                {
                    logVersion = Log.Version;
                    var lines = Log.Recent();
                    txtLog.Text = string.Join("\r\n", lines.Reverse());
                }
            }
            catch (Exception e) { Log.Error("UI refresh: " + e.Message); }
        }

        static string Ago(DateTime t)
        {
            if (t == DateTime.MinValue || t.Year < 2000) return "never";
            var d = DateTime.UtcNow - t;
            if (d.TotalSeconds < 90) return Inv.F("{0:F0} s ago", d.TotalSeconds);
            if (d.TotalMinutes < 120) return Inv.F("{0:F0} min ago", d.TotalMinutes);
            return Inv.F("{0:F1} h ago", d.TotalHours);
        }

        static string Wind(double u, double v)
        {
            double d, s;
            Met.FromUV(u, v, out d, out s);
            return Inv.F("{0:000}/{1:000}", Math.Round(d) % 360 == 0 && s >= 0.5 ? 360 : Math.Round(d) % 360, Math.Round(s));
        }

        static string BuildStatus(EngineStatus st)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Simulator  : " + (st.SimConnected ? "connected - " + st.SimName : "not connected (start Prepar3D, the program connects automatically)"));
            sb.AppendLine(Inv.F("METAR      : {0} stations, updated {1}{2}", st.MetarCount, Ago(st.MetarTime), st.MetarError != null ? "  [last error: " + st.MetarError + "]" : ""));
            sb.AppendLine(Inv.F("Model GFS  : {0} grid nodes, updated {1}{2}{3}", st.ModelNodes, Ago(st.ModelTime),
                st.Ac == null ? "" : st.ModelCoverage ? (st.ModelStale ? "  [forecast running out]" : "  [covers aircraft]") : "  [no data at aircraft yet]",
                st.ModelError != null ? "  [last error: " + st.ModelError + "]" : ""));
            sb.AppendLine(Inv.F("Injections : {0}, last {1}{2}", st.InjectCount, Ago(st.LastInjectUtc), st.LastReason.Length > 0 ? " (" + st.LastReason + ")" : ""));
            sb.AppendLine();
            var a = st.Ac;
            if (a != null)
            {
                double altM = a.AltFt / Met.FtPerM;
                sb.AppendLine(Inv.F("Aircraft   : {0}{1:00.0000} {2}{3:000.0000}  {4:F0} ft  ground {5:F0} ft  {6}{7}",
                    a.Lat >= 0 ? "N" : "S", Math.Abs(a.Lat), a.Lon >= 0 ? "E" : "W", Math.Abs(a.Lon), a.AltFt, a.GroundFt,
                    a.OnGround ? "on ground" : "airborne", st.TrackDeg.HasValue ? Inv.F("  track {0:000}", st.TrackDeg.Value) : ""));
                sb.AppendLine(Inv.F("In sim now : wind {0:000}/{1:000}  temp {2:F0} C (ISA {3:+0;-0})  SLP {4:F1} hPa{5}",
                    Math.Round(a.WindDir), Math.Round(a.WindKt), a.TempC, a.TempC - Met.IsaTempC(altM), a.SlpHpa, a.InCloud ? "  IN CLOUD" : ""));
                if (st.Target != null)
                {
                    double u, v;
                    st.Target.WindAt(altM, out u, out v);
                    sb.AppendLine(Inv.F("Real       : wind {0}  temp {1:F0} C  QNH {2:F0} hPa", Wind(u, v), st.Target.TempAt(altM), st.Target.Qnh));
                    sb.AppendLine("Data       : " + st.Target.Source);
                }
            }
            sb.AppendLine();
            if (st.Injected != null)
            {
                var w = st.Injected;
                sb.AppendLine("Injected METAR (GLOB):");
                sb.AppendLine(st.InjectedMetar);
                sb.AppendLine();
                sb.AppendLine(Inv.F("Surface    : wind {0}{1}  {2:F0}/{3:F0} C  QNH {4:F0} hPa  visibility {5}",
                    Wind(w.SfcU, w.SfcV), w.GustKt >= 5 ? Inv.F(" gust +{0:F0}", w.GustKt) : "", w.SfcT, w.SfcTd, w.Qnh,
                    w.VisM >= 10000 ? Inv.F("{0:F0} km", w.VisM / 1000) : Inv.F("{0:F0} m", w.VisM)));
                sb.AppendLine("Clouds     : " + (w.Clouds.Count == 0 ? "clear" : string.Join("  ", w.Clouds.Select(c => Inv.F("{0}{1:000} {2}{3}", c.CoverCode, c.BaseFtAgl / 100, c.Type, c.PrecipType != 'N' ? " precip " + c.PrecipType : "")))) +
                              (w.Wx.Count > 0 ? "   weather: " + string.Join(" ", w.Wx) : ""));
                sb.AppendLine();
                sb.AppendLine("Level    injected      real now");
                for (int fl = 450; fl >= 0; fl -= 30)
                {
                    double h = fl * 100 / Met.FtPerM;
                    if (h < w.GroundM) continue;
                    double u, v, tu, tv;
                    w.WindAt(h, out u, out v);
                    string real = "";
                    if (st.Target != null) { st.Target.WindAt(h, out tu, out tv); real = Inv.F("{0} {1,4:F0}C", Wind(tu, tv), st.Target.TempAt(h)); }
                    sb.AppendLine(Inv.F("FL{0:000}    {1} {2,4:F0}C   {3}", fl, Wind(u, v), w.TempAt(h), real));
                }
            }
            return sb.ToString();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            timer.Stop();
            base.OnFormClosing(e);
        }
    }
}
