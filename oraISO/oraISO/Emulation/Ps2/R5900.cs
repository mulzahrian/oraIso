using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// CPU Emotion Engine (MIPS R5900): MIPS III/IV 64-bit dengan register umum 128-bit, instruksi MMI,
    /// COP0 (TLB 48 entry), COP1 (FPU single), dan COP2 (VU0 macro mode, baru load/store/transfer register).
    /// Interpreter sederhana tanpa pipeline: 1 instruksi per Step, delay slot untuk branch, tanpa load delay.
    /// </summary>
    public sealed partial class R5900
    {
        private sealed class TlbEntry
        {
            public bool Used;
            public uint PageMask, EntryHi, Lo0, Lo1;
            public bool Global;
        }

        private readonly Ps2Bus _bus;

        public readonly ulong[] R = new ulong[32];       // 64 bit bawah GPR
        public readonly ulong[] RH = new ulong[32];      // 64 bit atas GPR (128-bit)
        public ulong Hi, Lo, Hi1, Lo1;
        public uint Sa;
        public uint Pc, NextPc, CurrentPc;

        // COP0
        public uint Index, EntryLo0, EntryLo1, Context, PageMask, Wired, BadVAddr, Count, EntryHi, Compare;
        public uint Status, Cause, Epc, ErrorEpc, Config, PRId;
        private readonly uint[] _cp0Misc = new uint[32];
        private readonly TlbEntry[] _tlb = new TlbEntry[48];
        private int _random = 47;

        // cache terjemahan alamat per halaman 4 KB
        private readonly uint[] _tcTag = new uint[128];
        private readonly uint[] _tcPa = new uint[128];
        private readonly bool[] _tcWritable = new bool[128];

        private bool _branchPending;
        private bool _inDelaySlot;

        public long InstructionCount;

        /// <summary>Jika tidak null, setiap SYSCALL dicatat (debugging).</summary>
        public System.Collections.Generic.List<string> SyscallTrace;
        /// <summary>64 nilai PC terakhir (ring buffer) untuk diagnostik.</summary>
        public readonly uint[] PcTrail = new uint[64];
        private int _trailPos;

        /// <summary>Jalankan sampai PC berada di alamat tertentu (untuk debugging). False jika batas instruksi habis.</summary>
        public bool RunUntil(uint pc, long maxInstructions)
        {
            for (long n = 0; n < maxInstructions; n++)
            {
                if (Pc == pc) return true;
                Step();
            }
            return false;
        }

        /// <summary>PC terakhir yang dieksekusi, dari yang paling lama ke yang terbaru.</summary>
        public uint[] RecentPcs()
        {
            var result = new uint[64];
            for (int k = 0; k < 64; k++) result[k] = PcTrail[(_trailPos + k) & 63];
            return result;
        }
        public R5900(Ps2Bus bus)
        {
            _bus = bus;
            for (int i = 0; i < _tlb.Length; i++) _tlb[i] = new TlbEntry();
            Reset();
        }

        public void Reset()
        {
            Array.Clear(R, 0, 32);
            Array.Clear(RH, 0, 32);
            Hi = Lo = Hi1 = Lo1 = 0;
            Sa = 0;
            Pc = 0xBFC00000;
            NextPc = Pc + 4;
            Index = EntryLo0 = EntryLo1 = Context = PageMask = Wired = BadVAddr = Count = EntryHi = Compare = 0;
            Status = 0x70400004;     // ERL | BEV, CU0..CU2 aktif
            Cause = 0;
            Epc = ErrorEpc = 0;
            Config = 0x00000440;
            PRId = 0x00002E20;
            Array.Clear(_cp0Misc, 0, 32);
            foreach (TlbEntry e in _tlb) e.Used = false;
            _random = 47;
            InvalidateTranslations();
            _branchPending = false;
            _inDelaySlot = false;
            InstructionCount = 0;
            ResetCoprocessors();
        }

        // ------------------------------------------------------------ pipeline

        public void Step()
        {
            _inDelaySlot = _branchPending;
            _branchPending = false;
            CurrentPc = Pc;
            InstructionCount++;
            PcTrail[_trailPos] = CurrentPc;
            _trailPos = (_trailPos + 1) & 63;
            Count++;
            if (Count == Compare) Cause |= 0x8000;                    // IP7: timer COP0
            if (_bus.IntcPending) Cause |= 0x400; else Cause &= ~0x400u;       // IP2: INTC
            if (_bus.DmacPending) Cause |= 0x800; else Cause &= ~0x800u;       // IP3: DMAC

            if ((Status & 0x10007) == 0x10001 && (Cause & Status & 0x8C00) != 0)
            {
                RaiseException(0, false);
                return;
            }

            if ((CurrentPc & 3) != 0)
            {
                BadVAddr = CurrentPc;
                RaiseException(4, false);
                return;
            }

            uint instr;
            if (!Rd32(CurrentPc, true, out instr)) return;
            Pc = NextPc;
            NextPc = Pc + 4;

            Execute(instr);
            R[0] = 0;
        }

        private void RaiseException(int code, bool refill)
        {
            uint offset = 0x180;
            if (code == 0) offset = 0x200;
            else if (refill && (Status & 2) == 0) offset = 0x000;

            if ((Status & 2) == 0)
            {
                if (_inDelaySlot)
                {
                    Epc = CurrentPc - 4;
                    Cause |= 0x80000000u;
                }
                else
                {
                    Epc = CurrentPc;
                    Cause &= 0x7FFFFFFFu;
                }
            }
            Cause = (Cause & ~0x7Cu) | ((uint)code << 2);
            Status |= 2;
            Pc = ((Status & 0x00400000) != 0 ? 0xBFC00200u : 0x80000000u) + offset;
            NextPc = Pc + 4;
            _branchPending = false;
        }

        private static ulong Sx(uint v)
        {
            return (ulong)(long)(int)v;
        }

        private void W(uint rd, ulong value)
        {
            if (rd != 0) R[rd] = value;
        }

        private void Branch(bool taken, int simm)
        {
            _branchPending = true;
            if (taken) NextPc = CurrentPc + 4 + (uint)(simm << 2);
        }

        private void BranchLikely(bool taken, int simm)
        {
            if (taken)
            {
                Branch(true, simm);
            }
            else
            {
                Pc = CurrentPc + 8;
                NextPc = Pc + 4;
            }
        }

        // ------------------------------------------------------------ memori + TLB

        private void InvalidateTranslations()
        {
            Array.Clear(_tcTag, 0, _tcTag.Length);
        }

        private bool Translate(uint va, bool write, bool fetch, out uint pa)
        {
            if ((va & 0xC0000000u) == 0x80000000u) { pa = va & 0x1FFFFFFF; return true; }      // kseg0 / kseg1
            if (va >= 0x70000000 && va < 0x70004000) { pa = va; return true; }                // scratchpad

            uint page = va >> 12;
            int slot = (int)(page & 127);
            if (_tcTag[slot] == page + 1 && (!write || _tcWritable[slot]))
            {
                pa = _tcPa[slot] | (va & 0xFFF);
                return true;
            }
            return TlbTranslate(va, write, fetch, out pa);
        }

        private bool TlbTranslate(uint va, bool write, bool fetch, out uint pa)
        {
            pa = 0;
            for (int i = 0; i < _tlb.Length; i++)
            {
                TlbEntry e = _tlb[i];
                if (!e.Used) continue;
                uint m = e.PageMask | 0x1FFF;
                if ((va & ~m) != (e.EntryHi & ~m & 0xFFFFE000u)) continue;
                if (!e.Global && (e.EntryHi & 0xFF) != (EntryHi & 0xFF)) continue;

                uint pageSize = (m + 1) >> 1;
                bool odd = (va & pageSize) != 0;
                uint lo = odd ? e.Lo1 : e.Lo0;
                if ((lo & 2) == 0)
                {
                    TlbFault(va, write, false);
                    return false;
                }
                if (write && (lo & 4) == 0)
                {
                    BadVAddr = va;
                    Context = (Context & 0xFF800000u) | ((va >> 9) & 0x007FFFF0u);
                    EntryHi = (EntryHi & 0xFF) | (va & 0xFFFFE000u);
                    RaiseException(1, false);
                    return false;
                }

                uint pfnBase = ((lo >> 6) & 0xFFFFF) << 12;
                pa = (pfnBase & ~(pageSize - 1)) | (va & (pageSize - 1));

                uint page = va >> 12;
                int slot = (int)(page & 127);
                _tcTag[slot] = page + 1;
                _tcPa[slot] = pa & ~0xFFFu;
                _tcWritable[slot] = (lo & 4) != 0;
                return true;
            }
            TlbFault(va, write, true);
            return false;
        }

        private void TlbFault(uint va, bool write, bool refill)
        {
            BadVAddr = va;
            Context = (Context & 0xFF800000u) | ((va >> 9) & 0x007FFFF0u);
            EntryHi = (EntryHi & 0xFF) | (va & 0xFFFFE000u);
            RaiseException(write ? 3 : 2, refill);
        }

        private bool Rd8(uint va, out uint v)
        {
            uint pa;
            if (!Translate(va, false, false, out pa)) { v = 0; return false; }
            v = _bus.Read8(pa);
            return true;
        }

        private bool Rd16(uint va, out uint v)
        {
            uint pa;
            if (!Translate(va, false, false, out pa)) { v = 0; return false; }
            v = _bus.Read16(pa);
            return true;
        }

        private bool Rd32(uint va, bool fetch, out uint v)
        {
            uint pa;
            if (!Translate(va, false, fetch, out pa)) { v = 0; return false; }
            v = _bus.Read32(pa);
            return true;
        }

        private bool Rd64(uint va, out ulong v)
        {
            uint pa;
            if (!Translate(va, false, false, out pa)) { v = 0; return false; }
            v = _bus.Read64(pa);
            return true;
        }

        private bool Rd128(uint va, out ulong lo, out ulong hi)
        {
            uint pa;
            if (!Translate(va, false, false, out pa)) { lo = hi = 0; return false; }
            _bus.Read128(pa, out lo, out hi);
            return true;
        }

        private bool Wr8(uint va, uint v)
        {
            uint pa;
            if (!Translate(va, true, false, out pa)) return false;
            _bus.Write8(pa, v);
            return true;
        }

        private bool Wr16(uint va, uint v)
        {
            uint pa;
            if (!Translate(va, true, false, out pa)) return false;
            _bus.Write16(pa, v);
            return true;
        }

        private bool Wr32(uint va, uint v)
        {
            uint pa;
            if (!Translate(va, true, false, out pa)) return false;
            _bus.Write32(pa, v);
            return true;
        }

        private bool Wr64(uint va, ulong v)
        {
            uint pa;
            if (!Translate(va, true, false, out pa)) return false;
            _bus.Write64(pa, v);
            return true;
        }

        private bool Wr128(uint va, ulong lo, ulong hi)
        {
            uint pa;
            if (!Translate(va, true, false, out pa)) return false;
            _bus.Write128(pa, lo, hi);
            return true;
        }

        private void AddressError(uint va, bool store)
        {
            BadVAddr = va;
            RaiseException(store ? 5 : 4, false);
        }

        // ------------------------------------------------------------ COP0

        private uint ReadCop0(uint r)
        {
            switch (r)
            {
                case 0: return Index;
                case 1:
                    _random--;
                    if (_random < (int)Wired) _random = 47;
                    return (uint)_random;
                case 2: return EntryLo0;
                case 3: return EntryLo1;
                case 4: return Context;
                case 5: return PageMask;
                case 6: return Wired;
                case 8: return BadVAddr;
                case 9: return Count;
                case 10: return EntryHi;
                case 11: return Compare;
                case 12: return Status;
                case 13: return Cause;
                case 14: return Epc;
                case 15: return PRId;
                case 16: return Config;
                case 30: return ErrorEpc;
                default: return _cp0Misc[r];
            }
        }

        private void WriteCop0(uint r, uint v)
        {
            switch (r)
            {
                case 0: Index = v & 0x3F; break;
                case 2: EntryLo0 = v & 0x03FFFFFF; break;
                case 3: EntryLo1 = v & 0x03FFFFFF; break;
                case 4: Context = v; break;
                case 5: PageMask = v & 0x01FFE000; break;
                case 6: Wired = v & 0x3F; _random = 47; break;
                case 9: Count = v; break;
                case 10:
                    EntryHi = v & 0xFFFFE0FF;
                    InvalidateTranslations();
                    break;
                case 11: Compare = v; Cause &= ~0x8000u; break;
                case 12: Status = v; break;
                case 13: Cause = (Cause & ~0x300u) | (v & 0x300); break;
                case 14: Epc = v; break;
                case 16: Config = v; break;
                case 30: ErrorEpc = v; break;
                default: _cp0Misc[r] = v; break;
            }
        }

        private void TlbWrite(int index)
        {
            TlbEntry e = _tlb[index % 48];
            e.Used = true;
            e.PageMask = PageMask;
            e.EntryHi = EntryHi;
            e.Lo0 = EntryLo0;
            e.Lo1 = EntryLo1;
            e.Global = (EntryLo0 & EntryLo1 & 1) != 0;
            InvalidateTranslations();
        }

        private void ExecCop0(uint i, uint rs, uint rt, uint rd)
        {
            switch (rs)
            {
                case 0x00: W(rt, Sx(ReadCop0(rd))); return;                     // MFC0
                case 0x04: WriteCop0(rd, (uint)R[rt]); return;                  // MTC0
                case 0x08:                                                       // BC0F/BC0T/BC0FL/BC0TL (kondisi selalu benar)
                    {
                        int simm = (short)i;
                        switch (rt)
                        {
                            case 0: Branch(false, simm); break;
                            case 1: Branch(true, simm); break;
                            case 2: BranchLikely(false, simm); break;
                            case 3: BranchLikely(true, simm); break;
                        }
                    }
                    return;
            }

            if ((rs & 0x10) == 0) { Log.Once("EE COP0 rs tak dikenal " + rs.ToString("X2") + " di PC=" + CurrentPc.ToString("X8")); return; }

            switch (i & 0x3F)
            {
                case 0x01: // TLBR
                    {
                        TlbEntry e = _tlb[(int)(Index % 48)];
                        PageMask = e.PageMask;
                        EntryHi = e.EntryHi & ~0x1FFFu;
                        EntryLo0 = (e.Lo0 & ~1u) | (e.Global ? 1u : 0u);
                        EntryLo1 = (e.Lo1 & ~1u) | (e.Global ? 1u : 0u);
                    }
                    break;
                case 0x02: TlbWrite((int)Index); break;                          // TLBWI
                case 0x06:                                                       // TLBWR
                    _random--;
                    if (_random < (int)Wired) _random = 47;
                    TlbWrite(_random);
                    break;
                case 0x08: // TLBP
                    {
                        Index = 0x80000000u;
                        for (int k = 0; k < 48; k++)
                        {
                            TlbEntry e = _tlb[k];
                            if (!e.Used) continue;
                            uint m = e.PageMask | 0x1FFF;
                            if ((EntryHi & ~m & 0xFFFFE000u) != (e.EntryHi & ~m & 0xFFFFE000u)) continue;
                            if (!e.Global && (e.EntryHi & 0xFF) != (EntryHi & 0xFF)) continue;
                            Index = (uint)k;
                            break;
                        }
                    }
                    break;
                case 0x18: // ERET
                    if ((Status & 4) != 0) { Pc = ErrorEpc; Status &= ~4u; }
                    else { Pc = Epc; Status &= ~2u; }
                    NextPc = Pc + 4;
                    _branchPending = false;
                    break;
                case 0x38: Status |= 0x10000; break;                             // EI
                case 0x39: Status &= ~0x10000u; break;                           // DI
                default:
                    Log.Once("EE COP0 fungsi tak dikenal " + (i & 0x3F).ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    break;
            }
        }

        // ------------------------------------------------------------ decode / execute

        private void Execute(uint i)
        {
            uint op = i >> 26;
            uint rs = (i >> 21) & 31;
            uint rt = (i >> 16) & 31;
            uint rd = (i >> 11) & 31;
            int simm = (short)i;
            uint uimm = i & 0xFFFF;
            ulong ssimm = (ulong)(long)simm;

            switch (op)
            {
                case 0x00: ExecSpecial(i, rs, rt, rd); break;
                case 0x01: ExecRegimm(i, rs, rt, simm); break;

                case 0x02: // J
                    _branchPending = true;
                    NextPc = ((CurrentPc + 4) & 0xF0000000u) | ((i & 0x03FFFFFFu) << 2);
                    break;

                case 0x03: // JAL
                    W(31, Sx(CurrentPc + 8));
                    _branchPending = true;
                    NextPc = ((CurrentPc + 4) & 0xF0000000u) | ((i & 0x03FFFFFFu) << 2);
                    break;

                case 0x04: Branch(R[rs] == R[rt], simm); break;
                case 0x05: Branch(R[rs] != R[rt], simm); break;
                case 0x06: Branch((long)R[rs] <= 0, simm); break;
                case 0x07: Branch((long)R[rs] > 0, simm); break;

                case 0x08: // ADDI
                    {
                        int a = (int)R[rs];
                        int r = unchecked(a + simm);
                        if (((a ^ r) & (simm ^ r)) < 0) { RaiseException(12, false); return; }
                        W(rt, Sx((uint)r));
                    }
                    break;

                case 0x09: W(rt, Sx((uint)R[rs] + (uint)simm)); break;                       // ADDIU
                case 0x0A: W(rt, (long)R[rs] < simm ? 1UL : 0UL); break;                    // SLTI
                case 0x0B: W(rt, R[rs] < ssimm ? 1UL : 0UL); break;                         // SLTIU
                case 0x0C: W(rt, R[rs] & uimm); break;                                      // ANDI
                case 0x0D: W(rt, R[rs] | uimm); break;                                      // ORI
                case 0x0E: W(rt, R[rs] ^ uimm); break;                                      // XORI
                case 0x0F: W(rt, Sx(uimm << 16)); break;                                    // LUI

                case 0x10: ExecCop0(i, rs, rt, rd); break;
                case 0x11: ExecCop1(i, rs, rt, rd); break;
                case 0x12: ExecCop2(i, rs, rt, rd); break;

                case 0x14: BranchLikely(R[rs] == R[rt], simm); break;                       // BEQL
                case 0x15: BranchLikely(R[rs] != R[rt], simm); break;                       // BNEL
                case 0x16: BranchLikely((long)R[rs] <= 0, simm); break;                     // BLEZL
                case 0x17: BranchLikely((long)R[rs] > 0, simm); break;                      // BGTZL

                case 0x18: // DADDI
                    {
                        long a = (long)R[rs];
                        long r = unchecked(a + (long)ssimm);
                        if (((a ^ r) & ((long)ssimm ^ r)) < 0) { RaiseException(12, false); return; }
                        W(rt, (ulong)r);
                    }
                    break;

                case 0x19: W(rt, R[rs] + ssimm); break;                                     // DADDIU

                case 0x1A: // LDL
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        ulong aligned;
                        if (!Rd64(a & ~7u, out aligned)) return;
                        int k = (int)(a & 7);
                        int sh = 8 * (7 - k);
                        ulong keep = sh == 0 ? 0UL : ((1UL << sh) - 1);
                        W(rt, (aligned << sh) | (R[rt] & keep));
                    }
                    break;

                case 0x1B: // LDR
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        ulong aligned;
                        if (!Rd64(a & ~7u, out aligned)) return;
                        int k = (int)(a & 7);
                        if (k == 0) W(rt, aligned);
                        else W(rt, (aligned >> (8 * k)) | (R[rt] & ~(~0UL >> (8 * k))));
                    }
                    break;

                case 0x1C: ExecMmi(i, rs, rt, rd); break;

                case 0x1E: // LQ
                    {
                        uint a = ((uint)R[rs] + (uint)simm) & ~15u;
                        ulong lo, hi;
                        if (!Rd128(a, out lo, out hi)) return;
                        if (rt != 0) { R[rt] = lo; RH[rt] = hi; }
                    }
                    break;

                case 0x1F: // SQ
                    {
                        uint a = ((uint)R[rs] + (uint)simm) & ~15u;
                        Wr128(a, R[rt], RH[rt]);
                    }
                    break;

                // ---------------------------------------------------------- load
                case 0x20: // LB
                    {
                        uint v;
                        if (!Rd8((uint)R[rs] + (uint)simm, out v)) return;
                        W(rt, (ulong)(long)(sbyte)(byte)v);
                    }
                    break;

                case 0x21: // LH
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 1) != 0) { AddressError(a, false); return; }
                        uint v;
                        if (!Rd16(a, out v)) return;
                        W(rt, (ulong)(long)(short)(ushort)v);
                    }
                    break;

                case 0x22: // LWL
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        uint aligned;
                        if (!Rd32(a & ~3u, false, out aligned)) return;
                        uint cur = (uint)R[rt];
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = (cur & 0x00FFFFFFu) | (aligned << 24); break;
                            case 1: v = (cur & 0x0000FFFFu) | (aligned << 16); break;
                            case 2: v = (cur & 0x000000FFu) | (aligned << 8); break;
                            default: v = aligned; break;
                        }
                        W(rt, Sx(v));
                    }
                    break;

                case 0x23: // LW
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 3) != 0) { AddressError(a, false); return; }
                        uint v;
                        if (!Rd32(a, false, out v)) return;
                        W(rt, Sx(v));
                    }
                    break;

                case 0x24: // LBU
                    {
                        uint v;
                        if (!Rd8((uint)R[rs] + (uint)simm, out v)) return;
                        W(rt, v);
                    }
                    break;

                case 0x25: // LHU
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 1) != 0) { AddressError(a, false); return; }
                        uint v;
                        if (!Rd16(a, out v)) return;
                        W(rt, v);
                    }
                    break;

                case 0x26: // LWR
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        uint aligned;
                        if (!Rd32(a & ~3u, false, out aligned)) return;
                        uint cur = (uint)R[rt];
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = aligned; break;
                            case 1: v = (cur & 0xFF000000u) | (aligned >> 8); break;
                            case 2: v = (cur & 0xFFFF0000u) | (aligned >> 16); break;
                            default: v = (cur & 0xFFFFFF00u) | (aligned >> 24); break;
                        }
                        W(rt, (a & 3) == 0 ? Sx(v) : (R[rt] & 0xFFFFFFFF00000000UL) | v);
                    }
                    break;

                case 0x27: // LWU
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 3) != 0) { AddressError(a, false); return; }
                        uint v;
                        if (!Rd32(a, false, out v)) return;
                        W(rt, v);
                    }
                    break;

                case 0x37: // LD
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 7) != 0) { AddressError(a, false); return; }
                        ulong v;
                        if (!Rd64(a, out v)) return;
                        W(rt, v);
                    }
                    break;

                // ---------------------------------------------------------- store
                case 0x28: Wr8((uint)R[rs] + (uint)simm, (uint)R[rt]); break;               // SB

                case 0x29: // SH
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 1) != 0) { AddressError(a, true); return; }
                        Wr16(a, (uint)R[rt]);
                    }
                    break;

                case 0x2A: // SWL
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        uint mem;
                        if (!Rd32(a & ~3u, false, out mem)) return;
                        uint r = (uint)R[rt];
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = (mem & 0xFFFFFF00u) | (r >> 24); break;
                            case 1: v = (mem & 0xFFFF0000u) | (r >> 16); break;
                            case 2: v = (mem & 0xFF000000u) | (r >> 8); break;
                            default: v = r; break;
                        }
                        Wr32(a & ~3u, v);
                    }
                    break;

                case 0x2B: // SW
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 3) != 0) { AddressError(a, true); return; }
                        Wr32(a, (uint)R[rt]);
                    }
                    break;

                case 0x2C: // SDL
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        ulong mem;
                        if (!Rd64(a & ~7u, out mem)) return;
                        int k = (int)(a & 7);
                        int sh = 8 * (7 - k);
                        ulong mask = ~0UL >> sh;
                        Wr64(a & ~7u, (mem & ~mask) | (R[rt] >> sh));
                    }
                    break;

                case 0x2D: // SDR
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        ulong mem;
                        if (!Rd64(a & ~7u, out mem)) return;
                        int k = (int)(a & 7);
                        if (k == 0) Wr64(a & ~7u, R[rt]);
                        else Wr64(a & ~7u, (mem & ((1UL << (8 * k)) - 1)) | (R[rt] << (8 * k)));
                    }
                    break;

                case 0x2E: // SWR
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        uint mem;
                        if (!Rd32(a & ~3u, false, out mem)) return;
                        uint r = (uint)R[rt];
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = r; break;
                            case 1: v = (mem & 0x000000FFu) | (r << 8); break;
                            case 2: v = (mem & 0x0000FFFFu) | (r << 16); break;
                            default: v = (mem & 0x00FFFFFFu) | (r << 24); break;
                        }
                        Wr32(a & ~3u, v);
                    }
                    break;

                case 0x2F: break;                                                            // CACHE
                case 0x33: break;                                                            // PREF

                case 0x31: // LWC1
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 3) != 0) { AddressError(a, false); return; }
                        uint v;
                        if (!Rd32(a, false, out v)) return;
                        Fpr[rt] = v;
                    }
                    break;

                case 0x39: // SWC1
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 3) != 0) { AddressError(a, true); return; }
                        Wr32(a, Fpr[rt]);
                    }
                    break;

                case 0x36: // LQC2
                    {
                        uint a = ((uint)R[rs] + (uint)simm) & ~15u;
                        ulong lo, hi;
                        if (!Rd128(a, out lo, out hi)) return;
                        Vf[rt * 2] = lo;
                        Vf[rt * 2 + 1] = hi;
                    }
                    break;

                case 0x3E: // SQC2
                    {
                        uint a = ((uint)R[rs] + (uint)simm) & ~15u;
                        Wr128(a, Vf[rt * 2], Vf[rt * 2 + 1]);
                    }
                    break;

                case 0x3F: // SD
                    {
                        uint a = (uint)R[rs] + (uint)simm;
                        if ((a & 7) != 0) { AddressError(a, true); return; }
                        Wr64(a, R[rt]);
                    }
                    break;

                default:
                    Log.Once("EE opcode tak dikenal " + op.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    RaiseException(10, false);
                    break;
            }
        }

        private void ExecRegimm(uint i, uint rs, uint rt, int simm)
        {
            long a = (long)R[rs];
            ulong ssimm = (ulong)(long)simm;
            switch (rt)
            {
                case 0x00: Branch(a < 0, simm); break;                                       // BLTZ
                case 0x01: Branch(a >= 0, simm); break;                                      // BGEZ
                case 0x02: BranchLikely(a < 0, simm); break;                                 // BLTZL
                case 0x03: BranchLikely(a >= 0, simm); break;                                // BGEZL
                case 0x08: if (a >= (long)ssimm) RaiseException(13, false); break;          // TGEI
                case 0x09: if (R[rs] >= ssimm) RaiseException(13, false); break;            // TGEIU
                case 0x0A: if (a < (long)ssimm) RaiseException(13, false); break;           // TLTI
                case 0x0B: if (R[rs] < ssimm) RaiseException(13, false); break;             // TLTIU
                case 0x0C: if (a == (long)ssimm) RaiseException(13, false); break;          // TEQI
                case 0x0E: if (a != (long)ssimm) RaiseException(13, false); break;          // TNEI
                case 0x10: W(31, Sx(CurrentPc + 8)); Branch(a < 0, simm); break;            // BLTZAL
                case 0x11: W(31, Sx(CurrentPc + 8)); Branch(a >= 0, simm); break;           // BGEZAL
                case 0x12: W(31, Sx(CurrentPc + 8)); BranchLikely(a < 0, simm); break;      // BLTZALL
                case 0x13: W(31, Sx(CurrentPc + 8)); BranchLikely(a >= 0, simm); break;     // BGEZALL
                case 0x18: Sa = (uint)((((uint)R[rs] & 0xF) ^ ((uint)simm & 0xF)) * 8); break;   // MTSAB
                case 0x19: Sa = (uint)((((uint)R[rs] & 0x7) ^ ((uint)simm & 0x7)) * 16); break;  // MTSAH
                default:
                    Log.Once("EE REGIMM tak dikenal " + rt.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    break;
            }
        }

        private void DivSigned(uint rs, uint rt, bool upper)
        {
            int n = (int)R[rs];
            int d = (int)R[rt];
            ulong lo, hi;
            if (d == 0)
            {
                lo = Sx(n >= 0 ? 0xFFFFFFFFu : 1u);
                hi = Sx((uint)n);
            }
            else if (n == int.MinValue && d == -1)
            {
                lo = Sx(0x80000000u);
                hi = 0;
            }
            else
            {
                lo = Sx((uint)(n / d));
                hi = Sx((uint)(n % d));
            }
            if (upper) { Lo1 = lo; Hi1 = hi; } else { Lo = lo; Hi = hi; }
        }

        private void DivUnsigned(uint rs, uint rt, bool upper)
        {
            uint n = (uint)R[rs];
            uint d = (uint)R[rt];
            ulong lo, hi;
            if (d == 0)
            {
                lo = Sx(0xFFFFFFFFu);
                hi = Sx(n);
            }
            else
            {
                lo = Sx(n / d);
                hi = Sx(n % d);
            }
            if (upper) { Lo1 = lo; Hi1 = hi; } else { Lo = lo; Hi = hi; }
        }

        private void ExecSpecial(uint i, uint rs, uint rt, uint rd)
        {
            int sh = (int)((i >> 6) & 31);

            switch (i & 0x3F)
            {
                case 0x00: W(rd, Sx((uint)R[rt] << sh)); break;                              // SLL
                case 0x02: W(rd, Sx((uint)R[rt] >> sh)); break;                              // SRL
                case 0x03: W(rd, (ulong)(long)((int)R[rt] >> sh)); break;                    // SRA
                case 0x04: W(rd, Sx((uint)R[rt] << (int)(R[rs] & 31))); break;              // SLLV
                case 0x06: W(rd, Sx((uint)R[rt] >> (int)(R[rs] & 31))); break;              // SRLV
                case 0x07: W(rd, (ulong)(long)((int)R[rt] >> (int)(R[rs] & 31))); break;    // SRAV

                case 0x08: // JR
                    _branchPending = true;
                    NextPc = (uint)R[rs];
                    break;

                case 0x09: // JALR
                    {
                        uint target = (uint)R[rs];
                        W(rd, Sx(CurrentPc + 8));
                        _branchPending = true;
                        NextPc = target;
                    }
                    break;

                case 0x0A: if (R[rt] == 0) W(rd, R[rs]); break;                              // MOVZ
                case 0x0B: if (R[rt] != 0) W(rd, R[rs]); break;                              // MOVN
                case 0x0C: // SYSCALL
                    if (SyscallTrace != null)
                        SyscallTrace.Add(CurrentPc.ToString("X8") + " sc=" + ((int)R[3]).ToString() + " a0=" + ((uint)R[4]).ToString("X8") + " a1=" + ((uint)R[5]).ToString("X8") + " a2=" + ((uint)R[6]).ToString("X8") + " ra=" + ((uint)R[31]).ToString("X8"));
                    RaiseException(8, false);
                    break;
                case 0x0D: RaiseException(9, false); break;                                  // BREAK
                case 0x0F: break;                                                            // SYNC

                case 0x10: W(rd, Hi); break;                                                 // MFHI
                case 0x11: Hi = R[rs]; break;                                                // MTHI
                case 0x12: W(rd, Lo); break;                                                 // MFLO
                case 0x13: Lo = R[rs]; break;                                                // MTLO

                case 0x14: W(rd, R[rt] << (int)(R[rs] & 63)); break;                         // DSLLV
                case 0x16: W(rd, R[rt] >> (int)(R[rs] & 63)); break;                         // DSRLV
                case 0x17: W(rd, (ulong)((long)R[rt] >> (int)(R[rs] & 63))); break;          // DSRAV

                case 0x18: // MULT (3 operand di EE)
                    {
                        long r = (long)(int)R[rs] * (long)(int)R[rt];
                        Lo = Sx((uint)r);
                        Hi = Sx((uint)(r >> 32));
                        W(rd, Lo);
                    }
                    break;

                case 0x19: // MULTU
                    {
                        ulong r = (ulong)(uint)R[rs] * (ulong)(uint)R[rt];
                        Lo = Sx((uint)r);
                        Hi = Sx((uint)(r >> 32));
                        W(rd, Lo);
                    }
                    break;

                case 0x1A: DivSigned(rs, rt, false); break;                                  // DIV
                case 0x1B: DivUnsigned(rs, rt, false); break;                                // DIVU

                case 0x20: // ADD
                    {
                        int a = (int)R[rs];
                        int b = (int)R[rt];
                        int r = unchecked(a + b);
                        if (((a ^ r) & (b ^ r)) < 0) { RaiseException(12, false); return; }
                        W(rd, Sx((uint)r));
                    }
                    break;

                case 0x21: W(rd, Sx((uint)R[rs] + (uint)R[rt])); break;                      // ADDU

                case 0x22: // SUB
                    {
                        int a = (int)R[rs];
                        int b = (int)R[rt];
                        int r = unchecked(a - b);
                        if (((a ^ b) & (a ^ r)) < 0) { RaiseException(12, false); return; }
                        W(rd, Sx((uint)r));
                    }
                    break;

                case 0x23: W(rd, Sx((uint)R[rs] - (uint)R[rt])); break;                      // SUBU
                case 0x24: W(rd, R[rs] & R[rt]); break;                                      // AND
                case 0x25: W(rd, R[rs] | R[rt]); break;                                      // OR
                case 0x26: W(rd, R[rs] ^ R[rt]); break;                                      // XOR
                case 0x27: W(rd, ~(R[rs] | R[rt])); break;                                   // NOR
                case 0x28: W(rd, Sa); break;                                                 // MFSA
                case 0x29: Sa = (uint)R[rs]; break;                                          // MTSA
                case 0x2A: W(rd, (long)R[rs] < (long)R[rt] ? 1UL : 0UL); break;              // SLT
                case 0x2B: W(rd, R[rs] < R[rt] ? 1UL : 0UL); break;                          // SLTU

                case 0x2C: // DADD
                    {
                        long a = (long)R[rs];
                        long b = (long)R[rt];
                        long r = unchecked(a + b);
                        if (((a ^ r) & (b ^ r)) < 0) { RaiseException(12, false); return; }
                        W(rd, (ulong)r);
                    }
                    break;

                case 0x2D: W(rd, R[rs] + R[rt]); break;                                      // DADDU

                case 0x2E: // DSUB
                    {
                        long a = (long)R[rs];
                        long b = (long)R[rt];
                        long r = unchecked(a - b);
                        if (((a ^ b) & (a ^ r)) < 0) { RaiseException(12, false); return; }
                        W(rd, (ulong)r);
                    }
                    break;

                case 0x2F: W(rd, R[rs] - R[rt]); break;                                      // DSUBU

                case 0x30: if ((long)R[rs] >= (long)R[rt]) RaiseException(13, false); break; // TGE
                case 0x31: if (R[rs] >= R[rt]) RaiseException(13, false); break;             // TGEU
                case 0x32: if ((long)R[rs] < (long)R[rt]) RaiseException(13, false); break;  // TLT
                case 0x33: if (R[rs] < R[rt]) RaiseException(13, false); break;              // TLTU
                case 0x34: if (R[rs] == R[rt]) RaiseException(13, false); break;             // TEQ
                case 0x36: if (R[rs] != R[rt]) RaiseException(13, false); break;             // TNE

                case 0x38: W(rd, R[rt] << sh); break;                                        // DSLL
                case 0x3A: W(rd, R[rt] >> sh); break;                                        // DSRL
                case 0x3B: W(rd, (ulong)((long)R[rt] >> sh)); break;                         // DSRA
                case 0x3C: W(rd, R[rt] << (sh + 32)); break;                                 // DSLL32
                case 0x3E: W(rd, R[rt] >> (sh + 32)); break;                                 // DSRL32
                case 0x3F: W(rd, (ulong)((long)R[rt] >> (sh + 32))); break;                  // DSRA32

                default:
                    Log.Once("EE SPECIAL tak dikenal " + (i & 0x3F).ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    RaiseException(10, false);
                    break;
            }
        }
    }
}
