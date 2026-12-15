using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace P3DRealWeather
{
    sealed class WindLayer
    {
        public double AltM, U, V, T, Td;
        public WindLayer Clone() { return (WindLayer)MemberwiseClone(); }
    }

    sealed class CloudLayer
    {
        public int Octas;
        public int BaseFtAgl;
        public string Type;      // CU ST CI CB
        public char PrecipType = 'N';  // N R F S
        public char PrecipRate = 'V';  // V L M H
        public CloudLayer Clone() { return (CloudLayer)MemberwiseClone(); }

        public string CoverCode { get { return Octas >= 8 ? "OVC" : Octas >= 5 ? "BKN" : Octas >= 3 ? "SCT" : "FEW"; } }
    }

    /// <summary>Complete weather description for the single global (GLOB) observation.</summary>
    sealed class WxState
    {
        public const double SfcDepthM = 300;
        public double GroundM;
        public double SfcU, SfcV, GustKt, SfcT, SfcTd, Qnh = 1013.25, VisM = 30000;
        public List<WindLayer> Aloft = new List<WindLayer>();
        public List<CloudLayer> Clouds = new List<CloudLayer>();
        public List<string> Wx = new List<string>();
        public string Source = "";   // human readable: which data the surface/cloud part came from
        public bool HasStationData;  // at least one METAR contributed

        public WxState Clone()
        {
            var c = (WxState)MemberwiseClone();
            c.Aloft = Aloft.Select(a => a.Clone()).ToList();
            c.Clouds = Clouds.Select(a => a.Clone()).ToList();
            c.Wx = new List<string>(Wx);
            return c;
        }

        /// <summary>Wind at an altitude the same way P3D builds it: constant surface layer, then linear between layers, constant above.</summary>
        public void WindAt(double altM, out double u, out double v)
        {
            double top = GroundM + SfcDepthM;
            u = SfcU; v = SfcV;
            if (altM <= top) return;
            double pa = top, pu = SfcU, pv = SfcV;
            foreach (var l in Aloft)
            {
                if (l.AltM <= top) continue;
                if (altM <= l.AltM)
                {
                    double f = (altM - pa) / Math.Max(1, l.AltM - pa);
                    PolarLerp(pu, pv, l.U, l.V, f, out u, out v);
                    return;
                }
                pa = l.AltM; pu = l.U; pv = l.V;
            }
            u = pu; v = pv;
        }

        /// <summary>P3D blends wind layers by direction (shortest arc) and speed, not by vector components.</summary>
        static void PolarLerp(double u0, double v0, double u1, double v1, double f, out double u, out double v)
        {
            double d0, s0, d1, s1;
            Met.FromUV(u0, v0, out d0, out s0);
            Met.FromUV(u1, v1, out d1, out s1);
            if (s0 < 0.5) d0 = d1;
            if (s1 < 0.5) d1 = d0;
            double dd = ((d1 - d0) % 360 + 540) % 360 - 180;
            Met.ToUV(d0 + dd * f, s0 + (s1 - s0) * f, out u, out v);
        }

        public double TempAt(double altM)
        {
            double pa = GroundM, pt = SfcT;
            if (altM <= pa) return pt;
            foreach (var l in Aloft)
            {
                if (l.AltM <= pa) continue;
                if (altM <= l.AltM) return pt + (l.T - pt) * (altM - pa) / Math.Max(1, l.AltM - pa);
                pa = l.AltM; pt = l.T;
            }
            return pt;
        }

        public double DewAt(double altM)
        {
            double pa = GroundM, pt = SfcTd;
            if (altM <= pa) return pt;
            foreach (var l in Aloft)
            {
                if (l.AltM <= pa) continue;
                if (altM <= l.AltM) return pt + (l.Td - pt) * (altM - pa) / Math.Max(1, l.AltM - pa);
                pa = l.AltM; pt = l.Td;
            }
            return pt;
        }

        /// <summary>True when clouds / visibility / weather differ enough to be worth a visual change.</summary>
        public static bool VisualDiffers(WxState a, WxState b)
        {
            if (a.Clouds.Count != b.Clouds.Count) return true;
            for (int i = 0; i < a.Clouds.Count; i++)
            {
                var x = a.Clouds[i]; var y = b.Clouds[i];
                if (x.CoverCode != y.CoverCode || x.Type != y.Type || x.PrecipType != y.PrecipType || x.PrecipRate != y.PrecipRate) return true;
                int d = Math.Abs(x.BaseFtAgl - y.BaseFtAgl);
                if (d > 1000 && d > 0.2 * Math.Max(x.BaseFtAgl, y.BaseFtAgl)) return true;
            }
            if (!a.Wx.SequenceEqual(b.Wx)) return true;
            double va = Math.Max(100, a.VisM), vb = Math.Max(100, b.VisM);
            if (Math.Abs(Math.Log(va / vb)) > Math.Log(1.5) && (va < 15000 || vb < 15000)) return true;
            return false;
        }
    }

    /// <summary>Builds the "real" weather at the aircraft from model data + nearby METARs.</summary>
    static class WxBuilder
    {
        public static WxState Build(double lat, double lon, double groundM, ModelColumn col, MetarObs[] metars, Settings set, ref string cloudStation)
        {
            var w = new WxState { GroundM = groundM };
            var src = new List<string>();

            // ---- nearby stations ----
            var near = new List<KeyValuePair<MetarObs, double>>();
            foreach (var m in metars)
            {
                if (Math.Abs(m.Lat - lat) > 2.5) continue;
                double d = Geo.DistNm(lat, lon, m.Lat, m.Lon);
                if (d < 120) near.Add(new KeyValuePair<MetarObs, double>(m, d));
            }
            near.Sort((a, b) => a.Value.CompareTo(b.Value));

            // influence of stations: 1 close to an airport, fading to 0 (pure model) further out
            double sWind = 0, sPress = 0;
            foreach (var kv in near)
            {
                sWind = Math.Max(sWind, Geo.Taper(kv.Value, 5, 40));
                sPress = Math.Max(sPress, Geo.Taper(kv.Value, 10, 100));
            }
            if (col == null) { sWind = near.Count > 0 ? 1 : 0; sPress = sWind; }

            // ---- surface wind ----
            double mu = col != null ? col.U10 : 0, mv = col != null ? col.V10 : 0;
            if (double.IsNaN(mu) || double.IsNaN(mv)) { mu = 0; mv = 0; }
            double su = 0, sv = 0, sg = 0, sw = 0;
            foreach (var kv in near)
            {
                var m = kv.Key;
                double wt = Geo.Taper(kv.Value, 5, 40) / Math.Pow(kv.Value + 2, 2);
                if (wt <= 0) continue;
                double u, v;
                if (m.WindDir.HasValue) Met.ToUV(m.WindDir.Value, m.WindKt, out u, out v);
                else
                {   // variable: model direction with reported speed
                    double md, ms; Met.FromUV(mu, mv, out md, out ms);
                    Met.ToUV(md, m.WindKt, out u, out v);
                }
                su += u * wt; sv += v * wt; sg += Math.Max(0, m.GustKt - m.WindKt) * wt; sw += wt;
            }
            if (sw > 0) { su /= sw; sv /= sw; sg /= sw; } else sWind = 0;
            w.SfcU = sWind * su + (1 - sWind) * mu;
            w.SfcV = sWind * sv + (1 - sWind) * mv;
            if (set.Gusts)
            {
                double mg = col != null && !double.IsNaN(col.Gust) ? Math.Max(0, col.Gust - Math.Sqrt(mu * mu + mv * mv)) : 0;
                double g = sWind * sg + (1 - sWind) * (mg >= 10 ? mg : 0);
                w.GustKt = g >= 5 ? Math.Min(g, 25) : 0;
            }

            // ---- temperature / dew / pressure ----
            double st = 0, std = 0, sq = 0, stw = 0, sqw = 0;
            foreach (var kv in near)
            {
                double wt = Geo.Taper(kv.Value, 10, 100) / Math.Pow(kv.Value + 2, 2);
                if (wt <= 0) continue;
                var m = kv.Key;
                if (m.TempC.HasValue && m.DewC.HasValue) { st += m.TempC.Value * wt; std += m.DewC.Value * wt; stw += wt; }
                if (m.AltimHpa.HasValue) { sq += m.AltimHpa.Value * wt; sqw += wt; }
            }
            double mT = col != null && !double.IsNaN(col.T2) ? col.T2 : 15, mTd = col != null && !double.IsNaN(col.Td2) ? col.Td2 : 5;
            double mQ = col != null && !double.IsNaN(col.Mslp) ? col.Mslp : 1013.25;
            double fT = stw > 0 ? sPress : 0, fQ = sqw > 0 ? sPress : 0;
            w.SfcT = fT * (stw > 0 ? st / stw : 0) + (1 - fT) * mT;
            w.SfcTd = Math.Min(w.SfcT, fT * (stw > 0 ? std / stw : 0) + (1 - fT) * mTd);
            w.Qnh = fQ * (sqw > 0 ? sq / sqw : 0) + (1 - fQ) * mQ;

            // ---- winds & temperatures aloft from the model (no model data here: long-term monthly means) ----
            var up = col ?? Climate.ColumnAt(lat, lon, DateTime.UtcNow);
            if (up != null)
            {
                double floor = groundM + WxState.SfcDepthM + 150;
                double lastAlt = -1e9;
                for (int l = 0; l < ModelColumn.NL; l++)
                {
                    double gh = up.Gh[l];
                    if (double.IsNaN(gh) || double.IsNaN(up.U[l]) || double.IsNaN(up.T[l])) continue;
                    if (gh < floor || gh < lastAlt + 300) continue;
                    double td = double.IsNaN(up.Rh[l]) ? up.T[l] - 10 : Met.DewFromRh(up.T[l], up.Rh[l]);
                    w.Aloft.Add(new WindLayer { AltM = Math.Round(gh), U = up.U[l], V = up.V[l], T = up.T[l], Td = Math.Min(td, up.T[l]) });
                    lastAlt = gh;
                }
            }

            // ---- clouds, visibility, present weather ----
            // hysteresis so we do not flip between airports / model at the edge of the radius
            MetarObs cst = null;
            string prevCloudStation = cloudStation;
            if (prevCloudStation != null)
            {
                var cur = near.FirstOrDefault(kv => kv.Key.Icao == prevCloudStation);
                if (cur.Key != null && cur.Value <= set.MetarCloudRadiusNm + 10)
                {
                    cst = cur.Key;
                    if (near.Count > 0 && near[0].Key != cur.Key && near[0].Value < cur.Value - 10) cst = near[0].Key;
                }
            }
            if (cst == null && near.Count > 0 && near[0].Value <= set.MetarCloudRadiusNm) cst = near[0].Key;
            cloudStation = cst != null ? cst.Icao : null;

            w.HasStationData = sw > 0 || stw > 0 || sqw > 0 || cst != null;
            if (cst != null)
            {
                CloudsFromMetar(w, cst);
                src.Add(Inv.F("clouds {0} ({1:F0} nm)", cst.Icao, near.First(kv => kv.Key == cst).Value));
            }
            else if (col != null)
            {
                CloudsFromModel(w, col, groundM);
                src.Add("clouds GFS");
            }
            else src.Add("clouds: no data");

            if (near.Count > 0) src.Add(Inv.F("nearest {0} {1:F0} nm", near[0].Key.Icao, near[0].Value));
            src.Add(col == null ? (up != null ? "NO GFS DATA - average winds aloft" : "NO MODEL DATA") : col.Stale ? "model data STALE" : "GFS");
            w.Source = string.Join(", ", src);
            return w;
        }

        static void CloudsFromMetar(WxState w, MetarObs m)
        {
            w.VisM = m.VisM ?? 30000;
            foreach (var c in m.Clouds.OrderBy(c => c.BaseFtAgl))
            {
                if (w.Clouds.Count >= 3) break;
                int oct = c.Cover == "FEW" ? 2 : c.Cover == "SCT" ? 4 : c.Cover == "BKN" ? 6 : 8;
                string type;
                if (c.Kind == "CB") type = "CB";
                else if (c.Kind == "TCU") type = "CU";
                else if (c.BaseFtAgl >= 20000) type = "CI";
                else if (c.Cover == "OVC" || c.Cover == "VV" || (c.Cover == "BKN" && c.BaseFtAgl < 3000)) type = "ST";
                else type = "CU";
                w.Clouds.Add(new CloudLayer { Octas = oct, BaseFtAgl = Math.Max(0, c.BaseFtAgl), Type = type });
            }
            ApplyWx(w, m.Wx, m.TempC ?? w.SfcT);
        }

        static void CloudsFromModel(WxState w, ModelColumn col, double groundM)
        {
            double vis = double.IsNaN(col.Vis) ? 30000 : col.Vis;
            w.VisM = Math.Max(800, Math.Min(30000, vis));
            int wc = double.IsNaN(col.Wcode) ? 0 : (int)col.Wcode;
            bool convective = wc >= 80;
            bool thunder = wc >= 95;
            // band: low (< ~3 km), mid (3-8 km), high (> 8 km); base = lowest level of the band with a fair share of the band's cover
            var bands = new[] { new { cc = col.CcLow, lo = 0.0, hi = 3000.0, name = "low" },
                                new { cc = col.CcMid, lo = 3000.0, hi = 8000.0, name = "mid" },
                                new { cc = col.CcHigh, lo = 8000.0, hi = 16000.0, name = "high" } };
            foreach (var b in bands)
            {
                if (double.IsNaN(b.cc) || b.cc < 12) continue;
                double baseM = double.NaN;
                for (int l = 0; l < ModelColumn.NL; l++)
                {
                    double gh = col.Gh[l], cc = col.Cc[l];
                    if (double.IsNaN(gh) || double.IsNaN(cc) || gh < b.lo - 300 || gh > b.hi) continue;
                    if (cc >= Math.Max(8, 0.4 * b.cc)) { baseM = gh; break; }
                }
                if (double.IsNaN(baseM)) baseM = b.name == "low" ? groundM + 900 : b.name == "mid" ? 4000 : 9500;
                int baseFt = (int)Math.Round((baseM - groundM) * Met.FtPerM / 100.0) * 100;
                if (b.name == "low") baseFt = Math.Max(baseFt, w.VisM < 1500 ? 200 : 600);
                baseFt = Math.Max(100, baseFt);
                int oct = (int)Math.Round(b.cc / 12.5);
                if (oct < 1) oct = 1;
                if (oct > 8) oct = 8;
                string type = b.name == "high" ? "CI" : (b.name == "low" && thunder) ? "CB" : (oct >= 7 && !convective) ? "ST" : "CU";
                if (type == "CB" && oct > 6) oct = 6;
                w.Clouds.Add(new CloudLayer { Octas = oct, BaseFtAgl = baseFt, Type = type });
            }
            // present weather from WMO code
            string wx = "";
            double pr = double.IsNaN(col.Precip) ? 0 : col.Precip;
            string inten = pr < 0.5 ? "-" : pr > 4 ? "+" : "";
            if (wc == 45 || wc == 48) wx = w.VisM < 1000 ? "FG" : "BR";
            else if (wc >= 51 && wc <= 55) wx = inten + "DZ";
            else if (wc == 56 || wc == 57) wx = "-FZDZ";
            else if (wc >= 61 && wc <= 65) wx = inten + "RA";
            else if (wc == 66 || wc == 67) wx = "-FZRA";
            else if (wc >= 71 && wc <= 75) wx = inten + "SN";
            else if (wc == 77) wx = "SG";
            else if (wc >= 80 && wc <= 82) wx = inten + "SHRA";
            else if (wc == 85 || wc == 86) wx = inten + "SHSN";
            else if (wc >= 95) wx = inten + "TSRA";
            if (wx.Length > 0 && w.Clouds.Count == 0 && !wx.EndsWith("FG") && !wx.EndsWith("BR"))
                w.Clouds.Add(new CloudLayer { Octas = 7, BaseFtAgl = 2000, Type = "ST" });
            ApplyWx(w, wx, double.IsNaN(col.T2) ? w.SfcT : col.T2);
        }

        static readonly Regex reWxTok = new Regex(@"^(\+|-)?(VC)?(MI|PR|DR|BL|SH|TS|FZ)?(DZ|RA|SN|SG|IC|PE|GR|GS|UP|BR|FG|FU|VA|DU|SA|HZ|PY|PO|SQ|FC|SS|DS)+$");

        static void ApplyWx(WxState w, string wx, double tC)
        {
            char ptype = 'N', prate = 'V';
            foreach (var raw in (wx ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = raw.Replace("PL", "PE").Replace("BC", "");
                if (t.StartsWith("RE")) continue;
                if (!reWxTok.IsMatch(t) || w.Wx.Count >= 3) continue;
                w.Wx.Add(t);
                if (t.Contains("VC")) continue;
                char typ = t.Contains("FZ") ? 'F' : (t.Contains("SN") || t.Contains("SG") || t.Contains("PE")) ? 'S' : t.Contains("GR") ? 'H' : (t.Contains("RA") || t.Contains("DZ")) ? 'R' : 'N';
                if (typ == 'N') continue;
                char rate = t.StartsWith("-") ? 'L' : t.StartsWith("+") ? 'H' : 'M';
                if (t.Contains("DZ")) rate = 'V';
                if (ptype == 'N' || rate > prate) { ptype = typ; prate = rate; }
            }
            if (ptype != 'N' && w.Clouds.Count > 0)
            {
                // precipitation falls from the lowest substantial layer
                var lay = w.Clouds.FirstOrDefault(c => c.Octas >= 5 || c.Type == "CB") ?? w.Clouds[0];
                lay.PrecipType = ptype;
                lay.PrecipRate = prate;
            }
        }
    }

    /// <summary>Turns a WxState into the extended METAR text understood by P3D's SimConnect weather API.</summary>
    static class MetarComposer
    {
        public static string Compose(WxState w, Settings set)
        {
            var sb = new StringBuilder("GLOB ");
            sb.Append(DateTime.UtcNow.ToString("ddHHmm", Inv.C)).Append("Z ");

            double dir, spd;
            Met.FromUV(w.SfcU, w.SfcV, out dir, out spd);
            sb.Append(Wind(dir, spd));
            if (w.GustKt >= 5 && spd >= 3) sb.Insert(sb.Length - 2, "G" + ((int)Math.Round(spd + w.GustKt)).ToString("00", Inv.C));
            sb.Append(Inv.F("&D{0:0}NG ", WxState.SfcDepthM));

            foreach (var l in w.Aloft)
            {
                Met.FromUV(l.U, l.V, out dir, out spd);
                sb.Append(Wind(dir, spd)).Append(Inv.F("&A{0:0}NG ", l.AltM));
            }

            // visibility
            if (w.VisM >= 10000) sb.Append(Inv.F("{0}KM ", Math.Min(80, (int)Math.Round(w.VisM / 1000.0))));
            else sb.Append(Inv.F("{0:0000} ", Math.Max(0, Math.Min(9999, Math.Round(w.VisM / 50.0) * 50))));

            foreach (var t in w.Wx) sb.Append(t).Append(' ');

            if (w.Clouds.Count == 0) sb.Append("SKC ");
            char turb = set.CloudTurbulence ? 'L' : 'N';
            foreach (var c in w.Clouds)
            {
                int coded = Math.Max(0, Math.Min(999, (int)Math.Round(c.BaseFtAgl / 100.0)));
                char top = c.Type == "CU" ? 'R' : c.Type == "CB" ? 'A' : 'F';
                char icing = set.Icing && c.Type != "CI" ? 'L' : 'N';
                sb.Append(c.CoverCode).Append(coded.ToString("000", Inv.C))
                  .Append('&').Append(c.Type).Append("000").Append(top).Append(turb)
                  .Append(c.PrecipType == 'N' ? 'V' : c.PrecipRate).Append(c.PrecipType).Append("000").Append(icing).Append(' ');
            }

            sb.Append(Temp(w.SfcT)).Append('/').Append(Temp(Math.Min(w.SfcT, w.SfcTd))).Append(' ');
            foreach (var l in w.Aloft)
                sb.Append(Temp(l.T)).Append('/').Append(Temp(Math.Min(l.T, l.Td))).Append(Inv.F("&A{0:0} ", l.AltM));

            sb.Append(Inv.F("Q{0:0000}", Math.Round(Math.Max(870, Math.Min(1085, w.Qnh)))));
            return sb.ToString();
        }

        static string Wind(double dir, double spd)
        {
            int s = (int)Math.Round(spd);
            if (s <= 0) return "00000KT";
            int d = (int)Math.Round(dir) % 360;
            if (d == 0) d = 360;
            s = Math.Min(s, 399);
            return d.ToString("000", Inv.C) + (s < 100 ? s.ToString("00", Inv.C) : s.ToString("000", Inv.C)) + "KT";
        }

        static string Temp(double t)
        {
            int v = (int)Math.Round(t);
            return v < 0 ? "M" + (-v).ToString("00", Inv.C) : v.ToString("00", Inv.C);
        }
    }
}
