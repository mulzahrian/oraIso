using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    public sealed partial class Vu
    {
        private int _curPc;

        private static int SignExtend(int value, int bits)
        {
            int shift = 32 - bits;
            return (value << shift) >> shift;
        }

        private void LoadVector(int ft, int mask, int addrQ)
        {
            int a = (addrQ & _dataMask) * 4;
            _loVfDest = ft;
            _loMask = mask;
            for (int k = 0; k < 4; k++) _loVal[k] = Data[a + k];
        }

        private void StoreVector(int fs, int mask, int addrQ)
        {
            int a = (addrQ & _dataMask) * 4;
            for (int k = 0; k < 4; k++)
                if ((mask & (8 >> k)) != 0) Data[a + k] = Vf[fs * 4 + k];
        }

        private static int FirstComp(int mask)
        {
            if ((mask & 8) != 0) return 0;
            if ((mask & 4) != 0) return 1;
            if ((mask & 2) != 0) return 2;
            return 3;
        }

        private void Branch(int target)
        {
            _branchSet = true;
            _branchTarget = target & _microMask;
        }

        private float Fsf(int fs, int field) { return VfF(fs, field); }

        private void SetQ(float value, bool divideByZero)
        {
            _q = FromF(value);
            if (divideByZero) _status = (_status & ~0x30u) | 0x20;
            else _status &= ~0x30u;
        }

        private void ExecLower(uint code)
        {
            int op = (int)(code >> 25);
            int mask = Dest(code);
            int ft = (int)((code >> 16) & 0x1F);
            int fs = (int)((code >> 11) & 0x1F);
            int it = (int)((code >> 16) & 0xF);
            int isr = (int)((code >> 11) & 0xF);
            int id = (int)((code >> 6) & 0xF);
            int imm11 = SignExtend((int)(code & 0x7FF), 11);

            switch (op)
            {
                case 0x00: LoadVector(ft, mask, Vi[isr] + imm11); return;                                  // LQ
                case 0x01: StoreVector(fs, mask, Vi[it] + imm11); return;                                  // SQ
                case 0x04:                                                                                 // ILW
                    {
                        int a = ((Vi[isr] + imm11) & _dataMask) * 4;
                        _loViDest = it;
                        _loViVal = (int)(Data[a + FirstComp(mask)] & 0xFFFF);
                        return;
                    }
                case 0x05:                                                                                 // ISW
                    {
                        int a = ((Vi[isr] + imm11) & _dataMask) * 4;
                        for (int k = 0; k < 4; k++)
                            if ((mask & (8 >> k)) != 0) Data[a + k] = (uint)(Vi[it] & 0xFFFF);
                        return;
                    }
                case 0x08:                                                                                 // IADDIU
                    _loViDest = it;
                    _loViVal = Vi[isr] + (int)(((code >> 10) & 0x7800) | (code & 0x7FF));
                    return;
                case 0x09:                                                                                 // ISUBIU
                    _loViDest = it;
                    _loViVal = Vi[isr] - (int)(((code >> 10) & 0x7800) | (code & 0x7FF));
                    return;

                case 0x10: Vi1((((_clipFlag & 0xFFFFFF) == (code & 0xFFFFFF)) ? 1 : 0)); return;           // FCEQ
                case 0x11: _clipNew = code & 0xFFFFFF; _clipSet = true; return;                           // FCSET
                case 0x12: Vi1(((_clipFlag & code & 0xFFFFFF) != 0) ? 1 : 0); return;                      // FCAND
                case 0x13: Vi1((((_clipFlag | code) & 0xFFFFFF) == 0xFFFFFF) ? 1 : 0); return;             // FCOR
                case 0x14:                                                                                 // FSEQ
                    {
                        uint imm12 = (code & 0x7FF) | ((code >> 10) & 0x800);
                        _loViDest = it;
                        _loViVal = (_status & 0xFFF) == imm12 ? 1 : 0;
                        return;
                    }
                case 0x15:                                                                                 // FSSET
                    {
                        uint imm12 = (code & 0x7FF) | ((code >> 10) & 0x800);
                        _status = (_status & 0x3F) | (imm12 & 0xFC0);
                        return;
                    }
                case 0x16:                                                                                 // FSAND
                    {
                        uint imm12 = (code & 0x7FF) | ((code >> 10) & 0x800);
                        _loViDest = it;
                        _loViVal = (int)(_status & imm12);
                        return;
                    }
                case 0x17:                                                                                 // FSOR
                    {
                        uint imm12 = (code & 0x7FF) | ((code >> 10) & 0x800);
                        _loViDest = it;
                        _loViVal = (int)(_status & 0xFFF | imm12);
                        return;
                    }
                case 0x18: _loViDest = it; _loViVal = _mac == (uint)(Vi[isr] & 0xFFFF) ? 1 : 0; return;    // FMEQ
                case 0x1A: _loViDest = it; _loViVal = (int)(_mac & (uint)Vi[isr]); return;                 // FMAND
                case 0x1B: _loViDest = it; _loViVal = (int)(_mac | (uint)Vi[isr]); return;                 // FMOR
                case 0x1C: _loViDest = it; _loViVal = (int)(_clipFlag & 0xFFF); return;                    // FCGET

                case 0x20: Branch(_curPc + 1 + imm11); return;                                             // B
                case 0x21:                                                                                 // BAL
                    _loViDest = it;
                    _loViVal = _curPc + 2;
                    Branch(_curPc + 1 + imm11);
                    return;
                case 0x24: Branch(Vi[isr]); return;                                                        // JR
                case 0x25:                                                                                 // JALR
                    _loViDest = it;
                    _loViVal = _curPc + 2;
                    Branch(Vi[isr]);
                    return;
                case 0x28: if (Vi[it] == Vi[isr]) Branch(_curPc + 1 + imm11); return;                      // IBEQ
                case 0x29: if (Vi[it] != Vi[isr]) Branch(_curPc + 1 + imm11); return;                      // IBNE
                case 0x2C: if ((short)Vi[isr] < 0) Branch(_curPc + 1 + imm11); return;                     // IBLTZ
                case 0x2D: if ((short)Vi[isr] > 0) Branch(_curPc + 1 + imm11); return;                     // IBGTZ
                case 0x2E: if ((short)Vi[isr] <= 0) Branch(_curPc + 1 + imm11); return;                    // IBLEZ
                case 0x2F: if ((short)Vi[isr] >= 0) Branch(_curPc + 1 + imm11); return;                    // IBGEZ

                case 0x40: ExecLowerArith(code); return;
                default:
                    Log.Once("VU lower opcode tak dikenal " + op.ToString("X2"));
                    return;
            }
        }

        private void Vi1(int value)
        {
            _loViDest = 1;
            _loViVal = value;
        }

        private void ExecLowerArith(uint code)
        {
            int funct = (int)(code & 0x3F);
            int mask = Dest(code);
            int ft = (int)((code >> 16) & 0x1F);
            int fs = (int)((code >> 11) & 0x1F);
            int it = (int)((code >> 16) & 0xF);
            int isr = (int)((code >> 11) & 0xF);
            int id = (int)((code >> 6) & 0xF);

            switch (funct)
            {
                case 0x30: _loViDest = id; _loViVal = Vi[isr] + Vi[it]; return;                            // IADD
                case 0x31: _loViDest = id; _loViVal = Vi[isr] - Vi[it]; return;                            // ISUB
                case 0x32: _loViDest = it; _loViVal = Vi[isr] + SignExtend((int)((code >> 6) & 0x1F), 5); return;   // IADDI
                case 0x34: _loViDest = id; _loViVal = Vi[isr] & Vi[it]; return;                            // IAND
                case 0x35: _loViDest = id; _loViVal = Vi[isr] | Vi[it]; return;                            // IOR
            }
            if (funct < 0x3C)
            {
                Log.Once("VU lower arith tak dikenal " + funct.ToString("X2"));
                return;
            }

            int idx = (int)((code >> 6) & 0x1F);
            int fsf = (int)((code >> 21) & 3);
            int ftf = (int)((code >> 23) & 3);

            switch (funct)
            {
                case 0x3C:
                    switch (idx)
                    {
                        case 0x0C:                                                                         // MOVE
                            _loVfDest = ft; _loMask = mask;
                            for (int k = 0; k < 4; k++) _loVal[k] = Vf[fs * 4 + k];
                            return;
                        case 0x0D:                                                                         // LQI
                            LoadVector(ft, mask, Vi[isr]);
                            _loViDest = isr; _loViVal = Vi[isr] + 1;
                            return;
                        case 0x0E:                                                                         // DIV
                            {
                                float a = VfF(fs, fsf), b = VfF(ft, ftf);
                                if (b == 0) SetQ(0, true);
                                if (b == 0) _q = ((FromF(a) ^ FromF(b)) & 0x80000000u) | 0x7F7FFFFFu;
                                else SetQ(a / b, false);
                                return;
                            }
                        case 0x0F: _loViDest = it; _loViVal = (int)(Vf[fs * 4 + fsf] & 0xFFFF); return;    // MTIR
                        case 0x10: Rnext(); return;                                                        // RNEXT
                        case 0x19: _loVfDest = ft; _loMask = mask; for (int k = 0; k < 4; k++) _loVal[k] = _p; return;   // MFP
                        case 0x1A: _loViDest = it; _loViVal = (int)Top; return;                            // XTOP
                        case 0x1B: Kick(Vi[isr]); return;                                                  // XGKICK
                        case 0x1C: { float x = VfF(fs, 0), y = VfF(fs, 1), z = VfF(fs, 2); _p = FromF(x * x + y * y + z * z); return; }   // ESADD
                        case 0x1D: { float x = VfF(fs, 0), y = VfF(fs, 1); _p = FromF((float)Math.Atan2(y, x)); return; }                // EATANxy
                        case 0x1E: _p = FromF((float)Math.Sqrt(Math.Abs(VfF(fs, fsf)))); return;           // ESQRT
                        case 0x1F: _p = FromF((float)Math.Sin(VfF(fs, fsf))); return;                      // ESIN
                    }
                    break;
                case 0x3D:
                    switch (idx)
                    {
                        case 0x0C:                                                                         // MR32
                            _loVfDest = ft; _loMask = mask;
                            _loVal[0] = Vf[fs * 4 + 1]; _loVal[1] = Vf[fs * 4 + 2]; _loVal[2] = Vf[fs * 4 + 3]; _loVal[3] = Vf[fs * 4];
                            return;
                        case 0x0D:                                                                         // SQI
                            StoreVector(fs, mask, Vi[it]);
                            _loViDest = it; _loViVal = Vi[it] + 1;
                            return;
                        case 0x0E:                                                                         // SQRT
                            SetQ((float)Math.Sqrt(Math.Abs(VfF(ft, ftf))), false);
                            return;
                        case 0x0F: _loVfDest = ft; _loMask = mask; for (int k = 0; k < 4; k++) _loVal[k] = (uint)(int)(short)Vi[isr]; return;   // MFIR
                        case 0x10: _loVfDest = ft; _loMask = mask; for (int k = 0; k < 4; k++) _loVal[k] = _r; return;   // RGET
                        case 0x1A: _loViDest = it; _loViVal = (int)(Itop & 0x3FF); return;                 // XITOP
                        case 0x1C: { float x = VfF(fs, 0), y = VfF(fs, 1), z = VfF(fs, 2); float s = x * x + y * y + z * z; _p = FromF(s == 0 ? float.MaxValue : 1f / s); return; }   // ERSADD
                        case 0x1D: { float x = VfF(fs, 0), z = VfF(fs, 2); _p = FromF((float)Math.Atan2(z, x)); return; }                // EATANxz
                        case 0x1E: { float v = (float)Math.Sqrt(Math.Abs(VfF(fs, fsf))); _p = FromF(v == 0 ? float.MaxValue : 1f / v); return; }   // ERSQRT
                        case 0x1F: _p = FromF((float)Math.Atan(VfF(fs, fsf))); return;                     // EATAN
                    }
                    break;
                case 0x3E:
                    switch (idx)
                    {
                        case 0x0D:                                                                         // LQD
                            _loViDest = isr; _loViVal = Vi[isr] - 1;
                            LoadVector(ft, mask, Vi[isr] - 1);
                            return;
                        case 0x0E:                                                                         // RSQRT
                            {
                                float a = VfF(fs, fsf), b = (float)Math.Sqrt(Math.Abs(VfF(ft, ftf)));
                                if (b == 0) { SetQ(0, true); _q = ((FromF(a) ^ FromF(b)) & 0x80000000u) | 0x7F7FFFFFu; }
                                else SetQ(a / b, false);
                                return;
                            }
                        case 0x0F:                                                                         // ILWR
                            {
                                int a = (Vi[isr] & _dataMask) * 4;
                                _loViDest = it;
                                _loViVal = (int)(Data[a + FirstComp(mask)] & 0xFFFF);
                                return;
                            }
                        case 0x10: _r = 0x3F800000 | (Vf[fs * 4 + fsf] & 0x7FFFFF); return;                // RINIT
                        case 0x1C: { float x = VfF(fs, 0), y = VfF(fs, 1), z = VfF(fs, 2); _p = FromF((float)Math.Sqrt(x * x + y * y + z * z)); return; }   // ELENG
                        case 0x1D: { _p = FromF(VfF(fs, 0) + VfF(fs, 1) + VfF(fs, 2) + VfF(fs, 3)); return; }   // ESUM
                        case 0x1E: { float v = VfF(fs, fsf); _p = FromF(v == 0 ? float.MaxValue : 1f / v); return; }   // ERCPR
                        case 0x1F: _p = FromF((float)Math.Exp(-VfF(fs, fsf))); return;                     // EEXP
                    }
                    break;
                case 0x3F:
                    switch (idx)
                    {
                        case 0x0D:                                                                         // SQD
                            _loViDest = it; _loViVal = Vi[it] - 1;
                            StoreVector(fs, mask, Vi[it] - 1);
                            return;
                        case 0x0E: return;                                                                 // WAITQ
                        case 0x0F:                                                                         // ISWR
                            {
                                int a = (Vi[isr] & _dataMask) * 4;
                                for (int k = 0; k < 4; k++)
                                    if ((mask & (8 >> k)) != 0) Data[a + k] = (uint)(Vi[it] & 0xFFFF);
                                return;
                            }
                        case 0x10: _r = 0x3F800000 | ((_r ^ Vf[fs * 4 + fsf]) & 0x7FFFFF); return;         // RXOR
                        case 0x1C: { float x = VfF(fs, 0), y = VfF(fs, 1), z = VfF(fs, 2); float v = (float)Math.Sqrt(x * x + y * y + z * z); _p = FromF(v == 0 ? float.MaxValue : 1f / v); return; }   // ERLENG
                        case 0x1E: return;                                                                 // WAITP
                    }
                    break;
            }
            // NOP / belum dikenal
        }

        private void Rnext()
        {
            uint r = _r & 0x7FFFFF;
            uint bit = ((r >> 22) ^ (r >> 3)) & 1;
            r = ((r << 1) | bit) & 0x7FFFFF;
            _r = 0x3F800000 | r;
        }

        private void Kick(int addrQ)
        {
            Kicks++;
            if (!IsVu1 || _path1 == null) return;
            int a = addrQ & _dataMask;
            for (int n = 0; n < 0x10000; n++)
            {
                int w = a * 4;
                ulong lo = Data[w] | ((ulong)Data[w + 1] << 32);
                ulong hi = Data[w + 2] | ((ulong)Data[w + 3] << 32);
                _path1.WriteQuad(lo, hi);
                a = (a + 1) & _dataMask;
                if (_path1.PacketDone) break;
            }
        }
    }
}
