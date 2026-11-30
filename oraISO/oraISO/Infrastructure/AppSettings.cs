using System;
using System.IO;
using System.Windows.Forms;

namespace oraISO.Infrastructure
{
    /// <summary>Pengaturan sederhana (file oraISO.ini di folder exe).</summary>
    public static class AppSettings
    {
        public static string BiosPath = "";
        public static string LastIso = "";
        public static bool FastBoot = true;
        public static bool LimitFps = true;

        private static string FilePath
        {
            get { return Path.Combine(Application.StartupPath, "oraISO.ini"); }
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    switch (key)
                    {
                        case "BiosPath": BiosPath = val; break;
                        case "LastIso": LastIso = val; break;
                        case "FastBoot": FastBoot = val != "0"; break;
                        case "LimitFps": LimitFps = val != "0"; break;
                    }
                }
            }
            catch (Exception ex) { Log.Write("Gagal load setting: " + ex.Message); }
        }

        public static void Save()
        {
            try
            {
                File.WriteAllLines(FilePath, new[]
                {
                    "BiosPath=" + BiosPath,
                    "LastIso=" + LastIso,
                    "FastBoot=" + (FastBoot ? "1" : "0"),
                    "LimitFps=" + (LimitFps ? "1" : "0")
                });
            }
            catch (Exception ex) { Log.Write("Gagal simpan setting: " + ex.Message); }
        }
    }
}
