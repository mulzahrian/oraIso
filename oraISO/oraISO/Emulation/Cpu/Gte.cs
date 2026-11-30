using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Cpu
{
    /// <summary>
    /// Geometry Transformation Engine (COP2) - IMPLEMENTASI PARSIAL.
    /// Register data/control lengkap, command yang ada: RTPS, RTPT, NCLIP, AVSZ3, AVSZ4,
    /// MVMVA, NCDS, SQR, OP, GPF, GPL. Flag overflow belum dihitung dan pembagi RTPS memakai
    /// pembagian biasa (bukan tabel UNR). Command warna lain (NCS, NCCS, DPCS, dst.) belum ada.
    /// Cukup untuk game 2D dan BIOS; game 3D berat perlu GTE yang dilengkapi.
    /// </summary>
    public sealed class Gte
    {
        private readonly uint[] _d = new uint[32];
        private readonly uint[] _c = new uint[32];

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
            _c[r] = v;
        }

        // ------------------------------------------------------------ helpers

        private static int Clamp(int v, int min, int max)
        {
            return v < min ? min : (v > max ? max : v);
        }

        private static long Clamp(long v, long min, long max)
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

        private int Mat(int baseReg, int row, int col)
        {
            int idx = row * 3 + col;
            uint reg = _c[baseReg + (idx >> 1)];
            return (short)((idx & 1) != 0 ? reg >> 16 : reg & 0xFFFF);
        }

        private void SetMac(int i, long v)
        {
            _d[24 + i] = (uint)(int)v;
        }

        private void SetIr(int i, long v, bool lm)
        {
            _d[8 + i] = (uint)(int)Clamp(v, lm ? 0 : -0x8000, 0x7FFF);
        }

        private int Ir(int i)
        {
            return (short)_d[8 + i];
        }

        private void PushSz(long z)
        {
            _d[16] = _d[17];
            _d[17] = _d[18];
            _d[18] = _d[19];
            _d[19] = (uint)Clamp(z, 0, 0xFFFF);
        }

        private void PushSxy(long x, long y)
        {
            _d[12] = _d[13];
            _d[13] = _d[14];
            _d[14] = (uint)(((int)Clamp(y, -0x400, 0x3FF) << 16) | ((int)Clamp(x, -0x400, 0x3FF) & 0xFFFF));
        }

        // ------------------------------------------------------------ commands

        public void Execute(uint cmd)
        {
            int sf = (int)((cmd >> 19) & 1) * 12;
            bool lm = ((cmd >> 10) & 1) != 0;

            switch (cmd & 0x3F)
            {
                case 0x01: Rtps(0, sf, lm); break;
                case 0x30: Rtps(0, sf, lm); Rtps(1, sf, lm); Rtps(2, sf, lm); break;
                case 0x06: Nclip(); break;
                case 0x2D: Avsz(3); break;
                case 0x2E: Avsz(4); break;
                case 0x12: Mvmva(cmd, sf, lm); break;
                case 0x13: Ncds(sf, lm); break;
                case 0x28: Sqr(sf, lm); break;
                case 0x0C: Op(sf, lm); break;
                case 0x3D: Gpf(sf, lm, false); break;
                case 0x3E: Gpf(sf, lm, true); break;
                default:
                    Log.Once("GTE command belum diimplementasi: " + (cmd & 0x3F).ToString("X2"));
                    break;
            }
        }

        // NCDS: normal color + depth cue, satu vector normal (V0).
        // Tahapnya adalah light matrix -> color matrix/background -> warna vertex
        // -> interpolasi far color berdasarkan IR0.
        private void Ncds(int sf, bool lm)
        {
            long vx = (short)_d[0];
            long vy = (short)(_d[0] >> 16);
            long vz = (short)_d[1];

            // Lighting: LLM * V0
            long l1 = Mat(8, 0, 0) * vx + Mat(8, 0, 1) * vy + Mat(8, 0, 2) * vz;
            long l2 = Mat(8, 1, 0) * vx + Mat(8, 1, 1) * vy + Mat(8, 1, 2) * vz;
            long l3 = Mat(8, 2, 0) * vx + Mat(8, 2, 1) * vy + Mat(8, 2, 2) * vz;
            l1 >>= sf; l2 >>= sf; l3 >>= sf;
            SetMac(1, l1); SetMac(2, l2); SetMac(3, l3);
            SetIr(1, l1, lm); SetIr(2, l2, lm); SetIr(3, l3, lm);

            // Color calculation: BK + LCM * IR
            long c1 = ((long)(int)_c[13] << 12) + Mat(16, 0, 0) * Ir(1) + Mat(16, 0, 1) * Ir(2) + Mat(16, 0, 2) * Ir(3);
            long c2 = ((long)(int)_c[14] << 12) + Mat(16, 1, 0) * Ir(1) + Mat(16, 1, 1) * Ir(2) + Mat(16, 1, 2) * Ir(3);
            long c3 = ((long)(int)_c[15] << 12) + Mat(16, 2, 0) * Ir(1) + Mat(16, 2, 1) * Ir(2) + Mat(16, 2, 2) * Ir(3);
            c1 >>= sf; c2 >>= sf; c3 >>= sf;
            SetMac(1, c1); SetMac(2, c2); SetMac(3, c3);
            SetIr(1, c1, lm); SetIr(2, c2, lm); SetIr(3, c3, lm);

            // Apply the primary RGB color, then depth-cue toward FC using IR0.
            int r = (int)(_d[6] & 0xFF);
            int g = (int)((_d[6] >> 8) & 0xFF);
            int b = (int)((_d[6] >> 16) & 0xFF);
            long ir0 = (short)_d[8];
            long m1 = ((long)r * Ir(1)) << 4;
            long m2 = ((long)g * Ir(2)) << 4;
            long m3 = ((long)b * Ir(3)) << 4;
            m1 += (((long)(int)_c[21] - m1) * ir0) >> 12;
            m2 += (((long)(int)_c[22] - m2) * ir0) >> 12;
            m3 += (((long)(int)_c[23] - m3) * ir0) >> 12;
            m1 >>= sf; m2 >>= sf; m3 >>= sf;
            SetMac(1, m1); SetMac(2, m2); SetMac(3, m3);
            SetIr(1, m1, lm); SetIr(2, m2, lm); SetIr(3, m3, lm);

            _d[20] = _d[21];
            _d[21] = _d[22];
            uint code = _d[6] & 0xFF000000u;
            uint cr = (uint)Clamp((int)_d[25] >> 4, 0, 255);
            uint cg = (uint)Clamp((int)_d[26] >> 4, 0, 255);
            uint cb = (uint)Clamp((int)_d[27] >> 4, 0, 255);
            _d[22] = cr | (cg << 8) | (cb << 16) | code;
        }

        private void Rtps(int v, int sf, bool lm)
        {
            long vx = (short)_d[v * 2];
            long vy = (short)(_d[v * 2] >> 16);
            long vz = (short)_d[v * 2 + 1];

            long m1 = (((long)(int)_c[5] << 12) + Mat(0, 0, 0) * vx + Mat(0, 0, 1) * vy + Mat(0, 0, 2) * vz) >> sf;
            long m2 = (((long)(int)_c[6] << 12) + Mat(0, 1, 0) * vx + Mat(0, 1, 1) * vy + Mat(0, 1, 2) * vz) >> sf;
            long m3 = (((long)(int)_c[7] << 12) + Mat(0, 2, 0) * vx + Mat(0, 2, 1) * vy + Mat(0, 2, 2) * vz) >> sf;
            SetMac(1, m1); SetMac(2, m2); SetMac(3, m3);
            SetIr(1, m1, lm); SetIr(2, m2, lm); SetIr(3, m3, lm);

            PushSz(m3 >> (12 - sf));
            long sz3 = _d[19] & 0xFFFF;
            long h = _c[26] & 0xFFFF;
            long n = sz3 == 0 ? 0x1FFFF : Math.Min(0x1FFFFL, (h * 0x20000 / sz3 + 1) / 2);

            long sx = ((long)(int)_c[24] + Ir(1) * n) >> 16;
            long sy = ((long)(int)_c[25] + Ir(2) * n) >> 16;
            PushSxy(sx, sy);

            long mac0 = (long)(int)_c[28] + (long)(short)_c[27] * n;
            SetMac(0, mac0);
            _d[8] = (uint)(int)Clamp(mac0 >> 12, 0, 0x1000);
        }

        private void Nclip()
        {
            long x0 = (short)_d[12], y0 = (short)(_d[12] >> 16);
            long x1 = (short)_d[13], y1 = (short)(_d[13] >> 16);
            long x2 = (short)_d[14], y2 = (short)(_d[14] >> 16);
            SetMac(0, x0 * (y1 - y2) + x1 * (y2 - y0) + x2 * (y0 - y1));
        }

        private void Avsz(int count)
        {
            long sum = (long)_d[17] + _d[18] + _d[19];
            long zsf;
            if (count == 4)
            {
                sum += _d[16];
                zsf = (short)_c[30];
            }
            else
            {
                zsf = (short)_c[29];
            }
            long mac0 = zsf * sum;
            SetMac(0, mac0);
            _d[7] = (uint)Clamp(mac0 >> 12, 0, 0xFFFF);
        }

        private void Mvmva(uint cmd, int sf, bool lm)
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

            int mbase = mx == 0 ? 0 : (mx == 1 ? 8 : 16);
            long[] t = new long[3];
            if (tx == 0) { t[0] = (int)_c[5]; t[1] = (int)_c[6]; t[2] = (int)_c[7]; }
            else if (tx == 1) { t[0] = (int)_c[13]; t[1] = (int)_c[14]; t[2] = (int)_c[15]; }
            else if (tx == 2) { t[0] = (int)_c[21]; t[1] = (int)_c[22]; t[2] = (int)_c[23]; }

            for (int i = 0; i < 3; i++)
            {
                long m = ((t[i] << 12) + Mat(mbase, i, 0) * v0 + Mat(mbase, i, 1) * v1 + Mat(mbase, i, 2) * v2) >> sf;
                SetMac(i + 1, m);
                SetIr(i + 1, m, lm);
            }
        }

        private void Sqr(int sf, bool lm)
        {
            for (int i = 1; i <= 3; i++)
            {
                long m = ((long)Ir(i) * Ir(i)) >> sf;
                SetMac(i, m);
                SetIr(i, m, lm);
            }
        }

        private void Op(int sf, bool lm)
        {
            long d1 = Mat(0, 0, 0), d2 = Mat(0, 1, 1), d3 = Mat(0, 2, 2);
            long i1 = Ir(1), i2 = Ir(2), i3 = Ir(3);
            long m1 = (i3 * d2 - i2 * d3) >> sf;
            long m2 = (i1 * d3 - i3 * d1) >> sf;
            long m3 = (i2 * d1 - i1 * d2) >> sf;
            SetMac(1, m1); SetMac(2, m2); SetMac(3, m3);
            SetIr(1, m1, lm); SetIr(2, m2, lm); SetIr(3, m3, lm);
        }

        private void Gpf(int sf, bool lm, bool accumulate)
        {
            long ir0 = (short)_d[8];
            for (int i = 1; i <= 3; i++)
            {
                long m = ir0 * Ir(i);
                if (accumulate) m += (long)(int)_d[24 + i] << sf;
                m >>= sf;
                SetMac(i, m);
                SetIr(i, m, lm);
            }

            _d[20] = _d[21];
            _d[21] = _d[22];
            uint r = (uint)Clamp((int)_d[25] >> 4, 0, 255);
            uint g = (uint)Clamp((int)_d[26] >> 4, 0, 255);
            uint b = (uint)Clamp((int)_d[27] >> 4, 0, 255);
            _d[22] = r | (g << 8) | (b << 16) | (_d[6] & 0xFF000000);
        }
    }
}
