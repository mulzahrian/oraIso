using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using oraISO.Emulation;
using oraISO.Emulation.Ps2;
using oraISO.Infrastructure;

namespace oraISO.UI
{
    /// <summary>
    /// Jendela utama. UI dibuat lewat kode (tanpa Designer) supaya mudah disalin ke project.
    /// Emulator berjalan di thread terpisah dan mengirim frame ke DisplayPanel.
    /// </summary>
    public sealed class MainForm : Form, IMessageFilter
    {
        private static readonly Color UiBlack = Color.FromArgb(8, 6, 18);
        private static readonly Color UiSurface = Color.FromArgb(19, 15, 36);
        private static readonly Color UiSurface2 = Color.FromArgb(29, 22, 54);
        private static readonly Color UiPurple = Color.FromArgb(126, 72, 230);
        private static readonly Color UiPurpleDark = Color.FromArgb(74, 39, 145);
        private static readonly Color UiText = Color.FromArgb(245, 243, 255);

        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;

        private static readonly Dictionary<Keys, int> KeyMap = new Dictionary<Keys, int>
        {
            { Keys.Up, 4 }, { Keys.Right, 5 }, { Keys.Down, 6 }, { Keys.Left, 7 },
            { Keys.W, 14 }, { Keys.A, 13 }, { Keys.S, 15 }, { Keys.D, 12 },
            { Keys.Q, 10 }, { Keys.E, 11 }, { Keys.X, 8 }, { Keys.C, 9 },
            { Keys.Enter, 3 }, { Keys.Space, 3 }, { Keys.Back, 0 }
        };

        private readonly DisplayPanel _display = new DisplayPanel();
        private readonly ToolStripStatusLabel _lblStatus = new ToolStripStatusLabel();
        private readonly ToolStripStatusLabel _lblFps = new ToolStripStatusLabel();
        private ToolStripMenuItem _miFastBoot;
        private ToolStripMenuItem _miLimit;
        private ToolStripMenuItem _miPause;
        private MenuStrip _menu;
        private Button _btnMaximize;
        private bool _dragging;
        private Point _dragOffset;

        private IConsoleCore _emu;
        private Thread _thread;
        private volatile bool _stop;
        private volatile bool _paused;
        private readonly int[] _pixels = new int[640 * 480];

        public MainForm()
        {
            ApplyKeyboardBindings();
            Text = "oraISO - Emulator PS1 / PS2 (eksperimental)";
            ClientSize = new Size(640, 480 + 48 + 78);
            MinimumSize = new Size(400, 418);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            BackColor = UiBlack;
            ForeColor = UiText;

            string iconPath = Path.Combine(Application.StartupPath, "img", "favicon.ico");
            if (File.Exists(iconPath))
            {
                try { Icon = new Icon(iconPath); }
                catch { }
            }

            BuildMenu();

            var status = new StatusStrip
            {
                BackColor = UiSurface,
                ForeColor = UiText,
                SizingGrip = false
            };
            _lblStatus.Spring = true;
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.Text = "Game akan dicari otomatis di Emulation\\bios\\psx, lalu tekan Emulasi > Mulai (F5).";
            _lblStatus.ForeColor = UiText;
            _lblStatus.BackColor = UiSurface;
            _lblFps.ForeColor = UiPurple;
            _lblFps.BackColor = UiSurface;
            status.Items.Add(_lblStatus);
            status.Items.Add(_lblFps);

            _display.Dock = DockStyle.Fill;
            _display.BackColor = Color.Black;
            Controls.Add(_display);
            Controls.Add(status);
            Controls.Add(CreateChromePanel());
            Controls.SetChildIndex(_display, 0);

            Application.AddMessageFilter(this);
            FormClosing += OnFormClosing;
        }

