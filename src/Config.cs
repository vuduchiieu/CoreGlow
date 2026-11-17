using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace CoreGlow
{
    // %APPDATA%\CoreGlow\config.json. Position is stored in physical screen pixels
    // ("px"/"py") so it survives monitors with different DPI scaling.
    public class Config
    {
        public const double ScaleMin = 0.6, ScaleMax = 3.0;

        public int? Px, Py;
        public double Scale = 1.0;
        public bool Locked = false;
        public bool ShowBg = true;
        public bool PawnIOAsked = false;     // asked once on first run whether to install PawnIO

        readonly string path;

        Config(string path) { this.path = path; }

        public static Config Load(string path)
        {
            var c = new Config(path);
            try
            {
                if (!File.Exists(path)) return c;
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
                if (d == null) return c;
                c.Px = GetInt(d, "px");
                c.Py = GetInt(d, "py");
                double? s = GetDouble(d, "scale");
                if (s.HasValue) c.Scale = Math.Max(ScaleMin, Math.Min(ScaleMax, s.Value));
                c.Locked = GetBool(d, "locked", c.Locked);
                c.ShowBg = GetBool(d, "show_bg", c.ShowBg);
                c.PawnIOAsked = GetBool(d, "pawnio_asked", c.PawnIOAsked);
            }
            catch (Exception ex)
            {
                Log.Error("Bad config, using defaults", ex);
            }
            return c;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var d = new Dictionary<string, object>();
                d["px"] = Px;
                d["py"] = Py;
                d["scale"] = Scale;
                d["locked"] = Locked;
                d["show_bg"] = ShowBg;
                d["pawnio_asked"] = PawnIOAsked;
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(d));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Log.Error("Cannot save config", ex);
            }
        }

        static double? GetDouble(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return null;
            if (v is int || v is long || v is double || v is decimal) return Convert.ToDouble(v);
            return null;
        }

        static int? GetInt(Dictionary<string, object> d, string key)
        {
            double? v = GetDouble(d, key);
            return v.HasValue ? (int?)Math.Round(v.Value) : null;
        }

        static bool GetBool(Dictionary<string, object> d, string key, bool def)
        {
            object v;
            return d.TryGetValue(key, out v) && v is bool ? (bool)v : def;
        }
    }
}
