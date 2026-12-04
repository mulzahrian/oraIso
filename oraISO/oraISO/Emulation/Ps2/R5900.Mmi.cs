using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>Instruksi multimedia (MMI) R5900: operasi paralel pada register 128-bit, HI1/LO1, dan MULT1/DIV1.</summary>
    public sealed partial class R5900
    {
        private readonly byte[] _ba = new byte[16];
        private readonly byte[] _bb = new byte[16];
        private readonly byte[] _br = new byte[16];

        private static void ToBytes(ulong lo, ulong hi, byte[] b)
        {
            for (int k = 0; k < 8; k++)
            {
                b[k] = (byte)(lo >> (8 * k));
                b[8 + k] = (byte)(hi >> (8 * k));
            }
        }

        private static void FromBytes(byte[] b, out ulong lo, out ulong hi)
        {
            lo = 0;
            hi = 0;
            for (int k = 7; k >= 0; k--)
            {
                lo = (lo << 8) | b[k];
                hi = (hi << 8) | b[8 + k];
            }
        }

        private static long Lane(byte[] b, int index, int size, bool signed)
        {
            ulong v = 0;
            for (int k = size - 1; k >= 0; k--) v = (v << 8) | b[index * size + k];
            if (signed)
            {
                int bits = size * 8;
                return ((long)(v << (64 - bits))) >> (64 - bits);
            }
            return (long)v;
        }

        private static void SetLane(byte[] b, int index, int size, long value)
        {
            for (int k = 0; k < size; k++) b[index * size + k] = (byte)(value >> (8 * k));
        }

        private void SetQ(uint rd, ulong lo, ulong hi)
        {
            if (rd == 0) return;
            R[rd] = lo;
            RH[rd] = hi;
        }

        private static long SatS(long v, int bits)
        {
            long max = (1L << (bits - 1)) - 1;
            long min = -(1L << (bits - 1));
            return v > max ? max : (v < min ? min : v);
        }

        private static long SatU(long v, int bits)
        {
            long max = (1L << bits) - 1;
            return v > max ? max : (v < 0 ? 0 : v);
        }

        private void LaneOp(int size, bool signed, uint rs, uint rt, uint rd, Func<long, long, long> f)
        {
            ToBytes(R[rs], RH[rs], _ba);
            ToBytes(R[rt], RH[rt], _bb);
            int lanes = 16 / size;
            for (int n = 0; n < lanes; n++)
                SetLane(_br, n, size, f(Lane(_ba, n, size, signed), Lane(_bb, n, size, signed)));
            ulong lo, hi;
            FromBytes(_br, out lo, out hi);
            SetQ(rd, lo, hi);
        }

        // out lane 2k = rt lane (base + k), out lane 2k+1 = rs lane (base + k)
        private void Interleave(int size, bool upper, uint rs, uint rt, uint rd)
        {
            ToBytes(R[rs], RH[rs], _ba);
            ToBytes(R[rt], RH[rt], _bb);
            int lanes = 16 / size;
            int baseLane = upper ? lanes / 2 : 0;
            for (int k = 0; k < lanes / 2; k++)
            {
                SetLane(_br, 2 * k, size, Lane(_bb, baseLane + k, size, false));
                SetLane(_br, 2 * k + 1, size, Lane(_ba, baseLane + k, size, false));
            }
            ulong lo, hi;
            FromBytes(_br, out lo, out hi);
            SetQ(rd, lo, hi);
        }

        // out lanes 0..n/2-1 = rt even lanes, out lanes n/2.. = rs even lanes
        private void PackLanes(int size, uint rs, uint rt, uint rd)
        {
            ToBytes(R[rs], RH[rs], _ba);
            ToBytes(R[rt], RH[rt], _bb);
            int lanes = 16 / size;
            for (int k = 0; k < lanes / 2; k++)
            {
                SetLane(_br, k, size, Lane(_bb, 2 * k, size, false));
                SetLane(_br, lanes / 2 + k, size, Lane(_ba, 2 * k, size, false));
            }
            ulong lo, hi;
            FromBytes(_br, out lo, out hi);
            SetQ(rd, lo, hi);
        }

        private void Permute(int size, uint rt, uint rd, int[] map)
        {
            ToBytes(R[rt], RH[rt], _bb);
            for (int k = 0; k < map.Length; k++) SetLane(_br, k, size, Lane(_bb, map[k], size, false));
            ulong lo, hi;
            FromBytes(_br, out lo, out hi);
            SetQ(rd, lo, hi);
        }

        private void ShiftLanes(int size, int mode, uint rt, uint rd, int amount)
        {
            ToBytes(R[rt], RH[rt], _bb);
            int lanes = 16 / size;
            int bits = size * 8;
            amount &= bits - 1;
            for (int n = 0; n < lanes; n++)
            {
                long v = Lane(_bb, n, size, mode == 2);
                long r = mode == 0 ? v << amount : (mode == 1 ? (long)((ulong)v >> amount) : v >> amount);
                SetLane(_br, n, size, r);
            }
            ulong lo, hi;
            FromBytes(_br, out lo, out hi);
            SetQ(rd, lo, hi);
        }

        private void Madd(uint rs, uint rt, uint rd, bool unsigned, bool upper)
        {
            ulong curLo = upper ? Lo1 : Lo;
            ulong curHi = upper ? Hi1 : Hi;
            long acc = (long)(((ulong)(uint)curHi << 32) | (uint)curLo);
            long prod = unsigned
                ? (long)((ulong)(uint)R[rs] * (ulong)(uint)R[rt])
                : (long)(int)R[rs] * (long)(int)R[rt];
            acc = unchecked(acc + prod);
            ulong lo = Sx((uint)acc);
            ulong hi = Sx((uint)(acc >> 32));
            if (upper) { Lo1 = lo; Hi1 = hi; } else { Lo = lo; Hi = hi; }
            W(rd, lo);
        }

        private void ExecMmi(uint i, uint rs, uint rt, uint rd)
        {
            uint sa = (i >> 6) & 31;

            switch (i & 0x3F)
            {
                case 0x00: Madd(rs, rt, rd, false, false); return;                           // MADD
                case 0x01: Madd(rs, rt, rd, true, false); return;                            // MADDU
                case 0x04:                                                                   // PLZCW
                    {
                        ulong r = 0;
                        for (int n = 0; n < 2; n++)
                        {
                            uint w = (uint)(R[rs] >> (32 * n));
                            if ((w & 0x80000000u) != 0) w = ~w;
                            int c = 0;
                            while (c < 32 && (w & (0x80000000u >> c)) == 0) c++;
                            r |= (ulong)(uint)(c - 1) << (32 * n);
                        }
                        W(rd, r);
                    }
                    return;
                case 0x08: ExecMmi0(sa, rs, rt, rd); return;
                case 0x09: ExecMmi2(sa, rs, rt, rd); return;
                case 0x10: W(rd, Hi1); return;                                               // MFHI1
                case 0x11: Hi1 = R[rs]; return;                                              // MTHI1
                case 0x12: W(rd, Lo1); return;                                               // MFLO1
                case 0x13: Lo1 = R[rs]; return;                                              // MTLO1
                case 0x18:                                                                   // MULT1
                    {
                        long r = (long)(int)R[rs] * (long)(int)R[rt];
                        Lo1 = Sx((uint)r);
                        Hi1 = Sx((uint)(r >> 32));
                        W(rd, Lo1);
                    }
                    return;
                case 0x19:                                                                   // MULTU1
                    {
                        ulong r = (ulong)(uint)R[rs] * (ulong)(uint)R[rt];
                        Lo1 = Sx((uint)r);
                        Hi1 = Sx((uint)(r >> 32));
                        W(rd, Lo1);
                    }
                    return;
                case 0x1A: DivSigned(rs, rt, true); return;                                  // DIV1
                case 0x1B: DivUnsigned(rs, rt, true); return;                                // DIVU1
                case 0x20: Madd(rs, rt, rd, false, true); return;                            // MADD1
                case 0x21: Madd(rs, rt, rd, true, true); return;                             // MADDU1
                case 0x28: ExecMmi1(sa, rs, rt, rd); return;
                case 0x29: ExecMmi3(sa, rs, rt, rd); return;
                case 0x30: Pmfhl(sa, rd); return;
                case 0x31: Pmthl(sa, rs); return;
                case 0x34: ShiftLanes(2, 0, rt, rd, (int)sa); return;                        // PSLLH
                case 0x36: ShiftLanes(2, 1, rt, rd, (int)sa); return;                        // PSRLH
                case 0x37: ShiftLanes(2, 2, rt, rd, (int)sa); return;                        // PSRAH
                case 0x3C: ShiftLanes(4, 0, rt, rd, (int)sa); return;                        // PSLLW
                case 0x3E: ShiftLanes(4, 1, rt, rd, (int)sa); return;                        // PSRLW
                case 0x3F: ShiftLanes(4, 2, rt, rd, (int)sa); return;                        // PSRAW
            }
            Log.Once("EE MMI tak dikenal fungsi " + (i & 0x3F).ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
        }

        private void ExecMmi0(uint sa, uint rs, uint rt, uint rd)
        {
            switch (sa)
            {
                case 0x00: LaneOp(4, true, rs, rt, rd, (a, b) => a + b); return;             // PADDW
                case 0x01: LaneOp(4, true, rs, rt, rd, (a, b) => a - b); return;             // PSUBW
                case 0x02: LaneOp(4, true, rs, rt, rd, (a, b) => a > b ? -1 : 0); return;    // PCGTW
                case 0x03: LaneOp(4, true, rs, rt, rd, (a, b) => Math.Max(a, b)); return;    // PMAXW
                case 0x04: LaneOp(2, true, rs, rt, rd, (a, b) => a + b); return;             // PADDH
                case 0x05: LaneOp(2, true, rs, rt, rd, (a, b) => a - b); return;             // PSUBH
                case 0x06: LaneOp(2, true, rs, rt, rd, (a, b) => a > b ? -1 : 0); return;    // PCGTH
                case 0x07: LaneOp(2, true, rs, rt, rd, (a, b) => Math.Max(a, b)); return;    // PMAXH
                case 0x08: LaneOp(1, true, rs, rt, rd, (a, b) => a + b); return;             // PADDB
                case 0x09: LaneOp(1, true, rs, rt, rd, (a, b) => a - b); return;             // PSUBB
                case 0x0A: LaneOp(1, true, rs, rt, rd, (a, b) => a > b ? -1 : 0); return;    // PCGTB
                case 0x10: LaneOp(4, true, rs, rt, rd, (a, b) => SatS(a + b, 32)); return;   // PADDSW
                case 0x11: LaneOp(4, true, rs, rt, rd, (a, b) => SatS(a - b, 32)); return;   // PSUBSW
                case 0x12: Interleave(4, false, rs, rt, rd); return;                         // PEXTLW
                case 0x13: PackLanes(4, rs, rt, rd); return;                                 // PPACW
                case 0x14: LaneOp(2, true, rs, rt, rd, (a, b) => SatS(a + b, 16)); return;   // PADDSH
                case 0x15: LaneOp(2, true, rs, rt, rd, (a, b) => SatS(a - b, 16)); return;   // PSUBSH
                case 0x16: Interleave(2, false, rs, rt, rd); return;                         // PEXTLH
                case 0x17: PackLanes(2, rs, rt, rd); return;                                 // PPACH
                case 0x18: LaneOp(1, true, rs, rt, rd, (a, b) => SatS(a + b, 8)); return;    // PADDSB
                case 0x19: LaneOp(1, true, rs, rt, rd, (a, b) => SatS(a - b, 8)); return;    // PSUBSB
                case 0x1A: Interleave(1, false, rs, rt, rd); return;                         // PEXTLB
                case 0x1B: PackLanes(1, rs, rt, rd); return;                                 // PPACB
            }
            Log.Once("EE MMI0 tak dikenal sa=" + sa.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
        }

        private void ExecMmi1(uint sa, uint rs, uint rt, uint rd)
        {
            switch (sa)
            {
                case 0x01: LaneOp(4, true, rs, rt, rd, (a, b) => b == int.MinValue ? int.MaxValue : Math.Abs(b)); return;   // PABSW
                case 0x02: LaneOp(4, true, rs, rt, rd, (a, b) => a == b ? -1 : 0); return;   // PCEQW
                case 0x03: LaneOp(4, true, rs, rt, rd, (a, b) => Math.Min(a, b)); return;    // PMINW
                case 0x05: LaneOp(2, true, rs, rt, rd, (a, b) => b == short.MinValue ? short.MaxValue : Math.Abs(b)); return; // PABSH
                case 0x06: LaneOp(2, true, rs, rt, rd, (a, b) => a == b ? -1 : 0); return;   // PCEQH
                case 0x07: LaneOp(2, true, rs, rt, rd, (a, b) => Math.Min(a, b)); return;    // PMINH
                case 0x0A: LaneOp(1, true, rs, rt, rd, (a, b) => a == b ? -1 : 0); return;   // PCEQB
                case 0x10: LaneOp(4, false, rs, rt, rd, (a, b) => SatU(a + b, 32)); return;  // PADDUW
                case 0x11: LaneOp(4, false, rs, rt, rd, (a, b) => SatU(a - b, 32)); return;  // PSUBUW
                case 0x12: Interleave(4, true, rs, rt, rd); return;                          // PEXTUW
                case 0x14: LaneOp(2, false, rs, rt, rd, (a, b) => SatU(a + b, 16)); return;  // PADDUH
                case 0x15: LaneOp(2, false, rs, rt, rd, (a, b) => SatU(a - b, 16)); return;  // PSUBUH
                case 0x16: Interleave(2, true, rs, rt, rd); return;                          // PEXTUH
                case 0x18: LaneOp(1, false, rs, rt, rd, (a, b) => SatU(a + b, 8)); return;   // PADDUB
                case 0x19: LaneOp(1, false, rs, rt, rd, (a, b) => SatU(a - b, 8)); return;   // PSUBUB
                case 0x1A: Interleave(1, true, rs, rt, rd); return;                          // PEXTUB
                case 0x1B: Qfsrv(rs, rt, rd); return;                                        // QFSRV
            }
            Log.Once("EE MMI1 tak dikenal sa=" + sa.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
        }

        private void ExecMmi2(uint sa, uint rs, uint rt, uint rd)
        {
            switch (sa)
            {
                case 0x00: Pmaddw(rs, rt, rd, false, true); return;                          // PMADDW
                case 0x02:                                                                   // PSLLVW
                    SetQ(rd, Sx((uint)R[rt] << (int)(R[rs] & 31)), Sx((uint)RH[rt] << (int)(RH[rs] & 31)));
                    return;
                case 0x03:                                                                   // PSRLVW
                    SetQ(rd, Sx((uint)R[rt] >> (int)(R[rs] & 31)), Sx((uint)RH[rt] >> (int)(RH[rs] & 31)));
                    return;
                case 0x08: W(rd, Hi); if (rd != 0) RH[rd] = Hi1; return;                     // PMFHI
                case 0x09: W(rd, Lo); if (rd != 0) RH[rd] = Lo1; return;                     // PMFLO
                case 0x0A:                                                                   // PINTH
                    ToBytes(R[rs], RH[rs], _ba);
                    ToBytes(R[rt], RH[rt], _bb);
                    for (int k = 0; k < 4; k++)
                    {
                        SetLane(_br, 2 * k, 2, Lane(_bb, k, 2, false));
                        SetLane(_br, 2 * k + 1, 2, Lane(_ba, 4 + k, 2, false));
                    }
                    {
                        ulong lo, hi;
                        FromBytes(_br, out lo, out hi);
                        SetQ(rd, lo, hi);
                    }
                    return;
                case 0x0C: Pmaddw(rs, rt, rd, false, false); return;                         // PMULTW
                case 0x0E: SetQ(rd, R[rt], R[rs]); return;                                   // PCPYLD
                case 0x12: SetQ(rd, R[rs] & R[rt], RH[rs] & RH[rt]); return;                 // PAND
                case 0x13: SetQ(rd, R[rs] ^ R[rt], RH[rs] ^ RH[rt]); return;                 // PXOR
                case 0x1A: Permute(2, rt, rd, new[] { 2, 1, 0, 3, 6, 5, 4, 7 }); return;     // PEXEH
                case 0x1B: Permute(2, rt, rd, new[] { 3, 2, 1, 0, 7, 6, 5, 4 }); return;     // PREVH
                case 0x1E: Permute(4, rt, rd, new[] { 2, 1, 0, 3 }); return;                 // PEXEW
                case 0x1F: Permute(4, rt, rd, new[] { 1, 2, 0, 3 }); return;                 // PROT3W
            }
            Log.Once("EE MMI2 belum diemulasikan sa=" + sa.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
        }

        private void ExecMmi3(uint sa, uint rs, uint rt, uint rd)
        {
            switch (sa)
            {
                case 0x00: Pmaddw(rs, rt, rd, true, true); return;                           // PMADDUW
                case 0x03:                                                                   // PSRAVW
                    SetQ(rd, (ulong)(long)((int)R[rt] >> (int)(R[rs] & 31)), (ulong)(long)((int)RH[rt] >> (int)(RH[rs] & 31)));
                    return;
                case 0x08: Hi = R[rs]; Hi1 = RH[rs]; return;                                 // PMTHI
                case 0x09: Lo = R[rs]; Lo1 = RH[rs]; return;                                 // PMTLO
                case 0x0A:                                                                   // PINTEH
                    ToBytes(R[rs], RH[rs], _ba);
                    ToBytes(R[rt], RH[rt], _bb);
                    for (int k = 0; k < 4; k++)
                    {
                        SetLane(_br, 2 * k, 2, Lane(_bb, 2 * k, 2, false));
                        SetLane(_br, 2 * k + 1, 2, Lane(_ba, 2 * k, 2, false));
                    }
                    {
                        ulong lo, hi;
                        FromBytes(_br, out lo, out hi);
                        SetQ(rd, lo, hi);
                    }
                    return;
                case 0x0C: Pmaddw(rs, rt, rd, true, false); return;                          // PMULTUW
                case 0x0E: SetQ(rd, RH[rs], RH[rt]); return;                                 // PCPYUD
                case 0x12: SetQ(rd, R[rs] | R[rt], RH[rs] | RH[rt]); return;                 // POR
                case 0x13: SetQ(rd, ~(R[rs] | R[rt]), ~(RH[rs] | RH[rt])); return;           // PNOR
                case 0x1A: Permute(2, rt, rd, new[] { 0, 2, 1, 3, 4, 6, 5, 7 }); return;     // PEXCH
                case 0x1B: Permute(2, rt, rd, new[] { 0, 0, 0, 0, 4, 4, 4, 4 }); return;     // PCPYH
                case 0x1E: Permute(4, rt, rd, new[] { 0, 2, 1, 3 }); return;                 // PEXCW
            }
            Log.Once("EE MMI3 belum diemulasikan sa=" + sa.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
        }

        // PMULTW/PMULTUW (accumulate = false) dan PMADDW/PMADDUW (accumulate = true) untuk kata 0 dan 2
        private void Pmaddw(uint rs, uint rt, uint rd, bool unsigned, bool accumulate)
        {
            ulong resLo = 0, resHi = 0;
            for (int half = 0; half < 2; half++)
            {
                ulong a = half == 0 ? R[rs] : RH[rs];
                ulong b = half == 0 ? R[rt] : RH[rt];
                long prod = unsigned
                    ? (long)((ulong)(uint)a * (ulong)(uint)b)
                    : (long)(int)a * (long)(int)b;
                ulong curLo = half == 0 ? Lo : Lo1;
                ulong curHi = half == 0 ? Hi : Hi1;
                if (accumulate) prod = unchecked(prod + (long)(((ulong)(uint)curHi << 32) | (uint)curLo));
                ulong lo = Sx((uint)prod);
                ulong hi = Sx((uint)(prod >> 32));
                if (half == 0) { Lo = lo; Hi = hi; resLo = (ulong)prod; }
                else { Lo1 = lo; Hi1 = hi; resHi = (ulong)prod; }
            }
            SetQ(rd, resLo, resHi);
        }

        private void Qfsrv(uint rs, uint rt, uint rd)
        {
            int shift = (int)(Sa & 0x7F);
            ulong[] v = { R[rt], RH[rt], R[rs], RH[rs], 0 };
            int w = shift / 64;
            int bit = shift % 64;
            ulong lo = bit == 0 ? v[w] : (v[w] >> bit) | (v[w + 1] << (64 - bit));
            ulong hi = bit == 0 ? v[w + 1] : (v[w + 1] >> bit) | (v[w + 2] << (64 - bit));
            SetQ(rd, lo, hi);
        }

        private void Pmfhl(uint sa, uint rd)
        {
            switch (sa)
            {
                case 0: // LW
                    SetQ(rd, (uint)Lo | ((ulong)(uint)Hi << 32), (uint)Lo1 | ((ulong)(uint)Hi1 << 32));
                    return;
                case 1: // UW
                    SetQ(rd, (uint)(Lo >> 32) | ((ulong)(uint)(Hi >> 32) << 32), (uint)(Lo1 >> 32) | ((ulong)(uint)(Hi1 >> 32) << 32));
                    return;
                case 2: // SLW
                    {
                        long a = (long)(((ulong)(uint)Hi << 32) | (uint)Lo);
                        long b = (long)(((ulong)(uint)Hi1 << 32) | (uint)Lo1);
                        SetQ(rd, Sx((uint)SatS(a, 32)), Sx((uint)SatS(b, 32)));
                    }
                    return;
                case 3: // LH
                    {
                        ulong lo = 0, hi = 0;
                        ulong[] src = { Lo, Hi, Lo1, Hi1 };
                        for (int k = 0; k < 4; k++)
                        {
                            ulong h0 = (ushort)src[k];
                            ulong h1 = (ushort)(src[k] >> 32);
                            if (k < 2) { lo |= h0 << (32 * k); lo |= h1 << (32 * k + 16); }
                            else { hi |= h0 << (32 * (k - 2)); hi |= h1 << (32 * (k - 2) + 16); }
                        }
                        SetQ(rd, lo, hi);
                    }
                    return;
            }
            Log.Once("EE PMFHL.SH belum diemulasikan di PC=" + CurrentPc.ToString("X8"));
        }

        private void Pmthl(uint sa, uint rs)
        {
            if (sa != 0)
            {
                Log.Once("EE PMTHL variasi tak dikenal di PC=" + CurrentPc.ToString("X8"));
                return;
            }
            Lo = (Lo & 0xFFFFFFFF00000000UL) | (uint)R[rs];
            Hi = (Hi & 0xFFFFFFFF00000000UL) | (uint)(R[rs] >> 32);
            Lo1 = (Lo1 & 0xFFFFFFFF00000000UL) | (uint)RH[rs];
            Hi1 = (Hi1 & 0xFFFFFFFF00000000UL) | (uint)(RH[rs] >> 32);
        }
    }
}
