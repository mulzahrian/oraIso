using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using oraISO.Emulation;
using oraISO.Infrastructure;

namespace oraISO.UI
{
    /// <summary>
    /// Jendela utama. UI dibuat lewat kode (tanpa Designer) supaya mudah disalin ke project.
    /// Emulator berjalan di thread terpisah dan mengirim frame ke DisplayPanel.
    /// </summary>
    public sealed class MainForm : Form, IMessageFilter
    {
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;

        private static readonly Dictionary<Keys, int> KeyMap = new Dictionary<Keys, int>
        {
            { Keys.Up, 4 }, { Keys.Right, 5 }, { Keys.Down, 6 }, { Keys.Left, 7 },
            { Keys.Z, 14 }, { Keys.X, 13 }, { Keys.A, 15 }, { Keys.S, 12 },
            { Keys.Q, 10 }, { Keys.W, 11 }, { Keys.E, 8 }, { Keys.R, 9 },
            { Keys.Enter, 3 }, { Keys.Space, 3 }, { Keys.Back, 0 }
        };

        private readonly DisplayPanel _display = new DisplayPanel();
        private readonly ToolStripStatusLabel _lblStatus = new ToolStripStatusLabel();
        private readonly ToolStripStatusLabel _lblFps = new ToolStripStatusLabel();
        private ToolStripMenuItem _miFastBoot;
        private ToolStripMenuItem _miLimit;
        private ToolStripMenuItem _miPause;

        private Emulator _emu;
        private Thread _thread;
        private volatile bool _stop;
        private volatile bool _paused;
        private readonly int[] _pixels = new int[640 * 480];

        public MainForm()
        {
            Text = "oraISO - PS1 Emulator (eksperimental)";
            ClientSize = new Size(640, 480 + 48);
            MinimumSize = new Size(400, 340);
            StartPosition = FormStartPosition.CenterScreen;

            BuildMenu();

            var status = new StatusStrip();
            _lblStatus.Spring = true;
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.Text = "Pilih BIOS dan ISO lewat menu File, lalu Emulasi > Mulai (F5).";
            status.Items.Add(_lblStatus);
            status.Items.Add(_lblFps);

            _display.Dock = DockStyle.Fill;
            Controls.Add(_display);
            Controls.Add(status);
            Controls.SetChildIndex(_display, 0);

            Application.AddMessageFilter(this);
            FormClosing += OnFormClosing;
        }

        private void BuildMenu()
        {
            var menu = new MenuStrip();

            var file = new ToolStripMenuItem("&File");
            file.DropDownItems.Add("Pilih &BIOS...", null, (s, e) => ChooseBios());
            file.DropDownItems.Add("Buka &ISO...", null, (s, e) => ChooseIso());
            file.DropDownItems.Add(new ToolStripSeparator());
            file.DropDownItems.Add("&Keluar", null, (s, e) => Close());

            var emu = new ToolStripMenuItem("&Emulasi");
            var start = new ToolStripMenuItem("&Mulai / Reset", null, (s, e) => StartEmulation());
            start.ShortcutKeys = Keys.F5;
            _miPause = new ToolStripMenuItem("&Pause", null, (s, e) => TogglePause());
            _miPause.ShortcutKeys = Keys.F6;
            _miFastBoot = new ToolStripMenuItem("Fast boot (langsung ke game)") { CheckOnClick = true, Checked = AppSettings.FastBoot };
            _miFastBoot.CheckedChanged += (s, e) => AppSettings.FastBoot = _miFastBoot.Checked;
            _miLimit = new ToolStripMenuItem("Batasi 60 FPS") { CheckOnClick = true, Checked = AppSettings.LimitFps };
            _miLimit.CheckedChanged += (s, e) => AppSettings.LimitFps = _miLimit.Checked;
            emu.DropDownItems.Add(start);
            emu.DropDownItems.Add(_miPause);
            emu.DropDownItems.Add(new ToolStripSeparator());
            emu.DropDownItems.Add(_miFastBoot);
            emu.DropDownItems.Add(_miLimit);

            var help = new ToolStripMenuItem("&Bantuan");
            help.DropDownItems.Add("&Kontrol keyboard...", null, (s, e) => MessageBox.Show(this,
                "Arrow = D-Pad\nZ = Cross (X)\nX = Circle\nA = Square\nS = Triangle\n" +
                "Q / W = L1 / R1\nE / R = L2 / R2\nEnter = Start\nBackspace = Select\n\n" +
                "F5 = Mulai/Reset, F6 = Pause", "Kontrol"));

            menu.Items.Add(file);
            menu.Items.Add(emu);
            menu.Items.Add(help);
            MainMenuStrip = menu;
            Controls.Add(menu);
        }

        // ------------------------------------------------------------ file dialogs