        private ToolStripMenuItem BuildConsoleMenu()
        {
            var consoleMenu = new ToolStripMenuItem("&Konsol");
            foreach (string name in new[] { "PS1", "PS2" })
            {
                string value = name;
                var item = new ToolStripMenuItem(value == "PS1" ? "PlayStation 1" : "PlayStation 2 (In Progress)")
                    { Checked = AppSettings.Console == value };
                item.Click += (s, e) =>
                {
                    AppSettings.Console = value;
                    AppSettings.Save();
                    foreach (ToolStripMenuItem other in consoleMenu.DropDownItems) other.Checked = other == item;
                    _lblStatus.Text = "Konsol: " + value + ". Tekan Emulasi > Mulai / Reset (F5) untuk menjalankan.";
                };
                consoleMenu.DropDownItems.Add(item);
            }
            consoleMenu.DropDownItems.Add(new ToolStripSeparator());
            consoleMenu.DropDownItems.Add("Jalankan game PS2 dengan &PCSX2...", null, (s, e) => LaunchPcsx2());
            consoleMenu.DropDownItems.Add("Atur lokasi PCSX2...", null, (s, e) => ChoosePcsx2(false));
            return consoleMenu;
        }

        // ------------------------------------------------------------ PCSX2

        private static readonly string[] Pcsx2ExeNames = { "pcsx2-qt.exe", "pcsx2.exe", "pcsx2x64.exe", "pcsx2-avx2.exe" };

        private static string FindPcsx2()
        {
            if (!string.IsNullOrEmpty(AppSettings.Pcsx2Path) && File.Exists(AppSettings.Pcsx2Path)) return AppSettings.Pcsx2Path;

            var directories = new List<string>();
            directories.Add(Path.Combine(Application.StartupPath, "Emulation", "pcsx2"));
            directories.Add(Path.GetFullPath(Path.Combine(Application.StartupPath, "..", "..", "Emulation", "pcsx2")));
            foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string root = Environment.GetFolderPath(folder);
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                directories.Add(Path.Combine(root, "PCSX2"));
                try { directories.AddRange(Directory.GetDirectories(root, "PCSX2*")); } catch { }
            }

            foreach (string directory in directories)
            {
                if (!Directory.Exists(directory)) continue;
                foreach (string name in Pcsx2ExeNames)
                {
                    string candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        private string ChoosePcsx2(bool silent)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "Pilih pcsx2-qt.exe (atau pcsx2.exe)";
                dlg.Filter = "PCSX2 (*.exe)|*.exe|Semua file (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return null;
                AppSettings.Pcsx2Path = dlg.FileName;
                AppSettings.Save();
                if (!silent) _lblStatus.Text = "PCSX2: " + dlg.FileName;
                return dlg.FileName;
            }
        }

        private void LaunchPcsx2()
        {
            string exe = FindPcsx2();
            if (exe == null)
            {
                MessageBox.Show(this, "PCSX2 tidak ditemukan. Pilih lokasi pcsx2-qt.exe (atau pcsx2.exe).\n\n" +
                    "PCSX2 juga perlu BIOS PS2 yang sudah diatur di PCSX2 sendiri.", "oraISO");
                exe = ChoosePcsx2(true);
                if (exe == null) return;
            }

            // ISO yang terakhir dipilih lewat File > Buka ISO; kalau belum ada, pakai ISO PS2 tersimpan atau tanya.
            string iso = AppSettings.ChosenIso;
            if (string.IsNullOrEmpty(iso) || !File.Exists(iso)) iso = AppSettings.Ps2Iso;
            if (string.IsNullOrEmpty(iso) || !File.Exists(iso))
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title = "Pilih image game PS2";
                    dlg.Filter = "Image disc PS2 (*.iso;*.bin;*.img;*.cue;*.chd;*.cso;*.gz;*.mdf;*.nrg)|*.iso;*.bin;*.img;*.cue;*.chd;*.cso;*.gz;*.mdf;*.nrg|Semua file (*.*)|*.*";
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    iso = dlg.FileName;
                }
                AppSettings.ChosenIso = iso;
                AppSettings.Save();
            }

            // PCSX2 2.x (Qt): -batch menutup UI daftar game dan langsung memulai; "--" memisahkan path game.
            // PCSX2 1.6 (wxWidgets): --nogui langsung memulai game.
            bool qt = Path.GetFileName(exe).IndexOf("qt", StringComparison.OrdinalIgnoreCase) >= 0;
            string args = qt ? "-batch -- \"" + iso + "\"" : "--nogui \"" + iso + "\"";

