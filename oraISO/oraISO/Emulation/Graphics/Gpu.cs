using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Graphics
{
    /// <summary>
    /// GPU PS1 dengan software rasterizer. Mendukung polygon (flat/gouraud/textured, semi-transparan),
    /// rectangle/sprite, line, fill, transfer VRAM, 4/8/15-bit texture + CLUT.
    /// Belum ada: dithering, flip sprite, kontrol display range, akurasi interlace.
    /// </summary>
    public sealed class Gpu
    {
        private enum GpMode { Command, Image, PolyLine }

        private static readonly int[] HRes = { 256, 320, 512, 640 };
        private static readonly int[] Pal15 = BuildPalette();

        private readonly InterruptController _irq;
        public readonly ushort[] Vram = new ushort[1024 * 512];
        private readonly ushort[] _copyBuf = new ushort[1024 * 512];

        // GP0 FIFO
        private readonly uint[] _fifo = new uint[16];
        private int _fifoLen;
        private int _fifoNeeded;
        private GpMode _mode = GpMode.Command;

        // state gambar
        private int _texX, _texY, _texDepth, _semiMode;
        private bool _dither, _drawToDisplay;
        private int _twMaskX, _twMaskY, _twOffX, _twOffY;
        private int _daLeft, _daTop, _daRight = 1023, _daBottom = 511;
        private int _offX, _offY;
        private bool _setMask, _checkMask;
        private int _clutX, _clutY;
        private uint _twWord, _daTlWord, _daBrWord, _offWord;

        // state display
        private int _dispX, _dispY;
        private uint _dispMode;
        private bool _dispDisabled = true;
        private int _dmaDir;
        private bool _irqFlag;
        private int _scanline;
        private bool _field;

        // transfer CPU -> VRAM
        private int _imgX, _imgY, _imgW, _imgH, _imgCx, _imgCy, _imgWordsLeft;

        // transfer VRAM -> CPU
        private int _rdX, _rdY, _rdW, _rdH, _rdCx, _rdCy;
        private bool _rdActive;
        private uint _readLatch;

        // polyline
        private bool _plGour, _plSemi, _plWaitVertex;
        private int _plPrevX, _plPrevY, _plPrevR, _plPrevG, _plPrevB, _plR, _plG, _plB;

        // vertex scratch
        private readonly int[] _vx = new int[4];
        private readonly int[] _vy = new int[4];
        private readonly int[] _vr = new int[4];
        private readonly int[] _vg = new int[4];
        private readonly int[] _vb = new int[4];
        private readonly int[] _vu = new int[4];
        private readonly int[] _vv = new int[4];

        public Gpu(InterruptController irq)
        {
            _irq = irq;
        }

        public int DotDivider
        {
            get
            {
                if ((_dispMode & 0x40) != 0) return 7;
                switch (_dispMode & 3)
                {
                    case 0: return 10;
                    case 1: return 8;
                    case 2: return 5;
                    default: return 4;
                }
            }
        }

        public void SetScanline(int line)
        {
            _scanline = line;
        }

        /// <summary>Video mode PAL (GP1 08h bit 3).</summary>
        public bool IsPal
        {
            get { return (_dispMode & 0x08) != 0; }
        }

        // statistik untuk log diagnostik
        public int StatPoly, StatLine, StatRect, StatFill, StatCopy, StatUpload;

        public void ResetStats()
        {
            StatPoly = StatLine = StatRect = StatFill = StatCopy = StatUpload = 0;
        }

        /// <summary>Ringkasan state display/draw untuk log diagnostik.</summary>
        public string DescribeState()
        {
            int nonBlack = 0;
            for (int y = 0; y < 240; y++)
            {
                int row = ((_dispY + y) & 511) * 1024;
                for (int x = 0; x < 320; x += 4)
                    if (Vram[row + ((_dispX + x) & 1023)] != 0) nonBlack++;
            }
            return "disp=(" + _dispX + "," + _dispY + ") mode=0x" + _dispMode.ToString("X2") +
                   " off=" + (_dispDisabled ? "Y" : "N") +
                   " da=(" + _daLeft + "," + _daTop + ")-(" + _daRight + "," + _daBottom + ")" +
                   " ofs=(" + _offX + "," + _offY + ") tp=(" + _texX + "," + _texY + "," + _texDepth + ")" +
                   " nonblack~" + nonBlack;
        }

        public void EndFrame()
        {
            _field = !_field;
        }

        private static int[] BuildPalette()
        {
            int[] p = new int[32768];
            for (int i = 0; i < 32768; i++)
            {
                int r = (i & 31) * 255 / 31;
                int g = ((i >> 5) & 31) * 255 / 31;
                int b = ((i >> 10) & 31) * 255 / 31;
                p[i] = (r << 16) | (g << 8) | b;
            }
            return p;
        }

        // ================================================================ register

        public uint ReadStatus()
        {
            uint s = 0;
            s |= (uint)(_texX / 64) & 0xF;
            s |= (uint)(_texY / 256) << 4;
            s |= (uint)_semiMode << 5;
            s |= (uint)_texDepth << 7;
            if (_dither) s |= 1u << 9;
            if (_drawToDisplay) s |= 1u << 10;
            if (_setMask) s |= 1u << 11;
            if (_checkMask) s |= 1u << 12;
            s |= 1u << 13;
            s |= ((_dispMode >> 6) & 1) << 16;
            s |= (_dispMode & 3) << 17;
            s |= ((_dispMode >> 2) & 1) << 19;
            s |= ((_dispMode >> 3) & 1) << 20;
            s |= ((_dispMode >> 4) & 1) << 21;
            s |= ((_dispMode >> 5) & 1) << 22;
            if (_dispDisabled) s |= 1u << 23;
            if (_irqFlag) s |= 1u << 24;
            if (_dmaDir != 0) s |= 1u << 25;
            s |= 1u << 26;   // siap menerima command
            s |= 1u << 27;   // siap kirim VRAM ke CPU
            s |= 1u << 28;   // siap menerima DMA block
            s |= (uint)_dmaDir << 29;

            bool vblank = _scanline >= (IsPal ? 288 : 240);
            bool interlaced = (_dispMode & 0x24) == 0x24;
            if (!vblank)
            {
                if (interlaced) { if (_field) s |= 1u << 31; }
                else if ((_scanline & 1) != 0) s |= 1u << 31;
            }
            return s;
        }

        public uint ReadData()
        {
            if (_rdActive)
            {
                uint w = 0;
                for (int k = 0; k < 2; k++)
                {
                    if (_rdCy < _rdH)
                    {
                        ushort px = Vram[((_rdY + _rdCy) & 511) * 1024 + ((_rdX + _rdCx) & 1023)];
                        w |= (uint)px << (16 * k);
                        if (++_rdCx >= _rdW) { _rdCx = 0; _rdCy++; }
                    }
                }
                if (_rdCy >= _rdH) _rdActive = false;
                return w;
            }
            return _readLatch;
        }

        public void Gp1(uint cmd)
        {
            switch (cmd >> 24)
            {
                case 0x00:
                    _dispDisabled = true;
                    _dmaDir = 0;
                    _dispMode = 0;
                    _irqFlag = false;
                    _fifoLen = 0;
                    _mode = GpMode.Command;
                    _texX = _texY = _texDepth = _semiMode = 0;
                    _dither = _drawToDisplay = _setMask = _checkMask = false;
                    _twMaskX = _twMaskY = _twOffX = _twOffY = 0;
                    _daLeft = _daTop = 0; _daRight = 1023; _daBottom = 511;
                    _offX = _offY = 0;
                    _twWord = _daTlWord = _daBrWord = _offWord = 0;
                    break;
                case 0x01:
                    _fifoLen = 0;
                    _mode = GpMode.Command;
                    break;
                case 0x02: _irqFlag = false; break;
                case 0x03: _dispDisabled = (cmd & 1) != 0; break;
                case 0x04: _dmaDir = (int)(cmd & 3); break;
                case 0x05:
                    _dispX = (int)(cmd & 0x3FF);
                    _dispY = (int)((cmd >> 10) & 0x1FF);
                    break;
                case 0x08: _dispMode = cmd & 0xFF; break;
                case 0x10:
                case 0x11: case 0x12: case 0x13: case 0x14: case 0x15: case 0x16: case 0x17:
                case 0x18: case 0x19: case 0x1A: case 0x1B: case 0x1C: case 0x1D: case 0x1E: case 0x1F:
                    switch (cmd & 0xF)
                    {
                        case 2: _readLatch = _twWord; break;
                        case 3: _readLatch = _daTlWord; break;
                        case 4: _readLatch = _daBrWord; break;
                        case 5: _readLatch = _offWord; break;
                        case 7: _readLatch = 2; break;
                        default: _readLatch = 0; break;
                    }
                    break;
            }
        }

        // ================================================================ GP0

        public void Gp0(uint w)
        {
            if (_mode == GpMode.Image) { ImageWord(w); return; }
            if (_mode == GpMode.PolyLine) { PolyLineWord(w); return; }

            if (_fifoLen == 0) _fifoNeeded = CmdLength(w >> 24);
            _fifo[_fifoLen++] = w;
            if (_fifoLen >= _fifoNeeded)
            {
                _fifoLen = 0;
                Execute();
            }
        }

        private static int CmdLength(uint cmd)
        {
            if (cmd >= 0x20 && cmd <= 0x3F)
            {
                bool g = (cmd & 0x10) != 0;
                bool q = (cmd & 0x08) != 0;
                bool t = (cmd & 0x04) != 0;
                int nv = q ? 4 : 3;
                return 1 + nv + (t ? nv : 0) + (g ? nv - 1 : 0);
            }
            if (cmd >= 0x40 && cmd <= 0x5F) return (cmd & 0x10) != 0 ? 4 : 3;
            if (cmd >= 0x60 && cmd <= 0x7F)
            {
                bool t = (cmd & 0x04) != 0;
                int size = (int)((cmd >> 3) & 3);
                return 2 + (t ? 1 : 0) + (size == 0 ? 1 : 0);
            }
            if (cmd == 0x02) return 3;
            if (cmd >= 0x80 && cmd <= 0x9F) return 4;
            if (cmd >= 0xA0 && cmd <= 0xDF) return 3;
            return 1;
        }

        private void Execute()
        {
            uint cmd = _fifo[0] >> 24;

            if (cmd >= 0x20 && cmd <= 0x3F) { StatPoly++; DrawPolygon(cmd); }
            else if (cmd >= 0x40 && cmd <= 0x5F) { StatLine++; DrawLineCmd(cmd); }
            else if (cmd >= 0x60 && cmd <= 0x7F) { StatRect++; DrawRectCmd(cmd); }
            else if (cmd == 0x02) { StatFill++; FillRect(); }
            else if (cmd >= 0x80 && cmd <= 0x9F) { StatCopy++; CopyVramToVram(); }
            else if (cmd >= 0xA0 && cmd <= 0xBF) { StatUpload++; BeginCpuToVram(); }
            else if (cmd >= 0xC0 && cmd <= 0xDF) BeginVramToCpu();
            else
            {
                uint v = _fifo[0];
                switch (cmd)
                {
                    case 0x1F:
                        _irqFlag = true;
                        _irq.Raise(InterruptController.Gpu);
                        break;
                    case 0xE1:
                        ApplyTexPage(v);
                        _dither = (v & 0x200) != 0;
                        _drawToDisplay = (v & 0x400) != 0;
                        break;
                    case 0xE2:
                        _twWord = v & 0xFFFFF;
                        _twMaskX = (int)(v & 0x1F);
                        _twMaskY = (int)((v >> 5) & 0x1F);
                        _twOffX = (int)((v >> 10) & 0x1F);
                        _twOffY = (int)((v >> 15) & 0x1F);
                        break;
                    case 0xE3:
                        _daTlWord = v & 0xFFFFF;
                        _daLeft = (int)(v & 0x3FF);
                        _daTop = (int)((v >> 10) & 0x3FF);
                        break;
                    case 0xE4:
                        _daBrWord = v & 0xFFFFF;
                        _daRight = (int)(v & 0x3FF);
                        _daBottom = Math.Min(511, (int)((v >> 10) & 0x3FF));
                        break;
                    case 0xE5:
                        _offWord = v & 0x3FFFFF;
                        _offX = SignExt11((int)(v & 0x7FF));
                        _offY = SignExt11((int)((v >> 11) & 0x7FF));
                        break;
                    case 0xE6:
                        _setMask = (v & 1) != 0;
                        _checkMask = (v & 2) != 0;
                        break;
                }
            }
        }

        private void ApplyTexPage(uint tp)
        {
            _texX = (int)(tp & 0xF) * 64;
            _texY = (int)((tp >> 4) & 1) * 256;
            _semiMode = (int)((tp >> 5) & 3);
            _texDepth = (int)((tp >> 7) & 3);
        }

        private static int SignExt11(int v)
        {
            return (v << 21) >> 21;
        }

        private static ushort Rgb15(int r, int g, int b)
        {
            return (ushort)((r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10));
        }

        // ================================================================ polygon

        private void DrawPolygon(uint cmd)
        {
            bool gour = (cmd & 0x10) != 0;
            bool quad = (cmd & 0x08) != 0;
            bool tex = (cmd & 0x04) != 0;
            bool semi = (cmd & 0x02) != 0;
            bool raw = (cmd & 0x01) != 0;
            int nv = quad ? 4 : 3;

            uint c0 = _fifo[0] & 0xFFFFFF;
            int p = 1;
            for (int i = 0; i < nv; i++)
            {
                uint color = c0;
                if (i > 0 && gour) color = _fifo[p++] & 0xFFFFFF;
                uint xy = _fifo[p++];
                _vr[i] = (int)(color & 0xFF);
                _vg[i] = (int)((color >> 8) & 0xFF);
                _vb[i] = (int)((color >> 16) & 0xFF);
                _vx[i] = SignExt11((int)(xy & 0x7FF)) + _offX;
                _vy[i] = SignExt11((int)((xy >> 16) & 0x7FF)) + _offY;
                if (tex)
                {
                    uint uv = _fifo[p++];
                    _vu[i] = (int)(uv & 0xFF);
                    _vv[i] = (int)((uv >> 8) & 0xFF);
                    if (i == 0)
                    {
                        _clutX = (int)(((uv >> 16) & 0x3F) * 16);
                        _clutY = (int)((uv >> 22) & 0x1FF);
                    }
                    else if (i == 1)
                    {
                        ApplyTexPage(uv >> 16);
                    }
                }
            }

            DrawTri(0, 1, 2, gour, tex, semi, raw);
            if (quad) DrawTri(1, 2, 3, gour, tex, semi, raw);
        }

        private void DrawTri(int a, int b, int c, bool gour, bool tex, bool semi, bool raw)
        {
            long area = (long)(_vx[b] - _vx[a]) * (_vy[c] - _vy[a]) - (long)(_vy[b] - _vy[a]) * (_vx[c] - _vx[a]);
            if (area == 0) return;
            if (area < 0)
            {
                int t = b; b = c; c = t;
                area = -area;
            }

            int x0 = _vx[a], y0 = _vy[a];
            int x1 = _vx[b], y1 = _vy[b];
            int x2 = _vx[c], y2 = _vy[c];

            if (Math.Abs(x0 - x1) > 1023 || Math.Abs(x1 - x2) > 1023 || Math.Abs(x0 - x2) > 1023) return;
            if (Math.Abs(y0 - y1) > 511 || Math.Abs(y1 - y2) > 511 || Math.Abs(y0 - y2) > 511) return;

            int minX = Math.Max(Math.Min(x0, Math.Min(x1, x2)), Math.Max(_daLeft, 0));
            int maxX = Math.Min(Math.Max(x0, Math.Max(x1, x2)), Math.Min(_daRight, 1023));
            int minY = Math.Max(Math.Min(y0, Math.Min(y1, y2)), Math.Max(_daTop, 0));
            int maxY = Math.Min(Math.Max(y0, Math.Max(y1, y2)), Math.Min(_daBottom, 511));
            if (minX > maxX || minY > maxY) return;

            // w0: sisi b->c (lawan a), w1: sisi c->a (lawan b), w2: sisi a->b (lawan c)
            int e0dx = x2 - x1, e0dy = y2 - y1;
            int e1dx = x0 - x2, e1dy = y0 - y2;
            int e2dx = x1 - x0, e2dy = y1 - y0;
            long w0Row = (long)e0dx * (minY - y1) - (long)e0dy * (minX - x1);
            long w1Row = (long)e1dx * (minY - y2) - (long)e1dy * (minX - x2);
            long w2Row = (long)e2dx * (minY - y0) - (long)e2dy * (minX - x0);
            long bias0 = (e0dy < 0 || (e0dy == 0 && e0dx > 0)) ? 0 : 1;
            long bias1 = (e1dy < 0 || (e1dy == 0 && e1dx > 0)) ? 0 : 1;
            long bias2 = (e2dy < 0 || (e2dy == 0 && e2dx > 0)) ? 0 : 1;

            int flatR = _vr[a], flatG = _vg[a], flatB = _vb[a];
            // perkalian dengan 1/area jauh lebih murah daripada pembagian long per piksel
            double invArea = 1.0 / area;
            const double Eps = 1e-9;

            for (int y = minY; y <= maxY; y++)
            {
                long w0 = w0Row, w1 = w1Row, w2 = w2Row;
                for (int x = minX; x <= maxX; x++)
                {
                    if (w0 >= bias0 && w1 >= bias1 && w2 >= bias2)
                    {
                        int r = flatR, g = flatG, bl = flatB;
                        if (gour)
                        {
                            r = (int)((w0 * _vr[a] + w1 * _vr[b] + w2 * _vr[c]) * invArea + Eps);
                            g = (int)((w0 * _vg[a] + w1 * _vg[b] + w2 * _vg[c]) * invArea + Eps);
                            bl = (int)((w0 * _vb[a] + w1 * _vb[b] + w2 * _vb[c]) * invArea + Eps);
                        }
                        int u = 0, v = 0;
                        if (tex)
                        {
                            u = (int)((w0 * _vu[a] + w1 * _vu[b] + w2 * _vu[c]) * invArea + Eps);
                            v = (int)((w0 * _vv[a] + w1 * _vv[b] + w2 * _vv[c]) * invArea + Eps);
                        }
                        ShadePixel(x, y, r, g, bl, u, v, tex, semi, raw);
                    }
                    w0 -= e0dy;
                    w1 -= e1dy;
                    w2 -= e2dy;
                }
                w0Row += e0dx;
                w1Row += e1dx;
                w2Row += e2dx;
            }
        }

        // ================================================================ pixel

        private ushort SampleTexture(int u, int v)
        {
            u &= 0xFF;
            v &= 0xFF;
            u = (u & ~(_twMaskX * 8)) | ((_twOffX & _twMaskX) * 8);
            v = (v & ~(_twMaskY * 8)) | ((_twOffY & _twMaskY) * 8);
            int row = ((_texY + v) & 511) * 1024;

            if (_texDepth == 0)
            {
                ushort w = Vram[row + ((_texX + (u >> 2)) & 1023)];
                int idx = (w >> ((u & 3) * 4)) & 0xF;
                return Vram[(_clutY & 511) * 1024 + ((_clutX + idx) & 1023)];
            }
            if (_texDepth == 1)
            {
                ushort w = Vram[row + ((_texX + (u >> 1)) & 1023)];
                int idx = (w >> ((u & 1) * 8)) & 0xFF;
                return Vram[(_clutY & 511) * 1024 + ((_clutX + idx) & 1023)];
            }
            return Vram[row + ((_texX + u) & 1023)];
        }

        private void ShadePixel(int x, int y, int r, int g, int b, int u, int v, bool tex, bool semi, bool raw)
        {
            bool blend = semi;
            if (tex)
            {
                ushort texel = SampleTexture(u, v);
                if (texel == 0) return;
                int tr = (texel & 0x1F) << 3;
                int tg = ((texel >> 5) & 0x1F) << 3;
                int tb = ((texel >> 10) & 0x1F) << 3;
                if (raw)
                {
                    r = tr; g = tg; b = tb;
                }
                else
                {
                    r = Math.Min(255, (tr * r) >> 7);
                    g = Math.Min(255, (tg * g) >> 7);
                    b = Math.Min(255, (tb * b) >> 7);
                }
                blend = semi && (texel & 0x8000) != 0;
            }

            int idx = y * 1024 + x;
            ushort dst = Vram[idx];
            if (_checkMask && (dst & 0x8000) != 0) return;

            if (blend)
            {
                int dr = (dst & 0x1F) << 3;
                int dg = ((dst >> 5) & 0x1F) << 3;
                int db = ((dst >> 10) & 0x1F) << 3;
                switch (_semiMode)
                {
                    case 0: r = (dr + r) >> 1; g = (dg + g) >> 1; b = (db + b) >> 1; break;
                    case 1: r = dr + r; g = dg + g; b = db + b; break;
                    case 2: r = dr - r; g = dg - g; b = db - b; break;
                    default: r = dr + (r >> 2); g = dg + (g >> 2); b = db + (b >> 2); break;
                }
                r = r < 0 ? 0 : (r > 255 ? 255 : r);
                g = g < 0 ? 0 : (g > 255 ? 255 : g);
                b = b < 0 ? 0 : (b > 255 ? 255 : b);
            }

            Vram[idx] = (ushort)(Rgb15(r, g, b) | (_setMask ? 0x8000 : 0));
        }

        // ================================================================ rect / fill / line

        private void DrawRectCmd(uint cmd)
        {
            bool tex = (cmd & 0x04) != 0;
            bool semi = (cmd & 0x02) != 0;
            bool raw = (cmd & 0x01) != 0;
            int size = (int)((cmd >> 3) & 3);

            uint c = _fifo[0];
            int r = (int)(c & 0xFF), g = (int)((c >> 8) & 0xFF), b = (int)((c >> 16) & 0xFF);
            uint xy = _fifo[1];
            int x = SignExt11((int)(xy & 0x7FF)) + _offX;
            int y = SignExt11((int)((xy >> 16) & 0x7FF)) + _offY;

            int idx = 2;
            int u0 = 0, v0 = 0;
            if (tex)
            {
                uint uv = _fifo[idx++];
                u0 = (int)(uv & 0xFF);
                v0 = (int)((uv >> 8) & 0xFF);
                _clutX = (int)(((uv >> 16) & 0x3F) * 16);
                _clutY = (int)((uv >> 22) & 0x1FF);
            }

            int w, h;
            switch (size)
            {
                case 0:
                    {
                        uint wh = _fifo[idx];
                        w = (int)(wh & 0x3FF);
                        h = (int)((wh >> 16) & 0x1FF);
                    }
                    break;
                case 1: w = 1; h = 1; break;
                case 2: w = 8; h = 8; break;
                default: w = 16; h = 16; break;
            }

            int sx = Math.Max(x, Math.Max(_daLeft, 0));
            int ex = Math.Min(x + w - 1, Math.Min(_daRight, 1023));
            int sy = Math.Max(y, Math.Max(_daTop, 0));
            int ey = Math.Min(y + h - 1, Math.Min(_daBottom, 511));

            for (int py = sy; py <= ey; py++)
                for (int px = sx; px <= ex; px++)
                    ShadePixel(px, py, r, g, b, u0 + (px - x), v0 + (py - y), tex, semi, raw);
        }

        private void FillRect()
        {
            uint c = _fifo[0];
            ushort color = Rgb15((int)(c & 0xFF), (int)((c >> 8) & 0xFF), (int)((c >> 16) & 0xFF));
            uint xy = _fifo[1];
            uint wh = _fifo[2];
            int x = (int)(xy & 0x3F0);
            int y = (int)((xy >> 16) & 0x1FF);
            int w = (int)(((wh & 0x3FF) + 0xF) & ~0xFu);
            int h = (int)((wh >> 16) & 0x1FF);

            for (int yy = 0; yy < h; yy++)
            {
                int row = ((y + yy) & 511) * 1024;
                for (int xx = 0; xx < w; xx++)
                    Vram[row + ((x + xx) & 1023)] = color;
            }
        }

        private void DrawLineCmd(uint cmd)
        {
            bool gour = (cmd & 0x10) != 0;
            bool poly = (cmd & 0x08) != 0;
            bool semi = (cmd & 0x02) != 0;

            uint c0 = _fifo[0] & 0xFFFFFF;
            int p = 1;
            uint xy0 = _fifo[p++];
            uint c1 = c0;
            if (gour) c1 = _fifo[p++] & 0xFFFFFF;
            uint xy1 = _fifo[p];

            int x0 = SignExt11((int)(xy0 & 0x7FF)) + _offX;
            int y0 = SignExt11((int)((xy0 >> 16) & 0x7FF)) + _offY;
            int x1 = SignExt11((int)(xy1 & 0x7FF)) + _offX;
            int y1 = SignExt11((int)((xy1 >> 16) & 0x7FF)) + _offY;

            int r0 = (int)(c0 & 0xFF), g0 = (int)((c0 >> 8) & 0xFF), b0 = (int)((c0 >> 16) & 0xFF);
            int r1 = (int)(c1 & 0xFF), g1 = (int)((c1 >> 8) & 0xFF), b1 = (int)((c1 >> 16) & 0xFF);
            DrawLine(x0, y0, r0, g0, b0, x1, y1, r1, g1, b1, semi);

            if (poly)
            {
                _mode = GpMode.PolyLine;
                _plGour = gour;
                _plSemi = semi;
                _plWaitVertex = false;
                _plPrevX = x1; _plPrevY = y1;
                _plPrevR = r1; _plPrevG = g1; _plPrevB = b1;
                _plR = r1; _plG = g1; _plB = b1;
            }
        }

        private void PolyLineWord(uint w)
        {
            if ((w & 0xF000F000) == 0x50005000)
            {
                _mode = GpMode.Command;
                return;
            }

            if (_plGour && !_plWaitVertex)
            {
                _plR = (int)(w & 0xFF);
                _plG = (int)((w >> 8) & 0xFF);
                _plB = (int)((w >> 16) & 0xFF);
                _plWaitVertex = true;
                return;
            }
            _plWaitVertex = false;

            int x = SignExt11((int)(w & 0x7FF)) + _offX;
            int y = SignExt11((int)((w >> 16) & 0x7FF)) + _offY;
            DrawLine(_plPrevX, _plPrevY, _plPrevR, _plPrevG, _plPrevB, x, y, _plR, _plG, _plB, _plSemi);
            _plPrevX = x; _plPrevY = y;
            _plPrevR = _plR; _plPrevG = _plG; _plPrevB = _plB;
        }

        private void DrawLine(int x0, int y0, int r0, int g0, int b0, int x1, int y1, int r1, int g1, int b1, bool semi)
        {
            int dx = x1 - x0, dy = y1 - y0;
            if (Math.Abs(dx) > 1023 || Math.Abs(dy) > 511) return;
            int n = Math.Max(Math.Abs(dx), Math.Abs(dy));
            for (int i = 0; i <= n; i++)
            {
                int x = n == 0 ? x0 : x0 + dx * i / n;
                int y = n == 0 ? y0 : y0 + dy * i / n;
                if (x < _daLeft || x > _daRight || y < _daTop || y > _daBottom || x < 0 || y < 0) continue;
                int r = n == 0 ? r0 : r0 + (r1 - r0) * i / n;
                int g = n == 0 ? g0 : g0 + (g1 - g0) * i / n;
                int b = n == 0 ? b0 : b0 + (b1 - b0) * i / n;
                ShadePixel(x, y, r, g, b, 0, 0, false, semi, false);
            }
        }

        // ================================================================ VRAM transfers

        private void PutPixel(int x, int y, ushort v)
        {
            int idx = (y & 511) * 1024 + (x & 1023);
            if (_checkMask && (Vram[idx] & 0x8000) != 0) return;
            Vram[idx] = (ushort)(v | (_setMask ? 0x8000 : 0));
        }

        private void CopyVramToVram()
        {
            uint s = _fifo[1], d = _fifo[2], wh = _fifo[3];
            int sx = (int)(s & 0x3FF), sy = (int)((s >> 16) & 0x1FF);
            int dx = (int)(d & 0x3FF), dy = (int)((d >> 16) & 0x1FF);
            int w = (int)(wh & 0x3FF); if (w == 0) w = 1024;
            int h = (int)((wh >> 16) & 0x1FF); if (h == 0) h = 512;

            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    _copyBuf[y * w + x] = Vram[((sy + y) & 511) * 1024 + ((sx + x) & 1023)];

            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    PutPixel(dx + x, dy + y, _copyBuf[y * w + x]);
        }

        private void BeginCpuToVram()
        {
            uint d = _fifo[1], wh = _fifo[2];
            _imgX = (int)(d & 0x3FF);
            _imgY = (int)((d >> 16) & 0x1FF);
            _imgW = (int)(wh & 0x3FF); if (_imgW == 0) _imgW = 1024;
            _imgH = (int)((wh >> 16) & 0x1FF); if (_imgH == 0) _imgH = 512;
            _imgCx = 0;
            _imgCy = 0;
            _imgWordsLeft = (_imgW * _imgH + 1) / 2;
            _mode = GpMode.Image;
        }

        private void ImageWord(uint w)
        {
            for (int k = 0; k < 2; k++)
            {
                if (_imgCy < _imgH)
                {
                    PutPixel(_imgX + _imgCx, _imgY + _imgCy, (ushort)(w >> (16 * k)));
                    if (++_imgCx >= _imgW) { _imgCx = 0; _imgCy++; }
                }
            }
            if (--_imgWordsLeft <= 0) _mode = GpMode.Command;
        }

        private void BeginVramToCpu()
        {
            uint s = _fifo[1], wh = _fifo[2];
            _rdX = (int)(s & 0x3FF);
            _rdY = (int)((s >> 16) & 0x1FF);
            _rdW = (int)(wh & 0x3FF); if (_rdW == 0) _rdW = 1024;
            _rdH = (int)((wh >> 16) & 0x1FF); if (_rdH == 0) _rdH = 512;
            _rdCx = 0;
            _rdCy = 0;
            _rdActive = true;
        }

        // ================================================================ output

        /// <summary>Salin area display VRAM ke buffer RGB (0x00RRGGBB). dst minimal 640*480.</summary>
        public void CopyFrame(int[] dst, out int width, out int height)
        {
            width = (_dispMode & 0x40) != 0 ? 368 : HRes[_dispMode & 3];
            height = (_dispMode & 0x04) != 0 ? 480 : 240;

            if (_dispDisabled)
            {
                Array.Clear(dst, 0, width * height);
                return;
            }

            bool depth24 = (_dispMode & 0x10) != 0;
            for (int y = 0; y < height; y++)
            {
                int row = ((_dispY + y) & 511) * 1024;
                int o = y * width;
                if (!depth24)
                {
                    for (int x = 0; x < width; x++)
                        dst[o + x] = Pal15[Vram[row + ((_dispX + x) & 1023)] & 0x7FFF];
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        int n = x * 3;
                        int b0 = (Vram[row + ((_dispX + (n >> 1)) & 1023)] >> ((n & 1) * 8)) & 0xFF;
                        n++;
                        int b1 = (Vram[row + ((_dispX + (n >> 1)) & 1023)] >> ((n & 1) * 8)) & 0xFF;
                        n++;
                        int b2 = (Vram[row + ((_dispX + (n >> 1)) & 1023)] >> ((n & 1) * 8)) & 0xFF;
                        dst[o + x] = (b0 << 16) | (b1 << 8) | b2;
                    }
                }
            }
        }
    }
}
