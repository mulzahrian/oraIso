using System;
using System.Runtime.InteropServices;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>COP1 (FPU single precision ala EE: tanpa NaN/infinity) dan COP2 (VU0 macro mode, baru transfer register).</summary>
    public sealed partial class R5900
    {
        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public uint U;
        }

        public readonly uint[] Fpr = new uint[32];
        private uint _accBits;
        private uint _fcr31;
        public readonly ulong[] Vf = new ulong[64];         // 32 register VF 128-bit (lo, hi)
        public readonly uint[] VuControl = new uint[32];    // VI0..15 + register kontrol

        private void ResetCoprocessors()
        {
            Array.Clear(Fpr, 0, 32);
            _accBits = 0;
            _fcr31 = 0;
            Array.Clear(Vf, 0, 64);
            Array.Clear(VuControl, 0, 32);
        }

        private static float ToFloat(uint bits)
        {
            // EE: denormal dianggap nol, infinity/NaN dijepit ke nilai terbesar
            uint exp = (bits >> 23) & 0xFF;
            if (exp == 0) bits &= 0x80000000u;
            else if (exp == 0xFF) bits = (bits & 0x80000000u) | 0x7F7FFFFFu;
            var fb = new FloatBits();
            fb.U = bits;
            return fb.F;
        }

        private static uint FromFloat(float value)
        {
            var fb = new FloatBits();
            fb.F = value;
            uint bits = fb.U;
            uint exp = (bits >> 23) & 0xFF;
            if (exp == 0) return bits & 0x80000000u;
            if (exp == 0xFF) return (bits & 0x80000000u) | 0x7F7FFFFFu;
            return bits;
        }

        private float Fs(uint r) { return ToFloat(Fpr[r]); }
        private float Acc { get { return ToFloat(_accBits); } set { _accBits = FromFloat(value); } }

        private void ExecCop1(uint i, uint rs, uint rt, uint rd)
        {
            uint fd = (i >> 6) & 31;
            uint fs = rd;
            uint ft = rt;

            switch (rs)
            {
                case 0x00: W(rt, Sx(Fpr[rd])); return;                                      // MFC1
                case 0x02:                                                                   // CFC1
                    W(rt, Sx(rd == 31 ? _fcr31 : (rd == 0 ? 0x2E00u : 0u)));
                    return;
                case 0x04: Fpr[rd] = (uint)R[rt]; return;                                   // MTC1
                case 0x06: if (rd == 31) _fcr31 = (uint)R[rt] & 0x0183FFFCu; return;        // CTC1
                case 0x08:                                                                   // BC1F/BC1T/BC1FL/BC1TL
                    {
                        bool c = (_fcr31 & 0x00800000) != 0;
                        int simm = (short)i;
                        switch (rt)
                        {
                            case 0: Branch(!c, simm); break;
                            case 1: Branch(c, simm); break;
                            case 2: BranchLikely(!c, simm); break;
                            case 3: BranchLikely(c, simm); break;
                        }
                    }
                    return;
                case 0x14: // format W
                    if ((i & 0x3F) == 0x20) Fpr[fd] = FromFloat((float)(int)Fpr[fs]);        // CVT.S.W
                    else Log.Once("EE FPU format W fungsi tak dikenal " + (i & 0x3F).ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    return;
                case 0x10: break;
                default:
                    Log.Once("EE COP1 rs tak dikenal " + rs.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    return;
            }

            float a = Fs(fs);
            float b = Fs(ft);
            switch (i & 0x3F)
            {
                case 0x00: Fpr[fd] = FromFloat(a + b); break;                               // ADD.S
                case 0x01: Fpr[fd] = FromFloat(a - b); break;                               // SUB.S
                case 0x02: Fpr[fd] = FromFloat(a * b); break;                               // MUL.S
                case 0x03: Fpr[fd] = b == 0 ? ((Fpr[fs] ^ Fpr[ft]) & 0x80000000u) | 0x7F7FFFFFu : FromFloat(a / b); break;   // DIV.S
                case 0x04: Fpr[fd] = FromFloat((float)Math.Sqrt(Math.Abs(b))); break;       // SQRT.S
                case 0x05: Fpr[fd] = Fpr[fs] & 0x7FFFFFFFu; break;                          // ABS.S
                case 0x06: Fpr[fd] = Fpr[fs]; break;                                        // MOV.S
                case 0x07: Fpr[fd] = Fpr[fs] ^ 0x80000000u; break;                          // NEG.S
                case 0x16:                                                                   // RSQRT.S
                    {
                        float root = (float)Math.Sqrt(Math.Abs(b));
                        Fpr[fd] = root == 0 ? ((Fpr[fs] ^ Fpr[ft]) & 0x80000000u) | 0x7F7FFFFFu : FromFloat(a / root);
                    }
                    break;
                case 0x18: Acc = a + b; break;                                              // ADDA.S
                case 0x19: Acc = a - b; break;                                              // SUBA.S
                case 0x1A: Acc = a * b; break;                                              // MULA.S
                case 0x1C: Fpr[fd] = FromFloat(Acc + a * b); break;                         // MADD.S
                case 0x1D: Fpr[fd] = FromFloat(Acc - a * b); break;                         // MSUB.S
                case 0x1E: Acc = Acc + a * b; break;                                        // MADDA.S
                case 0x1F: Acc = Acc - a * b; break;                                        // MSUBA.S
                case 0x24:                                                                   // CVT.W.S
                    if (a >= 2147483648.0f) Fpr[fd] = 0x7FFFFFFFu;
                    else if (a <= -2147483648.0f) Fpr[fd] = 0x80000000u;
                    else Fpr[fd] = (uint)(int)a;
                    break;
                case 0x28: Fpr[fd] = FromFloat(Math.Max(a, b)); break;                      // MAX.S
                case 0x29: Fpr[fd] = FromFloat(Math.Min(a, b)); break;                      // MIN.S
                case 0x30: SetCondition(false); break;                                      // C.F
                case 0x32: SetCondition(a == b); break;                                     // C.EQ
                case 0x34: SetCondition(a < b); break;                                      // C.LT
                case 0x36: SetCondition(a <= b); break;                                     // C.LE
                default:
                    Log.Once("EE FPU fungsi tak dikenal " + (i & 0x3F).ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    break;
            }
        }

        private void SetCondition(bool value)
        {
            if (value) _fcr31 |= 0x00800000; else _fcr31 &= ~0x00800000u;
        }

        private void ExecCop2(uint i, uint rs, uint rt, uint rd)
        {
            switch (rs)
            {
                case 0x00: W(rt, Sx((uint)Vf[rd * 2 + 0])); return;                         // MFC2 (sementara: kata 0 saja)
                case 0x01: if (rt != 0) { R[rt] = Vf[rd * 2]; RH[rt] = Vf[rd * 2 + 1]; } return;     // QMFC2
                case 0x02: W(rt, Sx(VuControl[rd])); return;                                // CFC2
                case 0x04: Vf[rd * 2] = (Vf[rd * 2] & 0xFFFFFFFF00000000UL) | (uint)R[rt]; return;    // MTC2
                case 0x05: Vf[rd * 2] = R[rt]; Vf[rd * 2 + 1] = RH[rt]; return;             // QMTC2
                case 0x06: VuControl[rd] = (uint)R[rt]; return;                             // CTC2
                case 0x08:                                                                   // BC2F/BC2T: VU0 tidak pernah sibuk
                    {
                        int simm = (short)i;
                        switch (rt)
                        {
                            case 0: Branch(true, simm); break;
                            case 1: Branch(false, simm); break;
                            case 2: BranchLikely(true, simm); break;
                            case 3: BranchLikely(false, simm); break;
                        }
                    }
                    return;
            }
            Log.Once("EE VU0 macro belum diemulasikan (dilewati): COP2 rs=" + rs.ToString("X2") + ", fungsi=" + (i & 0x3F).ToString("X2"));
        }
    }
}
