using System;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// Graphics Synthesizer: VRAM 4 MB, register umum (A+D / GIF), transfer gambar host->lokal / lokal->lokal,
    /// rasterizer perangkat lunak (titik, garis, segitiga, sprite) dengan tekstur, CLUT, alpha, depth, scissor,
    /// dan komposisi output dari DISPFB/DISPLAY. Susunan memori (swizzle) mengikuti GS asli.
    /// </summary>
    public sealed partial class Gs
    {
        public const int VramBytes = 4 * 1024 * 1024;
        public readonly byte[] Vram = new byte[VramBytes];

        // register privileged (dibagi dengan Ps2Bus, 0x12000000..)
        private readonly uint[] _priv;

        /// <summary>Dipanggil saat flag CSR perlu dinyalakan (mis. FINISH, bit 1).</summary>
        public Action<uint> SetCsr;

        public long PrimitivesDrawn;
        public long PixelsDrawn;
        public long TransferWords;
        public long RegisterWrites;
        public System.Collections.Generic.List<string> RegTrace;

        private sealed class Context
        {
            public ulong Frame, ZBuf, XyOffset, Scissor, Test, Alpha, Tex0, Tex1, Clamp, Fba;
        }

        private readonly Context[] _ctx = { new Context(), new Context() };
        private int _drawMaxY;      // scissor Y terbesar yang dipakai sejak komposisi terakhir (deteksi render field 224 baris)

        private ulong _prim;
        private uint _rgbaR = 0x80, _rgbaG = 0x80, _rgbaB = 0x80, _rgbaA = 0x80;
        private float _q = 1.0f;
        private float _s, _t;
        private uint _u, _v;
        private uint _fog;
        private ulong _texa, _fogcol, _colclamp = 1, _dthe, _pabe, _texclut, _scanmsk;
        private ulong _bitbltbuf, _trxpos, _trxreg, _trxdir;

        private struct Vertex
        {
            public int X, Y;           // 12.4 setelah offset
            public uint Z;
            public float R, G, B, A;
            public float S, T, Q;
            public float U, V;         // dalam texel (UV 12.4 / 16)
            public uint F;
        }

        private readonly Vertex[] _vq = new Vertex[3];
        private int _vcount;

        // transfer gambar host -> lokal
        private int _hostX, _hostY, _hostW, _hostH, _hostPx, _hostPy;
        private bool _hostActive;
        private uint _hostBase, _hostBw, _hostPsm;
        private ulong _hostPending;
        private int _hostPendingBits;

        /// <summary>Ringkasan register GS untuk diagnostik.</summary>
        public string Describe()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 2; i++)
            {
                Context c = _ctx[i];
                sb.Append("ctx" + (i + 1) + ": frame=" + c.Frame.ToString("X16") + " zbuf=" + c.ZBuf.ToString("X16") + " scis=" + c.Scissor.ToString("X16") +
                          " test=" + c.Test.ToString("X16") + " alpha=" + c.Alpha.ToString("X16") + " tex0=" + c.Tex0.ToString("X16") + " xyoff=" + c.XyOffset.ToString("X16") + "\n");
            }
            sb.Append("prim=" + _prim.ToString("X") + " bitbltbuf=" + _bitbltbuf.ToString("X16") + " trxpos=" + _trxpos.ToString("X16") + " trxreg=" + _trxreg.ToString("X16"));
            return sb.ToString();
        }

        public Gs(uint[] priv)
        {
            _priv = priv;
            Reset();
        }

        public void Reset()
        {
            Array.Clear(Vram, 0, Vram.Length);
            foreach (Context c in _ctx) { c.Frame = c.ZBuf = c.XyOffset = c.Scissor = c.Test = c.Alpha = c.Tex0 = c.Tex1 = c.Clamp = c.Fba = 0; }
            _prim = 0;
            _rgbaR = _rgbaG = _rgbaB = 0x80;
            _rgbaA = 0x80;
            _q = 1.0f;
            _vcount = 0;
            _hostActive = false;
            PrimitivesDrawn = PixelsDrawn = TransferWords = RegisterWrites = 0;
        }

        // ------------------------------------------------------------ register umum

        public void WriteRegister(int reg, ulong data)
        {
            RegisterWrites++;
            if (RegTrace != null && RegTrace.Count < 20000) RegTrace.Add("" + reg.ToString("X2") + " = " + data.ToString("X16"));
            switch (reg)
            {
                case 0x00: _prim = data & 0x7FF; _vcount = 0; break;                                 // PRIM
                case 0x01:                                                                          // RGBAQ
                    _rgbaR = (uint)(data & 0xFF);
                    _rgbaG = (uint)((data >> 8) & 0xFF);
                    _rgbaB = (uint)((data >> 16) & 0xFF);
                    _rgbaA = (uint)((data >> 24) & 0xFF);
                    _q = BitConverter.ToSingle(BitConverter.GetBytes((uint)(data >> 32)), 0);
                    break;
                case 0x02:                                                                          // ST
                    _s = BitConverter.ToSingle(BitConverter.GetBytes((uint)data), 0);
                    _t = BitConverter.ToSingle(BitConverter.GetBytes((uint)(data >> 32)), 0);
                    break;
                case 0x03: _u = (uint)(data & 0x3FFF); _v = (uint)((data >> 16) & 0x3FFF); break;   // UV
                case 0x04: VertexKick((int)(data & 0xFFFF), (int)((data >> 16) & 0xFFFF), (uint)((data >> 32) & 0xFFFFFF), (uint)((data >> 56) & 0xFF), true); break;   // XYZF2
                case 0x05: VertexKick((int)(data & 0xFFFF), (int)((data >> 16) & 0xFFFF), (uint)(data >> 32), _fog, true); break;                                    // XYZ2
                case 0x06: _ctx[0].Tex0 = data; break;
                case 0x07: _ctx[1].Tex0 = data; break;
                case 0x08: _ctx[0].Clamp = data; break;
                case 0x09: _ctx[1].Clamp = data; break;
                case 0x0A: _fog = (uint)((data >> 56) & 0xFF); break;
                case 0x0C: VertexKick((int)(data & 0xFFFF), (int)((data >> 16) & 0xFFFF), (uint)((data >> 32) & 0xFFFFFF), (uint)((data >> 56) & 0xFF), false); break;
                case 0x0D: VertexKick((int)(data & 0xFFFF), (int)((data >> 16) & 0xFFFF), (uint)(data >> 32), _fog, false); break;
                case 0x14: _ctx[0].Tex1 = data; break;
                case 0x15: _ctx[1].Tex1 = data; break;
                case 0x18: _ctx[0].XyOffset = data; break;
                case 0x19: _ctx[1].XyOffset = data; break;
                case 0x1C: _texclut = data; break;
                case 0x22: _scanmsk = data; break;
                case 0x3B: _texa = data; break;
                case 0x3D: _fogcol = data; break;
                case 0x40: _ctx[0].Scissor = data; break;
                case 0x41: _ctx[1].Scissor = data; break;
                case 0x42: _ctx[0].Alpha = data; break;
                case 0x43: _ctx[1].Alpha = data; break;
                case 0x45: _dthe = data; break;
                case 0x46: _colclamp = data; break;
                case 0x47: _ctx[0].Test = data; break;
                case 0x48: _ctx[1].Test = data; break;
                case 0x49: _pabe = data; break;
                case 0x4A: _ctx[0].Fba = data; break;
                case 0x4B: _ctx[1].Fba = data; break;
                case 0x4C: _ctx[0].Frame = data; break;
                case 0x4D: _ctx[1].Frame = data; break;
                case 0x4E: _ctx[0].ZBuf = data; break;
                case 0x4F: _ctx[1].ZBuf = data; break;
                case 0x50: _bitbltbuf = data; break;
                case 0x51: _trxpos = data; break;
                case 0x52: _trxreg = data; break;
                case 0x53: StartTransfer((int)(data & 3)); break;
                case 0x54: HostWrite64(data); break;
                case 0x61:                                                                          // FINISH
                    if (SetCsr != null) SetCsr(0x02);
                    break;
                case 0x60:                                                                          // SIGNAL
                    if (SetCsr != null) SetCsr(0x01);
                    break;
            }
        }

        // ------------------------------------------------------------ vertex

        private void VertexKick(int x, int y, uint z, uint fog, bool draw)
        {
            Context c = _ctx[(int)((_prim >> 9) & 1)];
            int ofx = (int)(c.XyOffset & 0xFFFF);
            int ofy = (int)((c.XyOffset >> 32) & 0xFFFF);

            var v = new Vertex();
            v.X = x - ofx;
            v.Y = y - ofy;
            v.Z = z;
            v.R = _rgbaR; v.G = _rgbaG; v.B = _rgbaB; v.A = _rgbaA;
            v.S = _s; v.T = _t; v.Q = _q;
            v.U = _u / 16.0f; v.V = _v / 16.0f;
            v.F = fog;

            int type = (int)(_prim & 7);
            _vq[_vcount++] = v;

            switch (type)
            {
                case 0:
                    if (draw) DrawPoint(_vq[0]);
                    _vcount = 0;
                    break;
                case 1:
                    if (_vcount == 2) { if (draw) DrawLine(_vq[0], _vq[1]); _vcount = 0; }
                    break;
                case 2:
                    if (_vcount == 2) { if (draw) DrawLine(_vq[0], _vq[1]); _vq[0] = _vq[1]; _vcount = 1; }
                    break;
                case 3:
                    if (_vcount == 3) { if (draw) DrawTriangle(_vq[0], _vq[1], _vq[2]); _vcount = 0; }
                    break;
                case 4:
                    if (_vcount == 3) { if (draw) DrawTriangle(_vq[0], _vq[1], _vq[2]); _vq[0] = _vq[1]; _vq[1] = _vq[2]; _vcount = 2; }
                    break;
                case 5:
                    if (_vcount == 3) { if (draw) DrawTriangle(_vq[0], _vq[1], _vq[2]); _vq[1] = _vq[2]; _vcount = 2; }
                    break;
                default:
                    if (_vcount == 2) { if (draw) DrawSprite(_vq[0], _vq[1]); _vcount = 0; }
                    break;
            }
        }
    }
}