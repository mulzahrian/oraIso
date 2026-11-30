using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace oraISO.UI
{
    /// <summary>Kontrol yang menampilkan frame emulator (letterbox 4:3).</summary>
    public sealed class DisplayPanel : Control
    {
        private readonly Bitmap _bmp = new Bitmap(640, 480, PixelFormat.Format32bppRgb);
        private readonly object _lock = new object();
        private int _w = 320;
        private int _h = 240;

        public DisplayPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            BackColor = Color.Black;
        }

        /// <summary>Boleh dipanggil dari thread emulasi.</summary>
        public void SetFrame(int[] pixels, int w, int h)
        {
            lock (_lock)
            {
                BitmapData data = _bmp.LockBits(new Rectangle(0, 0, 640, 480), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(pixels, y * w, IntPtr.Add(data.Scan0, y * data.Stride), w);
                }
                finally
                {
                    _bmp.UnlockBits(data);
                }
                _w = w;
                _h = h;
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Color.Black);

            float cw = ClientSize.Width, ch = ClientSize.Height;
            if (cw < 1 || ch < 1) return;
            const float aspect = 4f / 3f;
            float dw, dh;
            if (cw / ch > aspect) { dh = ch; dw = dh * aspect; }
            else { dw = cw; dh = dw / aspect; }
            float x = (cw - dw) / 2f, y = (ch - dh) / 2f;

            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            lock (_lock)
            {
                g.DrawImage(_bmp, new RectangleF(x, y, dw, dh), new RectangleF(0, 0, _w, _h), GraphicsUnit.Pixel);
            }
        }
    }
}
