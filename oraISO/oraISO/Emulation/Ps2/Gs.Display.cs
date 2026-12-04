using System;

namespace oraISO.Emulation.Ps2
{
    public sealed partial class Gs
    {
        /// <summary>Debug: render area VRAM berformat CT32 mulai halaman FBP (lebar FBW x 64 px) ke dst.</summary>
        public void DumpRegion(int[] dst, uint fbpPages, uint fbw, int w, int h, uint psm)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    uint px = ReadPixel(psm, fbpPages * 32, fbw, x, y);
                    int r, g, b;
                    if (psm == PsmCt16 || psm == PsmCt16S) { r = (int)((px & 0x1F) << 3); g = (int)(((px >> 5) & 0x1F) << 3); b = (int)(((px >> 10) & 0x1F) << 3); }
                    else { r = (int)(px & 0xFF); g = (int)((px >> 8) & 0xFF); b = (int)((px >> 16) & 0xFF); }
                    dst[y * w + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
                }
        }

        private bool _fieldDouble;

        public void SetQ(uint bits)
        {
            _q = BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
        }

        public void WritePackedRgbaq(uint r, uint g, uint b, uint a)
        {
            if (RegTrace != null && RegTrace.Count < 20000) RegTrace.Add("PK01 = " + r.ToString("X8") + " " + g.ToString("X8") + " " + b.ToString("X8") + " " + a.ToString("X8"));
            _rgbaR = r & 0xFF; _rgbaG = g & 0xFF; _rgbaB = b & 0xFF; _rgbaA = a & 0xFF;
        }

        private ulong Priv(int offset)
        {
            return _priv[offset >> 2] | ((ulong)_priv[(offset >> 2) + 1] << 32);
        }

        /// <summary>Komposisi output layar dari lingkaran baca 1 dan 2 (PMODE/DISPFB/DISPLAY). Mengembalikan ukuran gambar.</summary>
        public void Compose(int[] dst, out int width, out int height)
        {
            ulong pmode = Priv(0x00);
            bool en1 = (pmode & 1) != 0;
            bool en2 = (pmode & 2) != 0;
            uint bg = (uint)Priv(0xE0);
            int bgColor = unchecked((int)(0xFF000000u | ((bg & 0xFF) << 16) | (bg & 0xFF00) | ((bg >> 16) & 0xFF)));

            int w = 640, h = 448;
            ulong d1 = Priv(0x80), d2 = Priv(0xA0);
            ulong disp = en2 ? d2 : d1;
            if (en1 || en2)
            {
                int magh = (int)((disp >> 23) & 0xF);
                int magv = (int)((disp >> 27) & 3);
                int dw = (int)((disp >> 32) & 0xFFF) + 1;
                int dh = (int)((disp >> 44) & 0x7FF) + 1;
                w = Math.Max(1, Math.Min(640, dw / (magh + 1)));
                h = Math.Max(1, Math.Min(480, dh / (magv + 1)));
            }
            width = w;
            height = h;

            int count = w * h;
            for (int i = 0; i < count; i++) dst[i] = bgColor;

            // render field 224 baris pada layar interlace 448 baris: tampilkan dengan menggandakan baris (bob)
            bool interlaced = (Priv(0x20) & 1) != 0;
            if (_drawMaxY > 0) _fieldDouble = interlaced && _drawMaxY + 1 <= h / 2 + 8;
            _drawMaxY = 0;

            if (en1) DrawCircuit(dst, w, h, Priv(0x70), d1);
            if (en2) DrawCircuit(dst, w, h, Priv(0x90), d2);
        }

        private void DrawCircuit(int[] dst, int w, int h, ulong dispfb, ulong display)
        {
            uint fbp = (uint)(dispfb & 0x1FF) * 32;
            uint fbw = (uint)((dispfb >> 9) & 0x3F);
            if (fbw == 0) fbw = 1;
            uint psm = (uint)((dispfb >> 15) & 0x1F);
            int dbx = (int)((dispfb >> 32) & 0x7FF);
            int dby = (int)((dispfb >> 43) & 0x7FF);
            int magh = (int)((display >> 23) & 0xF) + 1;
            int magv = (int)((display >> 27) & 3) + 1;

            for (int y = 0; y < h; y++)
            {
                int sy = dby + (y / magv) / (_fieldDouble ? 2 : 1);
                for (int x = 0; x < w; x++)
                {
                    int sx = dbx + x / (magh > 1 ? 1 : 1);
                    uint px = ReadPixel(psm, fbp, fbw, sx, sy);
                    int r, g, b;
                    if (psm == PsmCt16 || psm == PsmCt16S)
                    {
                        r = (int)((px & 0x1F) << 3); g = (int)(((px >> 5) & 0x1F) << 3); b = (int)(((px >> 10) & 0x1F) << 3);
                    }
                    else
                    {
                        r = (int)(px & 0xFF); g = (int)((px >> 8) & 0xFF); b = (int)((px >> 16) & 0xFF);
                    }
                    dst[y * w + x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
                }
            }
        }
    }
}