            try
            {
                StopThread();      // hentikan emulator internal supaya tidak berjalan bersamaan
                SyncPcsx2Keyboard(exe);
                Process.Start(new ProcessStartInfo(exe, args) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false });
                _lblStatus.Text = "PCSX2 dijalankan: " + Path.GetFileName(iso);
                Log.Write("PCSX2: " + exe + " " + args);
            }
            catch (Exception ex)
            {
                Log.Write(ex.ToString());
                MessageBox.Show(this, ex.Message, "Gagal menjalankan PCSX2");
            }
        }

        /// <summary>Nama tombol keyboard menurut Qt (format PCSX2.ini), atau null kalau tidak didukung.</summary>
        private static string Pcsx2KeyName(Keys key)
        {
            string name = key.ToString();
            if (name.Length == 1 && name[0] >= 'A' && name[0] <= 'Z') return name;
            if (name.Length == 2 && name[0] == 'D' && char.IsDigit(name[1])) return name.Substring(1);
            switch (key)
            {
                case Keys.Back: return "Backspace";
                case Keys.Enter: return "Return";
                case Keys.Escape: return "Escape";
                case Keys.Space: return "Space";
                case Keys.Tab: return "Tab";
                case Keys.Up: case Keys.Down: case Keys.Left: case Keys.Right:
                case Keys.Insert: case Keys.Delete: case Keys.Home: case Keys.End:
                    return name;
                case Keys.PageUp: return "PgUp";
                case Keys.PageDown: return "PgDown";
            }
            if (name.Length >= 2 && name.Length <= 3 && name[0] == 'F' && char.IsDigit(name[1])) return name;
            return null;
        }

        /// <summary>
        /// Samakan tombol keyboard Pad1 di PCSX2.ini dengan Setting > Keyboard Setting oraISO.
        /// Tombol lain di Pad1 (stick analog, L3/R3) yang bentrok dengan tombol oraISO dikosongkan.
        /// </summary>
        private static void SyncPcsx2Keyboard(string exe)
        {
            try
            {
                string dir = Path.GetDirectoryName(exe);
                string ini = File.Exists(Path.Combine(dir, "portable.txt"))
                    ? Path.Combine(dir, "inis", "PCSX2.ini")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PCSX2", "inis", "PCSX2.ini");
                if (!File.Exists(ini)) return;      // PCSX2 belum pernah dijalankan; setting dibuat saat pertama kali

                var assigned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var binding in AppSettings.KeyboardBindings)
                {
                    string qt = Pcsx2KeyName(binding.Value);
                    if (qt != null) assigned[binding.Key] = "Keyboard/" + qt;
                }

                string[] lines = File.ReadAllLines(ini);
                bool inPad1 = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.StartsWith("["))
                    {
                        inPad1 = line == "[Pad1]";
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (!inPad1 || eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    string wanted;
                    if (assigned.TryGetValue(key, out wanted)) lines[i] = key + " = " + wanted;
                    else if (!assigned.ContainsKey(key) && assigned.ContainsValue(value)) lines[i] = key + " = ";
                }
                File.WriteAllLines(ini, lines);
                Log.Write("PCSX2: tombol keyboard disamakan dengan oraISO (" + ini + ")");
            }
            catch (Exception ex)
            {
                Log.Write("PCSX2: gagal menyamakan tombol keyboard: " + ex.Message);
            }
        }

        private void BuildMenu()
        {
            var menu = new MenuStrip
            {
                BackColor = UiSurface,
                ForeColor = UiText,
                Renderer = new ToolStripProfessionalRenderer(new PurpleColorTable())
            };

            var file = new ToolStripMenuItem("&File");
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
            var cdSpeed = new ToolStripMenuItem("Kecepatan baca CD");
            foreach (int speed in new[] { 1, 2, 4, 8 })
            {
                int value = speed;
                var item = new ToolStripMenuItem(value + "x" + (value == 1 ? " (asli)" : ""))
                    { Checked = AppSettings.CdSpeed == value };
                item.Click += (s, e) =>
                {
                    AppSettings.CdSpeed = value;
                    foreach (ToolStripMenuItem other in cdSpeed.DropDownItems) other.Checked = other == item;
                };
                cdSpeed.DropDownItems.Add(item);
            }
            emu.DropDownItems.Add(cdSpeed);

            var settings = new ToolStripMenuItem("&Setting");
            settings.DropDownItems.Add("&Keyboard Setting...", null, (s, e) => OpenKeyboardSettings());

            var help = new ToolStripMenuItem("&Bantuan");
            help.DropDownItems.Add("&Kontrol keyboard...", null, (s, e) => MessageBox.Show(this,
                "Arrow = D-Pad\nW = Cross (X)\nA = Circle\nS = Square\nD = Triangle\n" +
                "Q / E = L1 / R1\nX / C = L2 / R2\nEnter = Start\nBackspace = Select\n\n" +
                "F5 = Mulai/Reset, F6 = Pause", "Kontrol"));

            var consoleMenu = BuildConsoleMenu();
            menu.Items.Add(file);
            menu.Items.Add(consoleMenu);
            menu.Items.Add(emu);
            menu.Items.Add(settings);
            menu.Items.Add(help);
            StyleMenuItem(file);
            StyleMenuItem(consoleMenu);
            StyleMenuItem(emu);
            StyleMenuItem(settings);
            StyleMenuItem(help);
            MainMenuStrip = menu;
            _menu = menu;
        }

        private static void StyleMenuItem(ToolStripMenuItem item)
        {
            item.BackColor = UiSurface;
            item.ForeColor = UiText;
            item.DropDown.BackColor = UiSurface;
            item.DropDown.ForeColor = UiText;
            foreach (ToolStripItem child in item.DropDownItems)
            {
                child.BackColor = UiSurface;
                child.ForeColor = UiText;
                var nested = child as ToolStripMenuItem;
                if (nested != null) StyleMenuItem(nested);
            }
        }

        private Panel CreateChromePanel()
        {
            var chrome = new Panel
            {
                Dock = DockStyle.Top,
                Height = 76,
                BackColor = UiSurface
            };

            var titleBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 42,
                BackColor = UiSurface
            };

            var logo = new PictureBox
            {
                Location = new Point(10, 5),
                Size = new Size(32, 32),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent
            };
            string logoPath = Path.Combine(Application.StartupPath, "img", "oraISO.png");
            if (File.Exists(logoPath))
            {
                try
                {
                    using (var source = Image.FromFile(logoPath))
                        logo.Image = new Bitmap(source);
                }
                catch { }
            }

            var title = new Label
            {
                AutoSize = true,
                Location = new Point(51, 8),
                Text = "oraISO",
                ForeColor = UiText,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 14f, FontStyle.Bold)
            };
            var subtitle = new Label
            {
                AutoSize = true,
                Location = new Point(117, 13),
                Text = " PlayStation Emulator",
                ForeColor = Color.FromArgb(190, 169, 245),
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 8f, FontStyle.Regular)
            };

            var windowButtons = new Panel
            {
                Dock = DockStyle.Right,
                Width = 132,
                BackColor = UiSurface
            };
            var minimize = CreateWindowButton("—", "Minimize", MinimizeWindow);
            var maximize = CreateWindowButton("□", "Maximize", ToggleMaximize);
            var close = CreateWindowButton("×", "Exit", (s, e) => Close());
            _btnMaximize = maximize;
            windowButtons.Controls.Add(close);
            windowButtons.Controls.Add(maximize);
            windowButtons.Controls.Add(minimize);

            AddDragHandlers(titleBar);
            AddDragHandlers(logo);
            AddDragHandlers(title);
            AddDragHandlers(subtitle);
            titleBar.DoubleClick += (s, e) => ToggleMaximize();

            titleBar.Controls.Add(logo);
            titleBar.Controls.Add(title);
            titleBar.Controls.Add(subtitle);
            titleBar.Controls.Add(windowButtons);

            _menu.Dock = DockStyle.Fill;
            _menu.AutoSize = false;
            _menu.Height = 34;
            _menu.Padding = new Padding(8, 0, 0, 0);
            chrome.Controls.Add(_menu);
            chrome.Controls.Add(titleBar);
            return chrome;
        }

        private Button CreateWindowButton(string text, string tooltip, EventHandler action)
        {
            var button = new Button
            {
                Dock = DockStyle.Left,
                Width = 44,
                Text = text,
                ForeColor = UiText,
                BackColor = UiSurface,
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TabStop = false,
                Font = new Font("Segoe UI", 12f, FontStyle.Regular)
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = UiSurface2;
            button.FlatAppearance.MouseDownBackColor = UiPurpleDark;
            button.AccessibleName = tooltip;
            button.Click += action;
            return button;
        }

        private void MinimizeWindow(object sender, EventArgs e)
        {
            WindowState = FormWindowState.Minimized;
        }

        private void ToggleMaximize(object sender = null, EventArgs e = null)
        {
            if (WindowState == FormWindowState.Maximized)
            {
                WindowState = FormWindowState.Normal;
                if (_btnMaximize != null) _btnMaximize.Text = "□";
            }
            else
            {
                WindowState = FormWindowState.Maximized;
                if (_btnMaximize != null) _btnMaximize.Text = "❐";
            }
        }

        private void AddDragHandlers(Control control)
        {
            control.MouseDown += TitleBarMouseDown;
            control.MouseMove += TitleBarMouseMove;
            control.MouseUp += TitleBarMouseUp;
        }

        private void TitleBarMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || WindowState == FormWindowState.Maximized) return;
            _dragging = true;
            _dragOffset = new Point(e.X, e.Y);
        }

        private void TitleBarMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging || WindowState == FormWindowState.Maximized) return;
            Point cursor = Cursor.Position;
            Location = new Point(cursor.X - _dragOffset.X, cursor.Y - _dragOffset.Y);
        }

        private void TitleBarMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) _dragging = false;
        }

        private sealed class PurpleColorTable : ProfessionalColorTable
        {
            public override Color MenuBorder { get { return UiPurpleDark; } }
            public override Color MenuItemBorder { get { return UiPurple; } }
            public override Color MenuItemSelected { get { return UiSurface2; } }
            public override Color MenuItemSelectedGradientBegin { get { return UiSurface2; } }
            public override Color MenuItemSelectedGradientEnd { get { return UiPurpleDark; } }
            public override Color MenuItemPressedGradientBegin { get { return UiPurpleDark; } }
            public override Color MenuItemPressedGradientEnd { get { return UiPurple; } }
            public override Color MenuStripGradientBegin { get { return UiSurface; } }
            public override Color MenuStripGradientEnd { get { return UiBlack; } }
            public override Color ToolStripDropDownBackground { get { return UiSurface; } }
            public override Color ImageMarginGradientBegin { get { return UiSurface; } }
            public override Color ImageMarginGradientMiddle { get { return UiSurface; } }
            public override Color ImageMarginGradientEnd { get { return UiSurface; } }
        }

        // ------------------------------------------------------------ file dialogs

        private void ChooseIso()
        {
            using (var dlg = new OpenFileDialog())
            {
                bool ps2 = AppSettings.Console == "PS2";
                dlg.Title = ps2 ? "Pilih image game PS2" : "Pilih image game PS1";
                dlg.Filter = "Image disc (*.iso;*.bin;*.img;*.cue;*.ccd;*.sub;*.ecm;*.chd;*.cso;*.gz;*.mdf;*.nrg)|*.iso;*.bin;*.img;*.cue;*.ccd;*.sub;*.ecm;*.chd;*.cso;*.gz;*.mdf;*.nrg|Semua file (*.*)|*.*";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    if (ps2) AppSettings.Ps2Iso = dlg.FileName; else AppSettings.LastIso = dlg.FileName;
                    AppSettings.ChosenIso = dlg.FileName;       // dipakai oleh "Jalankan dengan PCSX2"
                    AppSettings.Save();
                    _lblStatus.Text = "ISO: " + dlg.FileName;
                }
            }
        }

        private void OpenKeyboardSettings()
        {
            using (var form = new KeyboardSettingsForm(AppSettings.KeyboardBindings))
            {
                if (form.ShowDialog(this) != DialogResult.OK) return;
                AppSettings.KeyboardBindings = form.Bindings;
                ApplyKeyboardBindings();
                AppSettings.Save();
            }
        }

        private static void ApplyKeyboardBindings()
        {
            KeyMap.Clear();
            foreach (var binding in AppSettings.KeyboardBindings)
            {
                int bit = ButtonBit(binding.Key);
                if (bit >= 0 && binding.Value != Keys.None)
                    KeyMap[binding.Value] = bit;
            }
        }

        private static int ButtonBit(string action)
        {
            switch (action)
            {
                case "Select": return 0;
                case "Start": return 3;
                case "Up": return 4;
                case "Right": return 5;
                case "Down": return 6;
                case "Left": return 7;
                case "L2": return 8;
                case "R2": return 9;
                case "L1": return 10;
                case "R1": return 11;
                case "Triangle": return 12;
                case "Circle": return 13;
                case "Cross": return 14;
                case "Square": return 15;
                default: return -1;
            }
        }

        // ------------------------------------------------------------ emulation thread

        private void StartEmulation()
        {
            if (AppSettings.Console == "PS2")
            {
                StartPs2();
                return;
            }

            string autoBios = FindAutoBios();
            if (!string.IsNullOrEmpty(autoBios))
            {
                AppSettings.BiosPath = autoBios;
                AppSettings.Save();
            }
            if (string.IsNullOrEmpty(AppSettings.BiosPath) || !System.IO.File.Exists(AppSettings.BiosPath))
            {
                MessageBox.Show(this, "BIOS otomatis tidak ditemukan. Letakkan BIOS PS1 512 KB di folder Emulation\\bios\\psx.", "oraISO");
                return;
            }

            string autoDisc = FindAutoDisc();
            if (!string.IsNullOrEmpty(autoDisc))
            {
                AppSettings.LastIso = autoDisc;
                AppSettings.Save();
            }
            if (string.IsNullOrEmpty(AppSettings.LastIso) || !System.IO.File.Exists(AppSettings.LastIso))
            {
                MessageBox.Show(this, "Tidak ada image game di folder Emulation\\bios\\psx.", "oraISO");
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

        private void StartPs2()
        {
            string bios = FindPs2Bios();
            if (bios == null)
            {
                MessageBox.Show(this, "BIOS PS2 tidak ditemukan. Letakkan BIOS 4 MB (mis. SCPH-39001) di folder Emulation\\bios\\ps2.", "oraISO");
                return;
            }
            AppSettings.Ps2BiosPath = bios;

            string disc = FindPs2Disc();
            if (disc != null) AppSettings.Ps2Iso = disc;
            AppSettings.Save();

            StopThread();

            try
            {
                var emu = new Ps2Emulator();
                emu.LoadBios(bios);
                if (!string.IsNullOrEmpty(AppSettings.Ps2Iso) && File.Exists(AppSettings.Ps2Iso))
                    emu.InsertDisc(AppSettings.Ps2Iso);
                emu.Reset();
                _emu = emu;
            }
            catch (Exception ex)
            {
                Log.Write(ex.ToString());
                MessageBox.Show(this, ex.Message, "Gagal memulai PS2");
                return;
            }

            _stop = false;
            _paused = false;
            _miPause.Checked = false;
            _thread = new Thread(EmulationLoop) { IsBackground = true, Name = "oraISO-emu" };
            _thread.Start();
        }

        private static IEnumerable<string> GetPs2Directories()
        {
            var directories = new List<string>();
            directories.Add(Path.Combine(Application.StartupPath, "Emulation", "bios", "ps2"));
            directories.Add(Path.GetFullPath(Path.Combine(Application.StartupPath, "..", "..", "Emulation", "bios", "ps2")));
            return directories;
        }

        private static string FindPs2Bios()
        {
            if (!string.IsNullOrEmpty(AppSettings.Ps2BiosPath) && File.Exists(AppSettings.Ps2BiosPath)) return AppSettings.Ps2BiosPath;
            foreach (string directory in GetPs2Directories())
            {
                if (!Directory.Exists(directory)) continue;
                string[] files = Directory.GetFiles(directory, "*.bin");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    try
                    {
                        if (new FileInfo(file).Length == 0x400000) return file;
                    }
                    catch { }
                }
            }
            return null;
        }

        private static string FindPs2Disc()
        {
            if (!string.IsNullOrEmpty(AppSettings.Ps2Iso) && File.Exists(AppSettings.Ps2Iso)) return AppSettings.Ps2Iso;
            foreach (string directory in GetPs2Directories())
            {
                if (!Directory.Exists(directory)) continue;
                foreach (string extension in new[] { ".iso", ".cue", ".img" })
                {
                    string[] files = Directory.GetFiles(directory, "*" + extension);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    if (files.Length > 0) return files[0];
                }
            }
            return null;
        }

        private static string FindAutoBios()
        {
            foreach (string directory in GetAutoDiscDirectories())
            {
                if (!Directory.Exists(directory)) continue;
                string[] files = Directory.GetFiles(directory, "*.bin");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    try
                    {
                        if (new FileInfo(file).Length == 0x80000) return file;
                    }
                    catch { }
                }
            }
            return null;
        }

        private static string FindAutoDisc()
        {
            string biosPath = AppSettings.BiosPath;
            string[] extensions = { ".cue", ".ccd", ".ecm", ".iso", ".img", ".sub", ".bin" };
            foreach (string directory in GetAutoDiscDirectories())
            {
                if (!Directory.Exists(directory)) continue;
                foreach (string extension in extensions)
                {
                    string[] files = Directory.GetFiles(directory, "*" + extension);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string file in files)
                    {
                        if (string.Equals(file, biosPath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (extension == ".ccd" || extension == ".sub")
                        {
                            string image = Path.ChangeExtension(file, ".img");
                            if (!File.Exists(image)) continue;
                            if (extension == ".sub" && File.Exists(Path.ChangeExtension(file, ".ccd"))) continue;
                        }
                        if (extension == ".bin")
                        {
                            try
                            {
                                if (new FileInfo(file).Length <= 0x100000) continue;
                            }
                            catch { continue; }
                        }
                        return file;
                    }
                }
            }
            return null;
        }

        private static IEnumerable<string> GetAutoDiscDirectories()
        {
            var directories = new List<string>();
            string outputDirectory = Path.Combine(Application.StartupPath, "Emulation", "bios", "psx");
            string projectDirectory = Path.GetFullPath(Path.Combine(Application.StartupPath, "..", "..", "Emulation", "bios", "psx"));
            if (!directories.Contains(outputDirectory, StringComparer.OrdinalIgnoreCase)) directories.Add(outputDirectory);
            if (!directories.Contains(projectDirectory, StringComparer.OrdinalIgnoreCase)) directories.Add(projectDirectory);
            return directories;
        }

        private void StopThread()
        {
            _stop = true;
            if (_thread != null)
            {
                _thread.Join(2000);
                _thread = null;
            }
            if (_emu != null)
            {
                _emu.Dispose();
                _emu = null;
            }
        }

        private void TogglePause()
        {
            _paused = !_paused;
            _miPause.Checked = _paused;
        }

        private void EmulationLoop()
        {
            IConsoleCore emu = _emu;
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
                    Log.Write("PC=" + emu.ProgramCounter.ToString("X8"));
                    Log.Flush();
                    SetStatus("Emulator crash: " + ex.Message + " (lihat oraISO.log)");
                    return;
                }

                int w, h;
                emu.CopyFrame(_pixels, out w, out h);
                _display.SetFrame(_pixels, w, h);
                frames++;

                double now = sw.Elapsed.TotalMilliseconds;
                if (now - fpsStart >= 1000)
                {
                    double fps = frames * 1000.0 / (now - fpsStart);
                    frames = 0;
                    fpsStart = now;
                    SetStatus(emu.BootStatus + "   |   PC=" + emu.ProgramCounter.ToString("X8"), fps.ToString("0.0") + " FPS");
                }

                if (AppSettings.LimitFps)
                {
                    next += 1000.0 / emu.FrameRate;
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
            if ((m.Msg == WM_KEYDOWN || m.Msg == WM_KEYUP) && _emu != null && !(Form.ActiveForm is KeyboardSettingsForm))
            {
                Keys key = (Keys)(int)m.WParam;
                int bit;
                if (KeyMap.TryGetValue(key, out bit))
                    _emu.SetButton(bit, m.Msg == WM_KEYDOWN);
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
