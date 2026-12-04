using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace oraISO.Infrastructure
{
    /// <summary>Logger sederhana: kumpulkan di memori, tulis ke oraISO.log saat Flush().</summary>
    public static class Log
    {
        private const int MaxLines = 4000;
        private static readonly object Sync = new object();
        private static readonly StringBuilder Text = new StringBuilder();
        private static readonly HashSet<string> Seen = new HashSet<string>();
        private static int _lines;

        /// <summary>Aktifkan log rinci (untuk debugging); default mati.</summary>
        public static bool Verbose = false;

        public static string FilePath
        {
            get { return Path.Combine(Application.StartupPath, "oraISO.log"); }
        }

        public static void Write(string message)
        {
            lock (Sync)
            {
                if (_lines >= MaxLines) return;
                _lines++;
                Text.AppendLine(message);
            }
        }

        /// <summary>Tulis pesan hanya sekali (untuk akses I/O tak dikenal dsb).</summary>
        public static void Once(string message)
        {
            lock (Sync)
            {
                if (!Seen.Add(message)) return;
                if (_lines >= MaxLines) return;
                _lines++;
                Text.AppendLine(message);
            }
        }

        public static void Flush()
        {
            lock (Sync)
            {
                try { File.WriteAllText(FilePath, Text.ToString()); }
                catch { }
            }
        }
    }
}