        private void ChooseBios()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "Pilih file BIOS PS1 (mis. SCPH1001.bin)";
                dlg.Filter = "BIOS (*.bin)|*.bin|Semua file (*.*)|*.*";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    AppSettings.BiosPath = dlg.FileName;
                    AppSettings.Save();
                    _lblStatus.Text = "BIOS: " + dlg.FileName;
                }
            }
        }

        private void ChooseIso()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "Pilih image game PS1";
                dlg.Filter = "Image disc (*.iso;*.bin;*.img;*.cue)|*.iso;*.bin;*.img;*.cue|Semua file (*.*)|*.*";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    AppSettings.LastIso = dlg.FileName;
                    AppSettings.Save();
                    _lblStatus.Text = "ISO: " + dlg.FileName;
                }
            }
        }

        // ------------------------------------------------------------ emulation thread

        private void StartEmulation()
        {
            if (string.IsNullOrEmpty(AppSettings.BiosPath) || !System.IO.File.Exists(AppSettings.BiosPath))
            {
                MessageBox.Show(this, "Pilih file BIOS dulu (File > Pilih BIOS).", "oraISO");
                return;
            }
            if (string.IsNullOrEmpty(AppSettings.LastIso) || !System.IO.File.Exists(AppSettings.LastIso))
            {
                MessageBox.Show(this, "Pilih file ISO dulu (File > Buka ISO).", "oraISO");
                return;
            }

            StopThread();

            try
            {
                var emu = new Emulator();
                emu.FastBoot = AppSettings.FastBoot;
                emu.LoadBios(AppSettings.BiosPath);
                emu.InsertDisc(AppSettings.LastIso);
                emu.Reset();
                _emu = emu;
            }
            catch (Exception ex)
            {
                Log.Write(ex.ToString());
                MessageBox.Show(this, ex.Message, "Gagal memulai");
                return;
            }

            _stop = false;
            _paused = false;
            _miPause.Checked = false;
            _thread = new Thread(EmulationLoop) { IsBackground = true, Name = "oraISO-emu" };
            _thread.Start();
        }

        private void StopThread()
        {
            _stop = true;
            if (_thread != null)
            {
                _thread.Join(2000);
                _thread = null;
            }
        }

        private void TogglePause()
        {
            _paused = !_paused;
            _miPause.Checked = _paused;
        }

        private void EmulationLoop()
        {
            Emulator emu = _emu;
            var sw = Stopwatch.StartNew();
            double next = 0;
            int frames = 0;
            double fpsStart = 0;

            while (!_stop)
            {
                if (_paused) { Thread.Sleep(20); next = sw.Elapsed.TotalMilliseconds; continue; }

                try
                {
                    emu.RunFrame();
                }
                catch (Exception ex)
                {
                    Log.Write("Crash emulator: " + ex);
                    Log.Write("PC=" + emu.Cpu.CurrentPc.ToString("X8"));
                    Log.Flush();
                    SetStatus("Emulator crash: " + ex.Message + " (lihat oraISO.log)");
                    return;
                }

                int w, h;
                emu.Gpu.CopyFrame(_pixels, out w, out h);
                _display.SetFrame(_pixels, w, h);
                frames++;

                double now = sw.Elapsed.TotalMilliseconds;
                if (now - fpsStart >= 1000)
                {
                    double fps = frames * 1000.0 / (now - fpsStart);
                    frames = 0;
                    fpsStart = now;
                    SetStatus(emu.BootStatus + "   |   PC=" + emu.Cpu.Pc.ToString("X8"), fps.ToString("0.0") + " FPS");
                }

                if (AppSettings.LimitFps)
                {
                    next += 1000.0 / 59.94;
                    double wait = next - sw.Elapsed.TotalMilliseconds;
                    if (wait > 1) Thread.Sleep((int)wait);
                    else if (wait < -100) next = sw.Elapsed.TotalMilliseconds;
                }
                else
                {
                    next = sw.Elapsed.TotalMilliseconds;
                }
            }
            Log.Flush();
        }

        private void SetStatus(string text, string fps = null)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _lblStatus.Text = text;
                    if (fps != null) _lblFps.Text = fps;
                }));
            }
            catch (InvalidOperationException) { }
        }

        // ------------------------------------------------------------ input

        public bool PreFilterMessage(ref Message m)
        {
            // Message filter hanya menerima pesan milik aplikasi ini; jangan
            // bergantung pada ActiveForm karena fokus bisa berada di display/menu.
            if ((m.Msg == WM_KEYDOWN || m.Msg == WM_KEYUP) && _emu != null)
            {
                Keys key = (Keys)(int)m.WParam;
                int bit;
                if (KeyMap.TryGetValue(key, out bit))
                    _emu.Pad.SetButton(bit, m.Msg == WM_KEYDOWN);
            }
            return false;
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            Application.RemoveMessageFilter(this);
            StopThread();
            AppSettings.Save();
            Log.Flush();
        }
    }
}
