using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Cpu
{
    /// <summary>
    /// Geometry Transformation Engine (COP2). Semua command GTE diimplementasi, lengkap dengan
    /// flag overflow/saturasi (register FLAG), MAC 44-bit, pembagi UNR untuk RTPS/RTPT, dan quirk
    /// MVMVA (matriks "garbage" dan bug far color).
    /// </summary>
    public sealed class Gte
    {
        private readonly uint[] _d = new uint[32];
        private readonly uint[] _c = new uint[32];
        private static readonly byte[] Unr = BuildUnrTable();

        // state command yang sedang berjalan
        private int _sf;
        private bool _lm;

        private static byte[] BuildUnrTable()
        {
            var t = new byte[257];
            for (int i = 0; i < t.Length; i++)
                t[i] = (byte)Math.Max(0, ((0x40000 / (i + 0x100)) + 1) / 2 - 0x101);
            return t;
        }

        // ------------------------------------------------------------ register access

        public uint ReadData(uint r)
        {
            switch (r)
            {
                case 1: case 3: case 5: case 8: case 9: case 10: case 11:
                    return (uint)(int)(short)_d[r];
                case 7: case 16: case 17: case 18: case 19:
                    return _d[r] & 0xFFFF;
                case 15:
                    return _d[14];                       // SXYP membaca SXY2
                case 28:
                case 29:
                    {
                        uint rr = (uint)Clamp((int)(short)_d[9] >> 7, 0, 0x1F);
                        uint gg = (uint)Clamp((int)(short)_d[10] >> 7, 0, 0x1F);
                        uint bb = (uint)Clamp((int)(short)_d[11] >> 7, 0, 0x1F);
                        return rr | (gg << 5) | (bb << 10);
                    }
                case 31:
                    return (uint)LeadingBits((int)_d[30]);
                default:
                    return _d[r];
            }
        }

        public void WriteData(uint r, uint v)
        {
            switch (r)
            {
                case 15: // SXYP: push FIFO
                    _d[12] = _d[13];
                    _d[13] = _d[14];
                    _d[14] = v;
                    break;
                case 28: // IRGB
                    _d[9] = (v & 0x1F) << 7;
                    _d[10] = ((v >> 5) & 0x1F) << 7;
                    _d[11] = ((v >> 10) & 0x1F) << 7;
                    break;
                case 29:
                case 31:
                    break;
                default:
                    _d[r] = v;
                    break;
            }
        }

        public uint ReadControl(uint r)
        {
            switch (r)
            {
                case 4: case 12: case 20: case 26: case 27: case 29: case 30:
                    return (uint)(int)(short)_c[r];
                case 31:
                    {
                        uint f = _c[31] & 0x7FFFF000;
                        if ((f & 0x7F87E000) != 0) f |= 0x80000000;
                        return f;
                    }
                default:
                    return _c[r];
            }
        }

        public void WriteControl(uint r, uint v)
        {
            _c[r] = r == 31 ? (v & 0x7FFFF000) : v;
        }

        // ------------------------------------------------------------ helpers

        private static int Clamp(int v, int min, int max)
        {
            return v < min ? min : (v > max ? max : v);
        }

        private static int LeadingBits(int v)
        {
            uint x = (uint)v;
            if ((v & 0x80000000) != 0) x = ~x;
            int n = 0;
            for (uint m = 0x80000000; m != 0 && (x & m) == 0; m >>= 1) n++;
            return n;
        }

        private void Flag(int bit)
        {
            _c[31] |= 1u << bit;
        }

        private long Mat(int baseReg, int row, int col)
        {
            int idx = row * 3 + col;
            uint reg = _c[baseReg + (idx >> 1)];
            return (short)((idx & 1) != 0 ? reg >> 16 : reg & 0xFFFF);
        }

        /// <summary>Elemen matriks untuk MVMVA: 0 = RT, 1 = LLM, 2 = LCM, 3 = matriks "garbage".</summary>
        private long MatSel(int mx, int row, int col)
        {
            switch (mx)
            {
                case 0: return Mat(0, row, col);
                case 1: return Mat(8, row, col);
                case 2: return Mat(16, row, col);
            }
            long red = (_d[6] & 0xFF) << 4;
            if (row == 0) return col == 0 ? -red : (col == 1 ? red : (short)_d[8]);
            if (row == 1) return Mat(0, 0, 2);
            return Mat(0, 1, 1);
        }

        private long Ir(int i)
        {
            return (short)_d[8 + i];
        }

        /// <summary>Cek overflow 44-bit untuk MAC1..3 dan kembalikan nilai yang dipotong ke 44 bit.</summary>
        private long A(int i, long v)
        {
            if (v > 0x7FFFFFFFFFFL) Flag(31 - i);
            else if (v < -0x80000000000L) Flag(28 - i);
            return (v << 20) >> 20;
        }

        private void SetMac0(long v)
        {
            if (v > 0x7FFFFFFFL) Flag(16);
            else if (v < -0x80000000L) Flag(15);
            _d[24] = (uint)(int)v;
        }

        private void SetIr(int i, long v, bool lm)
        {
            long min = lm ? 0 : -0x8000;
            if (v > 0x7FFF) { Flag(25 - i); v = 0x7FFF; }
            else if (v < min) { Flag(25 - i); v = min; }
            _d[8 + i] = (uint)(int)v;
        }

        /// <summary>MAC1..3 = nilai 44-bit >> sf, IR1..3 = saturasi MAC.</summary>
        private void Finish(long m1, long m2, long m3)
        {
            long a = m1 >> _sf, b = m2 >> _sf, c = m3 >> _sf;
            _d[25] = (uint)(int)a;
            _d[26] = (uint)(int)b;
            _d[27] = (uint)(int)c;
            SetIr(1, (int)a, _lm);
            SetIr(2, (int)b, _lm);
            SetIr(3, (int)c, _lm);
        }

        private void PushColor()
        {
            _d[20] = _d[21];
            _d[21] = _d[22];
            uint r = SatColor(1, (int)_d[25] >> 4);
            uint g = SatColor(2, (int)_d[26] >> 4);
            uint b = SatColor(3, (int)_d[27] >> 4);
            _d[22] = r | (g << 8) | (b << 16) | (_d[6] & 0xFF000000u);
        }

        private uint SatColor(int i, int v)
        {
            if (v < 0) { Flag(22 - i); return 0; }
            if (v > 255) { Flag(22 - i); return 255; }
            return (uint)v;
        }

        private void PushSz(long z)
        {
            _d[16] = _d[17];
            _d[17] = _d[18];
            _d[18] = _d[19];
            if (z < 0) { Flag(18); z = 0; }
            else if (z > 0xFFFF) { Flag(18); z = 0xFFFF; }
            _d[19] = (uint)z;
        }

        private void PushSxy(long x, long y)
        {
            if (x < -0x400) { Flag(14); x = -0x400; }
            else if (x > 0x3FF) { Flag(14); x = 0x3FF; }
            if (y < -0x400) { Flag(13); y = -0x400; }
            else if (y > 0x3FF) { Flag(13); y = 0x3FF; }
            _d[12] = _d[13];
            _d[13] = _d[14];
            _d[14] = (uint)(((int)y << 16) | ((int)x & 0xFFFF));
        }

        private long Divide(uint h, uint sz3)
        {
            if (h >= sz3 * 2u)
            {
                Flag(17);
                return 0x1FFFF;
            }

            int z = 0;
            for (uint m = 0x8000; (sz3 & m) == 0; m >>= 1) z++;
            ulong n = (ulong)h << z;
            uint d = sz3 << z;
            uint u = (uint)Unr[(d - 0x7FC0) >> 7] + 0x101;
            d = (0x2000080u - d * u) >> 8;
            d = (0x0000080u + d * u) >> 8;
            ulong r = ((n * d) + 0x8000) >> 16;
            return (long)Math.Min(0x1FFFFUL, r);
        }

        // ------------------------------------------------------------ commands

        public void Execute(uint cmd)
        {
            _sf = (int)((cmd >> 19) & 1) * 12;
            _lm = ((cmd >> 10) & 1) != 0;
            _c[31] = 0;

            switch (cmd & 0x3F)
            {
                case 0x01: Rtp(0); break;                                           // RTPS
                case 0x06: Nclip(); break;                                          // NCLIP
                case 0x0C: Op(); break;                                             // OP
                case 0x10: Dpcs(); break;                                           // DPCS
                case 0x11: Intpl(); break;                                          // INTPL
                case 0x12: Mvmva(cmd); break;                                       // MVMVA
                case 0x13: Ncd(0); break;                                           // NCDS
                case 0x14: Cdp(); break;                                            // CDP
                case 0x16: Ncd(0); Ncd(1); Ncd(2); break;                           // NCDT
                case 0x1B: Ncc(0); break;                                           // NCCS
                case 0x1C: Cc(); break;                                             // CC
                case 0x1E: Ncs(0); break;                                           // NCS
                case 0x20: Ncs(0); Ncs(1); Ncs(2); break;                           // NCT
                case 0x28: Sqr(); break;                                            // SQR
                case 0x29: Dcpl(); break;                                           // DCPL
                case 0x2A: Dpct(); break;                                           // DPCT
                case 0x2D: Avsz(3); break;                                          // AVSZ3
                case 0x2E: Avsz(4); break;                                          // AVSZ4
                case 0x30: Rtp(0); Rtp(1); Rtp(2); break;                           // RTPT
                case 0x3D: Gpf(false); break;                                       // GPF
                case 0x3E: Gpf(true); break;                                        // GPL
                case 0x3F: Ncc(0); Ncc(1); Ncc(2); break;                           // NCCT
                default:
                    Log.Once("GTE command tak dikenal: " + (cmd & 0x3F).ToString("X2"));
                    break;
            }
        }

        // matriks * vektor + translation (dalam 1.19.12), hasil ke MAC1..3 dan IR1..3
        private void MatVec(int mx, long v0, long v1, long v2, long t0, long t1, long t2)
        {
            long m1 = A(1, A(1, A(1, (t0 << 12) + MatSel(mx, 0, 0) * v0) + MatSel(mx, 0, 1) * v1) + MatSel(mx, 0, 2) * v2);
            long m2 = A(2, A(2, A(2, (t1 << 12) + MatSel(mx, 1, 0) * v0) + MatSel(mx, 1, 1) * v1) + MatSel(mx, 1, 2) * v2);
            long m3 = A(3, A(3, A(3, (t2 << 12) + MatSel(mx, 2, 0) * v0) + MatSel(mx, 2, 1) * v1) + MatSel(mx, 2, 2) * v2);
            Finish(m1, m2, m3);
        }

        // IR = BK + LCM * (LLM * V[v])
        private void Light(int v)
        {
            long vx = (short)_d[v * 2];
            long vy = (short)(_d[v * 2] >> 16);
            long vz = (short)_d[v * 2 + 1];
            MatVec(1, vx, vy, vz, 0, 0, 0);
            ColorMatrix();
        }

        // IR = BK + LCM * IR
        private void ColorMatrix()
        {
            MatVec(2, Ir(1), Ir(2), Ir(3), (int)_c[13], (int)_c[14], (int)_c[15]);
        }

        // [MAC] = [R,G,B] * IR << 4
        private void MulColor(out long m1, out long m2, out long m3)
        {
            m1 = A(1, ((long)(_d[6] & 0xFF) * Ir(1)) << 4);
            m2 = A(2, ((long)((_d[6] >> 8) & 0xFF) * Ir(2)) << 4);
            m3 = A(3, ((long)((_d[6] >> 16) & 0xFF) * Ir(3)) << 4);
        }

        // [MAC] = [MAC] + (FC - [MAC]) * IR0
        private void Interpolate(ref long m1, ref long m2, ref long m3)
        {
            long ir0 = (short)_d[8];
            long t1 = A(1, ((long)(int)_c[21] << 12) - m1) >> _sf;
            long t2 = A(2, ((long)(int)_c[22] << 12) - m2) >> _sf;
            long t3 = A(3, ((long)(int)_c[23] << 12) - m3) >> _sf;
            SetIr(1, t1, false);
            SetIr(2, t2, false);
            SetIr(3, t3, false);
            m1 = A(1, Ir(1) * ir0 + m1);
            m2 = A(2, Ir(2) * ir0 + m2);
            m3 = A(3, Ir(3) * ir0 + m3);
        }

        private void FinishColor(long m1, long m2, long m3)
        {
            Finish(m1, m2, m3);
            PushColor();
        }

        private void Ncs(int v)
        {
            Light(v);
            PushColor();
        }

        private void Ncc(int v)
        {
            Light(v);
            long m1, m2, m3;
            MulColor(out m1, out m2, out m3);
            FinishColor(m1, m2, m3);
        }

        private void Ncd(int v)
        {
            Light(v);
            long m1, m2, m3;
            MulColor(out m1, out m2, out m3);
            Interpolate(ref m1, ref m2, ref m3);
            FinishColor(m1, m2, m3);
        }

        private void Cc()
        {
            ColorMatrix();
            long m1, m2, m3;
            MulColor(out m1, out m2, out m3);
            FinishColor(m1, m2, m3);
        }

        private void Cdp()
        {
            ColorMatrix();
            long m1, m2, m3;
            MulColor(out m1, out m2, out m3);
            Interpolate(ref m1, ref m2, ref m3);
            FinishColor(m1, m2, m3);
        }

        private void Dcpl()
        {
            long m1, m2, m3;
            MulColor(out m1, out m2, out m3);
            Interpolate(ref m1, ref m2, ref m3);
            FinishColor(m1, m2, m3);
        }

        private void Dpcs()
        {
            long m1 = (long)(_d[6] & 0xFF) << 16;
            long m2 = (long)((_d[6] >> 8) & 0xFF) << 16;
            long m3 = (long)((_d[6] >> 16) & 0xFF) << 16;
            Interpolate(ref m1, ref m2, ref m3);
            FinishColor(m1, m2, m3);
        }

        private void Dpct()
        {
            for (int i = 0; i < 3; i++)
            {
                long m1 = (long)(_d[20] & 0xFF) << 16;
                long m2 = (long)((_d[20] >> 8) & 0xFF) << 16;
                long m3 = (long)((_d[20] >> 16) & 0xFF) << 16;
                Interpolate(ref m1, ref m2, ref m3);
                FinishColor(m1, m2, m3);
            }
        }

        private void Intpl()
        {
            long m1 = Ir(1) << 12, m2 = Ir(2) << 12, m3 = Ir(3) << 12;
            Interpolate(ref m1, ref m2, ref m3);
            FinishColor(m1, m2, m3);
        }

        private void Rtp(int v)
        {
            long vx = (short)_d[v * 2];
            long vy = (short)(_d[v * 2] >> 16);
            long vz = (short)_d[v * 2 + 1];

            long m1 = A(1, A(1, A(1, ((long)(int)_c[5] << 12) + Mat(0, 0, 0) * vx) + Mat(0, 0, 1) * vy) + Mat(0, 0, 2) * vz);
            long m2 = A(2, A(2, A(2, ((long)(int)_c[6] << 12) + Mat(0, 1, 0) * vx) + Mat(0, 1, 1) * vy) + Mat(0, 1, 2) * vz);
            long m3 = A(3, A(3, A(3, ((long)(int)_c[7] << 12) + Mat(0, 2, 0) * vx) + Mat(0, 2, 1) * vy) + Mat(0, 2, 2) * vz);

            long a = m1 >> _sf, b = m2 >> _sf, c = m3 >> _sf;
            _d[25] = (uint)(int)a;
            _d[26] = (uint)(int)b;
            _d[27] = (uint)(int)c;
            SetIr(1, (int)a, _lm);
            SetIr(2, (int)b, _lm);

            // IR3: flag saturasi dihitung dari (m3 >> 12) tanpa lm, nilainya mengikuti MAC3 + lm.
            long z12 = m3 >> 12;
            if (z12 < -0x8000 || z12 > 0x7FFF) Flag(22);
            long ir3 = (int)c;
            long min3 = _lm ? 0 : -0x8000;
            _d[11] = (uint)(int)(ir3 < min3 ? min3 : (ir3 > 0x7FFF ? 0x7FFF : ir3));

            PushSz(z12);

            long n = Divide(_c[26] & 0xFFFF, _d[19] & 0xFFFF);

            long sx = (long)(int)_c[24] + Ir(1) * n;
            SetMac0(sx);
            long sy = (long)(int)_c[25] + Ir(2) * n;
            SetMac0(sy);
            PushSxy(sx >> 16, sy >> 16);

            long mac0 = n * (short)_c[27] + (int)_c[28];
            SetMac0(mac0);
            long ir0 = mac0 >> 12;
            if (ir0 < 0) { Flag(12); ir0 = 0; }
            else if (ir0 > 0x1000) { Flag(12); ir0 = 0x1000; }
            _d[8] = (uint)ir0;
        }

        private void Nclip()
        {
            long x0 = (short)_d[12], y0 = (short)(_d[12] >> 16);
            long x1 = (short)_d[13], y1 = (short)(_d[13] >> 16);
            long x2 = (short)_d[14], y2 = (short)(_d[14] >> 16);
            SetMac0(x0 * y1 + x1 * y2 + x2 * y0 - x0 * y2 - x1 * y0 - x2 * y1);
        }

        private void Avsz(int count)
        {
            long sum = (long)(_d[17] & 0xFFFF) + (_d[18] & 0xFFFF) + (_d[19] & 0xFFFF);
            long zsf;
            if (count == 4)
            {
                sum += _d[16] & 0xFFFF;
                zsf = (short)_c[30];
            }
            else
            {
                zsf = (short)_c[29];
            }
            long mac0 = zsf * sum;
            SetMac0(mac0);
            long otz = mac0 >> 12;
            if (otz < 0) { Flag(18); otz = 0; }
            else if (otz > 0xFFFF) { Flag(18); otz = 0xFFFF; }
            _d[7] = (uint)otz;
        }

        private void Mvmva(uint cmd)
        {
            int mx = (int)((cmd >> 17) & 3);
            int vx = (int)((cmd >> 15) & 3);
            int tx = (int)((cmd >> 13) & 3);

            long v0, v1, v2;
            if (vx == 3) { v0 = Ir(1); v1 = Ir(2); v2 = Ir(3); }
            else
            {
                v0 = (short)_d[vx * 2];
                v1 = (short)(_d[vx * 2] >> 16);
                v2 = (short)_d[vx * 2 + 1];
            }

            long[] t = new long[3];
            if (tx == 0) { t[0] = (int)_c[5]; t[1] = (int)_c[6]; t[2] = (int)_c[7]; }
            else if (tx == 1) { t[0] = (int)_c[13]; t[1] = (int)_c[14]; t[2] = (int)_c[15]; }
            else if (tx == 2) { t[0] = (int)_c[21]; t[1] = (int)_c[22]; t[2] = (int)_c[23]; }

            long[] m = new long[3];
            for (int i = 0; i < 3; i++)
            {
                long first = (t[i] << 12) + MatSel(mx, i, 0) * v0;
                if (tx == 2)
                {
                    // bug hardware: dengan far color, hanya flag dari penjumlahan pertama yang dihitung,
                    // hasilnya cuma dari kolom 2 dan 3 matriks.
                    A(i + 1, first);
                    SetIr(i + 1, (int)(first >> _sf), false);
                    m[i] = A(i + 1, A(i + 1, MatSel(mx, i, 1) * v1) + MatSel(mx, i, 2) * v2);
                }
                else
                {
                    m[i] = A(i + 1, A(i + 1, A(i + 1, first) + MatSel(mx, i, 1) * v1) + MatSel(mx, i, 2) * v2);
                }
            }
            Finish(m[0], m[1], m[2]);
        }

        private void Sqr()
        {
            long m1 = Ir(1) * Ir(1), m2 = Ir(2) * Ir(2), m3 = Ir(3) * Ir(3);
            Finish(m1, m2, m3);
        }

        private void Op()
        {
            long d1 = Mat(0, 0, 0), d2 = Mat(0, 1, 1), d3 = Mat(0, 2, 2);
            long i1 = Ir(1), i2 = Ir(2), i3 = Ir(3);
            long m1 = A(1, i3 * d2 - i2 * d3);
            long m2 = A(2, i1 * d3 - i3 * d1);
            long m3 = A(3, i2 * d1 - i1 * d2);
            Finish(m1, m2, m3);
        }

        private void Gpf(bool accumulate)
        {
            long ir0 = (short)_d[8];
            long m1 = Ir(1) * ir0, m2 = Ir(2) * ir0, m3 = Ir(3) * ir0;
            if (accumulate)
            {
                m1 += (long)(int)_d[25] << _sf;
                m2 += (long)(int)_d[26] << _sf;
                m3 += (long)(int)_d[27] << _sf;
            }
            FinishColor(A(1, m1), A(2, m2), A(3, m3));
        }
    }
}
