using System;
using System.Windows.Forms;
using oraISO.Infrastructure;
using oraISO.UI;

namespace oraISO
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            AppSettings.Load();
            Application.Run(new MainForm());
            AppSettings.Save();
            Log.Flush();
        }
    }
}
