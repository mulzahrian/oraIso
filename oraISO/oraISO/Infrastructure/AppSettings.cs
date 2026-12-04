using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace oraISO.Infrastructure
{
    /// <summary>Pengaturan sederhana (file oraISO.ini di folder exe).</summary>
    public static class AppSettings
    {
        public static string BiosPath = "";
        public static string LastIso = "";
        public static bool FastBoot = false;
        public static bool LimitFps = true;
        public static int CdSpeed = 4;      // pengali kecepatan baca CD (1 = asli); tidak berlaku saat XA audio
        public static string Console = "PS1";   // konsol yang dijalankan: "PS1" atau "PS2"
        public static string Ps2BiosPath = "";
        public static string Ps2Iso = "";
        public static string Pcsx2Path = "";    // lokasi pcsx2-qt.exe / pcsx2.exe untuk menjalankan game PS2
        public static string ChosenIso = "";    // ISO terakhir yang dipilih lewat File > Buka ISO (dipakai oleh PCSX2)
        public static Dictionary<string, Keys> KeyboardBindings = CreateDefaultKeyboardBindings();

        public static Dictionary<string, Keys> CreateDefaultKeyboardBindings()
        {
            return new Dictionary<string, Keys>
            {
                { "Up", Keys.Up }, { "Right", Keys.Right }, { "Down", Keys.Down }, { "Left", Keys.Left },
                { "Cross", Keys.W }, { "Circle", Keys.A }, { "Square", Keys.S }, { "Triangle", Keys.D },
                { "L1", Keys.Q }, { "R1", Keys.E }, { "L2", Keys.X }, { "R2", Keys.C },
                { "Start", Keys.Enter }, { "Select", Keys.Back }
            };
        }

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
                        case "Console": Console = val == "PS2" ? "PS2" : "PS1"; break;
                        case "Ps2BiosPath": Ps2BiosPath = val; break;
                        case "Ps2Iso": Ps2Iso = val; break;
                        case "Pcsx2Path": Pcsx2Path = val; break;
                        case "ChosenIso": ChosenIso = val; break;
                        case "CdSpeed":
                            int speed;
                            if (int.TryParse(val, out speed)) CdSpeed = Math.Max(1, Math.Min(speed, 16));
                            break;
                    }
                    if (key.StartsWith("Keyboard_", StringComparison.OrdinalIgnoreCase))
                    {
                        string action = key.Substring("Keyboard_".Length);
                        Keys parsed;
                        if (KeyboardBindings.ContainsKey(action) && Enum.TryParse(val, true, out parsed))
                            KeyboardBindings[action] = parsed;
                    }
                }
            }
            catch (Exception ex) { Log.Write("Gagal load setting: " + ex.Message); }
        }

        public static void Save()
        {
            try
            {
                var lines = new List<string>
                {
                    "BiosPath=" + BiosPath,
                    "LastIso=" + LastIso,
                    "FastBoot=" + (FastBoot ? "1" : "0"),
                    "LimitFps=" + (LimitFps ? "1" : "0"),
                    "CdSpeed=" + CdSpeed,
                    "Console=" + Console,
                    "Ps2BiosPath=" + Ps2BiosPath,
                    "Ps2Iso=" + Ps2Iso,
                    "Pcsx2Path=" + Pcsx2Path,
                    "ChosenIso=" + ChosenIso
                };
                foreach (var binding in KeyboardBindings)
                    lines.Add("Keyboard_" + binding.Key + "=" + binding.Value);
                File.WriteAllLines(FilePath, lines);
            }
            catch (Exception ex) { Log.Write("Gagal simpan setting: " + ex.Message); }
        }
    }
}
