using System;
using System.Runtime.InteropServices;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// Vector Unit (VU0/VU1): interpreter mikroprogram (pipeline upper/lower 64-bit) dan instruksi macro VU0.
    /// Float ala PS2 (tanpa NaN/infinity). Hasil dituliskan setelah kedua slot dieksekusi (operand dibaca sebelum tulis).
    /// Latensi pipeline tidak dimodelkan; Q/P/flag diperbarui langsung.
    /// </summary>
    public sealed partial class Vu
    {
        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U;
        }

        public readonly bool IsVu1;
        public readonly uint[] Micro;
        public readonly uint[] Data;
        public readonly uint[] Vf = new uint[128];
        public readonly int[] Vi = new int[16];
        private readonly uint[] _acc = new uint[4];
        private uint _q, _p, _i, _r = 0x3F800000;
        private uint _mac, _status, _clipFlag;
        private readonly int _dataMask;
        private readonly int _microMask;
        private readonly GifPath _path1;

        public uint Top, Itop;
        public uint Tpc;
        public long Instructions;
        public long Kicks;
        public int Runs;

        // hasil tertunda untuk pasangan instruksi yang sedang dieksekusi
        private int _upDest = -1; private int _upMask; private readonly uint[] _upVal = new uint[4];
        private int _loVfDest = -1; private int _loMask; private readonly uint[] _loVal = new uint[4];
        private int _loViDest = -1; private int _loViVal;
        private uint _macNew; private bool _macSet;
        private uint _clipNew; private bool _clipSet;
        private uint _accNewMask; private readonly uint[] _accNew = new uint[4];

        private bool _branchSet, _branchPending;
        private int _branchTarget;
        private int _pc;

        public Vu(bool isVu1, GifPath path1)
        {
            IsVu1 = isVu1;
            _path1 = path1;
            Micro = new uint[isVu1 ? 0x4000 : 0x1000];       // 16 KB / 4 KB dalam kata 32-bit
            Data = new uint[isVu1 ? 0x4000 : 0x1000];
            _dataMask = isVu1 ? 0x3FF : 0xFF;                // dalam quadword
            _microMask = isVu1 ? 0x7FF : 0x1FF;              // dalam instruksi 64-bit
            Reset();
        }

        public void Reset()
        {
            Array.Clear(Vf, 0, Vf.Length);
            Vf[3] = 0x3F800000;                              // vf0.w = 1.0
            Array.Clear(Vi, 0, Vi.Length);
            Array.Clear(_acc, 0, 4);
            _q = 0x3F800000; _p = 0; _i = 0; _r = 0x3F800000;
            _mac = _status = _clipFlag = 0;
            Top = Itop = Tpc = 0;
            Instructions = Kicks = 0;
            Runs = 0;
        }

        // ------------------------------------------------------------ float

        private static float ToF(uint bits)
        {
            uint exp = (bits >> 23) & 0xFF;
            if (exp == 0) bits &= 0x80000000u;
            else if (exp == 0xFF) bits = (bits & 0x80000000u) | 0x7F7FFFFFu;
            var fb = new FloatBits();
            fb.U = bits;
            return fb.F;
        }

        private static uint FromF(float v)
        {
            var fb = new FloatBits();
            fb.F = v;
            uint bits = fb.U;
            uint exp = (bits >> 23) & 0xFF;
            if (exp == 0) return bits & 0x80000000u;
            if (exp == 0xFF) return (bits & 0x80000000u) | 0x7F7FFFFFu;
            return bits;
        }

        private float VfF(int reg, int comp) { return ToF(Vf[reg * 4 + comp]); }

        // ------------------------------------------------------------ eksekusi mikroprogram

        /// <summary>Jalankan mikroprogram dari alamat (satuan instruksi 64-bit) sampai bit E. Mengembalikan jumlah instruksi.</summary>
        public int Run(uint startPc)
        {
            Runs++;
            _pc = (int)startPc & _microMask;
            _branchSet = false;
            _branchPending = false;
            int endAfter = -1;
            int steps = 0;

            while (steps < 200000)
            {
                steps++;
                int pc = _pc & _microMask;
                _curPc = pc;
                uint lower = Micro[pc * 2];
                uint upper = Micro[pc * 2 + 1];
                bool ibit = (upper & 0x80000000u) != 0;
                bool ebit = (upper & 0x40000000u) != 0;

                _upDest = -1; _loVfDest = -1; _loViDest = -1; _macSet = false; _clipSet = false; _accNewMask = 0;
                if (ibit) _i = lower;
                ExecUpper(upper);
                if (!ibit) ExecLower(lower);

                CommitPair();
                Instructions++;

                int next = pc + 1;
                if (_branchPending) { next = _branchTarget; _branchPending = false; }
                if (_branchSet) { _branchPending = true; _branchSet = false; }
                _pc = next;

                if (ebit && endAfter < 0) endAfter = 1;
                else if (endAfter == 0) break;
                if (endAfter > 0) endAfter--;
            }
            Tpc = (uint)(_pc & _microMask);
            return steps;
        }

        private void CommitPair()
        {
            if (_upDest > 0)
                for (int k = 0; k < 4; k++)
                    if ((_upMask & (8 >> k)) != 0) Vf[_upDest * 4 + k] = _upVal[k];
            if (_loVfDest > 0)
                for (int k = 0; k < 4; k++)
                    if ((_loMask & (8 >> k)) != 0) Vf[_loVfDest * 4 + k] = _loVal[k];
            if (_loViDest > 0) Vi[_loViDest] = _loViVal & 0xFFFF;
            if (_accNewMask != 0)
                for (int k = 0; k < 4; k++)
                    if ((_accNewMask & (8 >> k)) != 0) _acc[k] = _accNew[k];
            if (_macSet)
            {
                _mac = _macNew;
                uint st = _status & 0xFC0u;                      // sticky dipertahankan
                if ((_macNew & 0x000F) != 0) st |= 0x41;
                if ((_macNew & 0x00F0) != 0) st |= 0x82;
                if ((_macNew & 0x0F00) != 0) st |= 0x104;
                if ((_macNew & 0xF000) != 0) st |= 0x208;
                st |= _status & 0x30;                            // flag I/D tetap
                _status = st;
            }
            if (_clipSet) _clipFlag = _clipNew;
        }

        // ------------------------------------------------------------ helper operan

        private static int Dest(uint code) { return (int)((code >> 21) & 0xF); }

        private void SetUpper(int reg, int mask, float x, float y, float z, float w)
        {
            _upDest = reg;
            _upMask = mask;
            _upVal[0] = FromF(x); _upVal[1] = FromF(y); _upVal[2] = FromF(z); _upVal[3] = FromF(w);
        }

        private void SetAcc(int mask, float x, float y, float z, float w)
        {
            _accNewMask = (uint)mask;
            _accNew[0] = FromF(x); _accNew[1] = FromF(y); _accNew[2] = FromF(z); _accNew[3] = FromF(w);
        }

        private void SetMac(int mask, float x, float y, float z, float w)
        {
            uint mac = 0;
            float[] r = { x, y, z, w };
            for (int k = 0; k < 4; k++)
            {
                if ((mask & (8 >> k)) == 0) continue;
                int bit = 3 - k;
                uint bits = FromF(r[k]);
                if ((bits & 0x7FFFFFFF) == 0) mac |= 1u << bit;
                if ((bits & 0x80000000u) != 0) mac |= 1u << (bit + 4);
            }
            _macNew = mac;
            _macSet = true;
        }

        private void Finish(int fd, int mask, bool toAcc, float x, float y, float z, float w)
        {
            if (toAcc) SetAcc(mask, x, y, z, w);
            else SetUpper(fd, mask, x, y, z, w);
            SetMac(mask, x, y, z, w);
        }

        private float Bc(int reg, int comp) { return VfF(reg, comp); }

        // ------------------------------------------------------------ upper

        private void ExecUpper(uint code)
        {
            int op = (int)(code & 0x3F);
            int mask = Dest(code);
            int ft = (int)((code >> 16) & 0x1F);
            int fs = (int)((code >> 11) & 0x1F);
            int fd = (int)((code >> 6) & 0x1F);

            float sx = VfF(fs, 0), sy = VfF(fs, 1), sz = VfF(fs, 2), sw = VfF(fs, 3);
            float tx = VfF(ft, 0), ty = VfF(ft, 1), tz = VfF(ft, 2), tw = VfF(ft, 3);
            float ax = ToF(_acc[0]), ay = ToF(_acc[1]), az = ToF(_acc[2]), aw = ToF(_acc[3]);
            float q = ToF(_q), iv = ToF(_i);

            if (op >= 0x3C)
            {
                ExecUpperSpecial(code, op & 3, (int)((code >> 6) & 0x1F), mask, ft, fs);
                return;
            }

            if (op < 0x1C)
            {
                int bcIndex = op & 3;
                float b = bcIndex == 0 ? tx : (bcIndex == 1 ? ty : (bcIndex == 2 ? tz : tw));
                switch (op >> 2)
                {
                    case 0: Finish(fd, mask, false, sx + b, sy + b, sz + b, sw + b); break;                                  // ADDbc
                    case 1: Finish(fd, mask, false, sx - b, sy - b, sz - b, sw - b); break;                                  // SUBbc
                    case 2: Finish(fd, mask, false, ax + sx * b, ay + sy * b, az + sz * b, aw + sw * b); break;              // MADDbc
                    case 3: Finish(fd, mask, false, ax - sx * b, ay - sy * b, az - sz * b, aw - sw * b); break;              // MSUBbc
                    case 4: Finish(fd, mask, false, Math.Max(sx, b), Math.Max(sy, b), Math.Max(sz, b), Math.Max(sw, b)); break;   // MAXbc
                    case 5: Finish(fd, mask, false, Math.Min(sx, b), Math.Min(sy, b), Math.Min(sz, b), Math.Min(sw, b)); break;   // MINIbc
                    default: Finish(fd, mask, false, sx * b, sy * b, sz * b, sw * b); break;                                 // MULbc
                }
                return;
            }

            switch (op)
            {
                case 0x1C: Finish(fd, mask, false, sx * q, sy * q, sz * q, sw * q); break;                       // MULq
                case 0x1D: Finish(fd, mask, false, Math.Max(sx, iv), Math.Max(sy, iv), Math.Max(sz, iv), Math.Max(sw, iv)); break;  // MAXi
                case 0x1E: Finish(fd, mask, false, sx * iv, sy * iv, sz * iv, sw * iv); break;                   // MULi
                case 0x1F: Finish(fd, mask, false, Math.Min(sx, iv), Math.Min(sy, iv), Math.Min(sz, iv), Math.Min(sw, iv)); break;  // MINIi
                case 0x20: Finish(fd, mask, false, sx + q, sy + q, sz + q, sw + q); break;                       // ADDq
                case 0x21: Finish(fd, mask, false, ax + sx * q, ay + sy * q, az + sz * q, aw + sw * q); break;   // MADDq
                case 0x22: Finish(fd, mask, false, sx + iv, sy + iv, sz + iv, sw + iv); break;                   // ADDi
                case 0x23: Finish(fd, mask, false, ax + sx * iv, ay + sy * iv, az + sz * iv, aw + sw * iv); break;  // MADDi
                case 0x24: Finish(fd, mask, false, sx - q, sy - q, sz - q, sw - q); break;                       // SUBq
                case 0x25: Finish(fd, mask, false, ax - sx * q, ay - sy * q, az - sz * q, aw - sw * q); break;   // MSUBq
                case 0x26: Finish(fd, mask, false, sx - iv, sy - iv, sz - iv, sw - iv); break;                   // SUBi
                case 0x27: Finish(fd, mask, false, ax - sx * iv, ay - sy * iv, az - sz * iv, aw - sw * iv); break;  // MSUBi
                case 0x28: Finish(fd, mask, false, sx + tx, sy + ty, sz + tz, sw + tw); break;                   // ADD
                case 0x29: Finish(fd, mask, false, ax + sx * tx, ay + sy * ty, az + sz * tz, aw + sw * tw); break;   // MADD
                case 0x2A: Finish(fd, mask, false, sx * tx, sy * ty, sz * tz, sw * tw); break;                   // MUL
                case 0x2B: Finish(fd, mask, false, Math.Max(sx, tx), Math.Max(sy, ty), Math.Max(sz, tz), Math.Max(sw, tw)); break;   // MAX
                case 0x2C: Finish(fd, mask, false, sx - tx, sy - ty, sz - tz, sw - tw); break;                   // SUB
                case 0x2D: Finish(fd, mask, false, ax - sx * tx, ay - sy * ty, az - sz * tz, aw - sw * tw); break;   // MSUB
                case 0x2E:                                                                                       // OPMSUB
                    Finish(fd, mask & 0xE, false, ax - sy * tz, ay - sz * tx, az - sx * ty, aw);
                    break;
                case 0x2F: Finish(fd, mask, false, Math.Min(sx, tx), Math.Min(sy, ty), Math.Min(sz, tz), Math.Min(sw, tw)); break;   // MINI
                default:
                    Log.Once("VU upper opcode tak dikenal " + op.ToString("X2"));
                    break;
            }
        }

        private void ExecUpperSpecial(uint code, int bc, int idx, int mask, int ft, int fs)
        {
            float sx = VfF(fs, 0), sy = VfF(fs, 1), sz = VfF(fs, 2), sw = VfF(fs, 3);
            float tx = VfF(ft, 0), ty = VfF(ft, 1), tz = VfF(ft, 2), tw = VfF(ft, 3);
            float ax = ToF(_acc[0]), ay = ToF(_acc[1]), az = ToF(_acc[2]), aw = ToF(_acc[3]);
            float q = ToF(_q), iv = ToF(_i);
            float b = bc == 0 ? tx : (bc == 1 ? ty : (bc == 2 ? tz : tw));

            switch (idx)
            {
                case 0: Finish(0, mask, true, sx + b, sy + b, sz + b, sw + b); return;                           // ADDAbc
                case 1: Finish(0, mask, true, sx - b, sy - b, sz - b, sw - b); return;                           // SUBAbc
                case 2: Finish(0, mask, true, ax + sx * b, ay + sy * b, az + sz * b, aw + sw * b); return;       // MADDAbc
                case 3: Finish(0, mask, true, ax - sx * b, ay - sy * b, az - sz * b, aw - sw * b); return;       // MSUBAbc
                case 4:                                                                                          // ITOF0/4/12/15
                    {
                        float scale = bc == 0 ? 1f : (bc == 1 ? 1f / 16 : (bc == 2 ? 1f / 4096 : 1f / 32768));
                        int fd = (int)((code >> 16) & 0x1F);
                        SetUpper(fd, mask, (int)Vf[fs * 4] * scale, (int)Vf[fs * 4 + 1] * scale, (int)Vf[fs * 4 + 2] * scale, (int)Vf[fs * 4 + 3] * scale);
                        return;
                    }
                case 5:                                                                                          // FTOI0/4/12/15
                    {
                        float scale = bc == 0 ? 1f : (bc == 1 ? 16f : (bc == 2 ? 4096f : 32768f));
                        int dst = (int)((code >> 16) & 0x1F);
                        _upDest = dst;
                        _upMask = mask;
                        for (int k = 0; k < 4; k++) _upVal[k] = FtoI(VfF(fs, k) * scale);
                        return;
                    }
                case 6: Finish(0, mask, true, sx * b, sy * b, sz * b, sw * b); return;                           // MULAbc
                case 7:
                    switch (bc)
                    {
                        case 0: Finish(0, mask, true, sx * q, sy * q, sz * q, sw * q); return;                  // MULAq
                        case 1:                                                                                  // ABS
                            {
                                int dst = (int)((code >> 16) & 0x1F);
                                _upDest = dst;
                                _upMask = mask;
                                for (int k = 0; k < 4; k++) _upVal[k] = Vf[fs * 4 + k] & 0x7FFFFFFFu;
                                return;
                            }
                        case 2: Finish(0, mask, true, sx * iv, sy * iv, sz * iv, sw * iv); return;              // MULAi
                        default: ClipOp(fs, ft); return;                                                         // CLIP
                    }
                case 8:
                    switch (bc)
                    {
                        case 0: Finish(0, mask, true, sx + q, sy + q, sz + q, sw + q); return;                  // ADDAq
                        case 1: Finish(0, mask, true, ax + sx * q, ay + sy * q, az + sz * q, aw + sw * q); return;   // MADDAq
                        case 2: Finish(0, mask, true, sx + iv, sy + iv, sz + iv, sw + iv); return;              // ADDAi
                        default: Finish(0, mask, true, ax + sx * iv, ay + sy * iv, az + sz * iv, aw + sw * iv); return;  // MADDAi
                    }
                case 9:
                    switch (bc)
                    {
                        case 0: Finish(0, mask, true, sx - q, sy - q, sz - q, sw - q); return;                  // SUBAq
                        case 1: Finish(0, mask, true, ax - sx * q, ay - sy * q, az - sz * q, aw - sw * q); return;   // MSUBAq
                        case 2: Finish(0, mask, true, sx - iv, sy - iv, sz - iv, sw - iv); return;              // SUBAi
                        default: Finish(0, mask, true, ax - sx * iv, ay - sy * iv, az - sz * iv, aw - sw * iv); return;  // MSUBAi
                    }
                case 10:
                    switch (bc)
                    {
                        case 0: Finish(0, mask, true, sx + tx, sy + ty, sz + tz, sw + tw); return;              // ADDA
                        case 1: Finish(0, mask, true, ax + sx * tx, ay + sy * ty, az + sz * tz, aw + sw * tw); return;   // MADDA
                        case 2: Finish(0, mask, true, sx * tx, sy * ty, sz * tz, sw * tw); return;              // MULA
                        default: return;                                                                         // NOP
                    }
                case 11:
                    switch (bc)
                    {
                        case 0: Finish(0, mask, true, sx - tx, sy - ty, sz - tz, sw - tw); return;              // SUBA
                        case 1: Finish(0, mask, true, ax - sx * tx, ay - sy * ty, az - sz * tz, aw - sw * tw); return;   // MSUBA
                        case 2: Finish(0, mask & 0xE, true, sy * tz, sz * tx, sx * ty, aw); return;             // OPMULA
                        default: return;
                    }
                default:
                    return;                                                                                      // NOP / tak dikenal
            }
        }

        private static uint FtoI(float v)
        {
            if (v >= 2147483648.0f) return 0x7FFFFFFF;
            if (v <= -2147483648.0f) return 0x80000000;
            return (uint)(int)v;
        }

        private void ClipOp(int fs, int ft)
        {
            float w = Math.Abs(VfF(ft, 3));
            float x = VfF(fs, 0), y = VfF(fs, 1), z = VfF(fs, 2);
            uint bits = 0;
            if (x > w) bits |= 1;
            if (x < -w) bits |= 2;
            if (y > w) bits |= 4;
            if (y < -w) bits |= 8;
            if (z > w) bits |= 0x10;
            if (z < -w) bits |= 0x20;
            _clipNew = ((_clipFlag << 6) | bits) & 0xFFFFFF;
            _clipSet = true;
        }
    }
}
