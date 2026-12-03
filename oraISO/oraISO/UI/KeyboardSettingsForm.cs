using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace oraISO.UI
{
    /// <summary>
    /// Jendela konfigurasi keyboard dengan layout tombol yang dapat diklik.
    /// Opacity membuat panel terlihat semi-transparan tanpa mengganggu input.
    /// </summary>
    public sealed class KeyboardSettingsForm : Form
    {
        private static readonly Color UiBlack = Color.FromArgb(8, 6, 18);
        private static readonly Color UiSurface = Color.FromArgb(19, 15, 36);
        private static readonly Color UiSurface2 = Color.FromArgb(35, 25, 65);
        private static readonly Color UiPurple = Color.FromArgb(126, 72, 230);
        private static readonly Color UiPurpleDark = Color.FromArgb(74, 39, 145);
        private static readonly Color UiText = Color.FromArgb(245, 243, 255);

        private static readonly BindingInfo[] Definitions =
        {
            new BindingInfo("Up", "D-Pad Up"), new BindingInfo("Down", "D-Pad Down"),
            new BindingInfo("Left", "D-Pad Left"), new BindingInfo("Right", "D-Pad Right"),
            new BindingInfo("Cross", "Cross"), new BindingInfo("Circle", "Circle"),
            new BindingInfo("Square", "Square"), new BindingInfo("Triangle", "Triangle"),
            new BindingInfo("L1", "L1"), new BindingInfo("R1", "R1"),
            new BindingInfo("L2", "L2"), new BindingInfo("R2", "R2"),
            new BindingInfo("Start", "Start"), new BindingInfo("Select", "Select")
        };

        private readonly Dictionary<string, Keys> _bindings;
        private readonly Dictionary<string, Button> _buttons = new Dictionary<string, Button>();
        private readonly Label _hint;
        private string _capturingAction;
        private bool _dragging;
        private Point _dragOffset;

        public Dictionary<string, Keys> Bindings
        {
            get { return new Dictionary<string, Keys>(_bindings); }
        }

        public KeyboardSettingsForm(IDictionary<string, Keys> bindings)
        {
            _bindings = new Dictionary<string, Keys>(bindings);
            Text = "Keyboard Setting - oraISO";
            ClientSize = new Size(620, 520);
            MinimumSize = new Size(560, 460);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.None;
            BackColor = UiBlack;
            ForeColor = UiText;
            Opacity = 0.96;
            KeyPreview = true;

            var root = new Panel { Dock = DockStyle.Fill, BackColor = UiSurface };
            var titleBar = CreateTitleBar();
            root.Controls.Add(titleBar);

            var title = new Label
            {
                Text = "Keyboard Setting",
                ForeColor = UiText,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 13f, FontStyle.Bold),
                Location = new Point(20, 58),
                AutoSize = true
            };
            root.Controls.Add(title);

            _hint = new Label
            {
                Text = "Klik tombol di bawah, lalu tekan tombol keyboard yang ingin dipakai.",
                ForeColor = Color.FromArgb(196, 178, 237),
                BackColor = Color.Transparent,
                Location = new Point(20, 89),
                AutoSize = true
            };
            root.Controls.Add(_hint);

            var keyboard = CreateKeyboardPanel();
            keyboard.Location = new Point(18, 122);
            keyboard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            root.Controls.Add(keyboard);

            var reset = CreateActionButton("Reset Default", 20, 468, 120);
            reset.Click += (s, e) => ResetDefaults();
            var cancel = CreateActionButton("Batal", 428, 468, 78);
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            var save = CreateActionButton("Simpan", 514, 468, 86);
            save.Click += (s, e) => SaveAndClose();
            root.Controls.Add(reset);
            root.Controls.Add(cancel);
            root.Controls.Add(save);

            Controls.Add(root);
            KeyDown += CaptureKey;
            Resize += (s, e) =>
            {
                reset.Top = ClientSize.Height - 52;
                cancel.Top = ClientSize.Height - 52;
                save.Top = ClientSize.Height - 52;
                cancel.Left = ClientSize.Width - 192;
                save.Left = ClientSize.Width - 106;
            };
        }

        private Panel CreateTitleBar()
        {
            var bar = new Panel { Dock = DockStyle.Top, Height = 42, BackColor = UiBlack };
            var title = new Label
            {
                Text = "oraISO  /  Settings",
                ForeColor = Color.FromArgb(210, 194, 245),
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Location = new Point(16, 12),
                AutoSize = true
            };
            var close = new Button
            {
                Text = "×",
                Dock = DockStyle.Right,
                Width = 44,
                FlatStyle = FlatStyle.Flat,
                BackColor = UiBlack,
                ForeColor = UiText,
                Font = new Font("Segoe UI", 13f),
                TabStop = false
            };
            close.FlatAppearance.BorderSize = 0;
            close.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            AddDragHandler(bar);
            AddDragHandler(title);
            bar.Controls.Add(close);
            bar.Controls.Add(title);
            return bar;
        }

        private TableLayoutPanel CreateKeyboardPanel()
        {
            var table = new TableLayoutPanel
            {
                ColumnCount = 4,
                RowCount = 4,
                Size = new Size(584, 320),
                BackColor = Color.FromArgb(13, 10, 27),
                Padding = new Padding(12),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            for (int i = 0; i < 4; i++)
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            for (int i = 0; i < 4; i++)
                table.RowStyles.Add(new RowStyle(SizeType.Percent, 25f));

            AddBindingButton(table, "Up", 0, 0);
            AddBindingButton(table, "Down", 1, 0);
            AddBindingButton(table, "Left", 2, 0);
            AddBindingButton(table, "Right", 3, 0);
            AddBindingButton(table, "Cross", 0, 1);
            AddBindingButton(table, "Circle", 1, 1);
            AddBindingButton(table, "Square", 2, 1);
            AddBindingButton(table, "Triangle", 3, 1);
            AddBindingButton(table, "L1", 0, 2);
            AddBindingButton(table, "R1", 1, 2);
            AddBindingButton(table, "L2", 2, 2);
            AddBindingButton(table, "R2", 3, 2);
            AddBindingButton(table, "Start", 1, 3);
            AddBindingButton(table, "Select", 2, 3);
            return table;
        }

        private void AddBindingButton(TableLayoutPanel table, string action, int column, int row)
        {
            var button = new Button
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(5),
                FlatStyle = FlatStyle.Flat,
                BackColor = UiSurface2,
                ForeColor = UiText,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Tag = action,
                TabStop = false
            };
            button.FlatAppearance.BorderColor = UiPurpleDark;
            button.FlatAppearance.MouseOverBackColor = UiPurpleDark;
            button.Click += BindingButtonClick;
            table.Controls.Add(button, column, row);
            _buttons[action] = button;
            UpdateButton(action);
        }

        private Button CreateActionButton(string text, int left, int top, int width)
        {
            var button = new Button
            {
                Text = text,
                Left = left,
                Top = top,
                Width = width,
                Height = 32,
                FlatStyle = FlatStyle.Flat,
                BackColor = UiSurface2,
                ForeColor = UiText,
                TabStop = false
            };
            button.FlatAppearance.BorderColor = UiPurpleDark;
            button.FlatAppearance.MouseOverBackColor = UiPurpleDark;
            return button;
        }

        private void BindingButtonClick(object sender, EventArgs e)
        {
            var button = (Button)sender;
            _capturingAction = (string)button.Tag;
            _hint.Text = "Menunggu tombol untuk " + GetLabel(_capturingAction) + "... (Esc untuk batal)";
            button.BackColor = UiPurple;
            button.Focus();
        }

        private void CaptureKey(object sender, KeyEventArgs e)
        {
            if (_capturingAction == null) return;
            if (e.KeyCode == Keys.Escape)
            {
                _capturingAction = null;
                _hint.Text = "Klik tombol di bawah, lalu tekan tombol keyboard yang ingin dipakai.";
                UpdateButtons();
                return;
            }

            _bindings[_capturingAction] = e.KeyCode;
            _capturingAction = null;
            _hint.Text = "Klik tombol di bawah, lalu tekan tombol keyboard yang ingin dipakai.";
            UpdateButtons();
            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        private void SaveAndClose()
        {
            var used = new HashSet<Keys>();
            foreach (var binding in _bindings)
            {
                if (binding.Value == Keys.None) continue;
                if (!used.Add(binding.Value))
                {
                    MessageBox.Show(this, "Tombol " + FormatKey(binding.Value) + " dipakai lebih dari satu fungsi.", "Keyboard Setting");
                    return;
                }
            }
            DialogResult = DialogResult.OK;
            Close();
        }

        private void ResetDefaults()
        {
            _bindings.Clear();
            foreach (var binding in Infrastructure.AppSettings.CreateDefaultKeyboardBindings())
                _bindings[binding.Key] = binding.Value;
            _capturingAction = null;
            _hint.Text = "Mapping dikembalikan ke default.";
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            foreach (var action in _buttons.Keys) UpdateButton(action);
        }

        private void UpdateButton(string action)
        {
            Button button;
            if (!_buttons.TryGetValue(action, out button)) return;
            Keys key;
            _bindings.TryGetValue(action, out key);
            button.Text = GetLabel(action) + "\n[" + FormatKey(key) + "]";
            button.BackColor = action == _capturingAction ? UiPurple : UiSurface2;
        }

        private static string GetLabel(string action)
        {
            foreach (var definition in Definitions)
                if (definition.Action == action) return definition.Label;
            return action;
        }

        private static string FormatKey(Keys key)
        {
            if (key == Keys.None) return "-";
            if (key == Keys.Back) return "Backspace";
            if (key == Keys.Return) return "Enter";
            return key.ToString();
        }

        private void AddDragHandler(Control control)
        {
            control.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                _dragging = true;
                _dragOffset = new Point(e.X, e.Y);
            };
            control.MouseMove += (s, e) =>
            {
                if (!_dragging) return;
                Point cursor = Cursor.Position;
                Location = new Point(cursor.X - _dragOffset.X, cursor.Y - _dragOffset.Y);
            };
            control.MouseUp += (s, e) => _dragging = false;
        }

        private sealed class BindingInfo
        {
            public readonly string Action;
            public readonly string Label;

            public BindingInfo(string action, string label)
            {
                Action = action;
                Label = label;
            }
        }
    }
}
