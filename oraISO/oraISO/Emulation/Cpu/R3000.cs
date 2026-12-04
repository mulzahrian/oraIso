using oraISO.Infrastructure;

namespace oraISO.Emulation.Cpu
{
    /// <summary>
    /// Interpreter MIPS R3000A. Mendukung branch delay slot, load delay slot,
    /// exception/interrupt COP0, isolate cache, dan COP2 (GTE).
    /// </summary>
    public sealed class R3000
    {
        private readonly ICpuBus _bus;
        private readonly Gte _gte;

        /// <summary>Nilai COP0 PRId: 2 untuk PS1, 0x1F untuk IOP PS2.</summary>
        public uint PRId = 2;

        public readonly uint[] R = new uint[32];
        public uint Hi;
        public uint Lo;
        public uint Pc;
        public uint NextPc;
        public uint CurrentPc;

        // COP0
        public uint Sr;
        public uint Cause;
        public uint Epc;
        public uint BadVAddr;

        private bool _branchPending;
        private bool _inDelaySlot;

        // load delay: _pend* = load dari instruksi sebelumnya, _curLd* = yang diselesaikan di akhir instruksi ini
        private uint _pendReg;
        private uint _pendVal;
        private uint _curLdReg;
        private uint _curLdVal;

        public R3000(ICpuBus bus, Gte gte)
        {
            _bus = bus;
            _gte = gte;
            Reset();
        }

        public void Reset()
        {
            for (int i = 0; i < 32; i++) R[i] = 0;
            Hi = Lo = 0;
            Pc = 0xBFC00000;
            NextPc = Pc + 4;
            Sr = 0x00400000;   // BEV = 1
            Cause = 0;
            Epc = 0;
            BadVAddr = 0;
            _branchPending = false;
            _inDelaySlot = false;
            _pendReg = _curLdReg = 0;
        }

        /// <summary>Lompat paksa (dipakai saat side-load executable).</summary>
        public void JumpTo(uint pc)
        {
            Pc = pc;
            NextPc = pc + 4;
            _branchPending = false;
            _pendReg = 0;
        }

        // ------------------------------------------------------------ pipeline

        public void Step()
        {
            _inDelaySlot = _branchPending;
            _branchPending = false;
            CurrentPc = Pc;

            if (_bus.IrqPending) Cause |= 0x400; else Cause &= ~0x400u;
            if ((Sr & 1) != 0 && (Cause & Sr & 0xFF00) != 0)
            {
                // load dari instruksi sebelumnya selesai dulu sebelum masuk handler
                if (_pendReg != 0) { R[_pendReg] = _pendVal; R[0] = 0; }
                _pendReg = 0;
                Exception(0, 0);
                return;
            }

            if ((CurrentPc & 3) != 0)
            {
                BadVAddr = CurrentPc;
                Exception(4, 0);
                return;
            }

            uint instr = _bus.Read32(CurrentPc);
            Pc = NextPc;
            NextPc = Pc + 4;

            _curLdReg = _pendReg;
            _curLdVal = _pendVal;
            _pendReg = 0;

            Execute(instr);

            if (_curLdReg != 0) R[_curLdReg] = _curLdVal;
            R[0] = 0;
        }

        private void Exception(uint code, uint cop)
        {
            uint handler = (Sr & 0x00400000) != 0 ? 0xBFC00180u : 0x80000080u;
            Sr = (Sr & ~0x3Fu) | ((Sr << 2) & 0x3Fu);
            Cause = (Cause & ~0x7Cu & ~0x30000000u) | (code << 2) | (cop << 28);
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
            Pc = handler;
            NextPc = handler + 4;
            _branchPending = false;
        }

        // ------------------------------------------------------------ helpers

        private void W(uint rd, uint value)
        {
            if (rd == _curLdReg) _curLdReg = 0;
            R[rd] = value;
        }

        private void Load(uint rt, uint value)
        {
            if (rt == _curLdReg) _curLdReg = 0;
            _pendReg = rt;
            _pendVal = value;
        }

        private void Branch(bool taken, int simm)
        {
            _branchPending = true;
            if (taken) NextPc = CurrentPc + 4 + (uint)(simm << 2);
        }

        private uint ReadCop0(uint r)
        {
            switch (r)
            {
                case 8: return BadVAddr;
                case 12: return Sr;
                case 13: return Cause;
                case 14: return Epc;
                case 15: return PRId;
                default: return 0;
            }
        }

        private void WriteCop0(uint r, uint v)
        {
            switch (r)
            {
                case 12: Sr = v; break;
                case 13: Cause = (Cause & ~0x300u) | (v & 0x300); break;
                case 14: Epc = v; break;
            }
        }

        // ------------------------------------------------------------ decode/execute

        private void Execute(uint i)
        {
            uint op = i >> 26;
            uint rs = (i >> 21) & 31;
            uint rt = (i >> 16) & 31;
            uint rd = (i >> 11) & 31;
            int simm = (short)i;
            uint uimm = i & 0xFFFF;

            switch (op)
            {
                case 0x00:
                    ExecSpecial(i, rs, rt, rd);
                    break;

                case 0x01: // BLTZ BGEZ BLTZAL BGEZAL
                    {
                        bool ge = (rt & 1) != 0;
                        bool link = (rt & 0x1E) == 0x10;
                        bool taken = ge ? ((int)R[rs] >= 0) : ((int)R[rs] < 0);
                        if (link) W(31, CurrentPc + 8);
                        Branch(taken, simm);
                    }
                    break;

                case 0x02: // J
                    _branchPending = true;
                    NextPc = ((CurrentPc + 4) & 0xF0000000u) | ((i & 0x03FFFFFFu) << 2);
                    break;

                case 0x03: // JAL
                    W(31, CurrentPc + 8);
                    _branchPending = true;
                    NextPc = ((CurrentPc + 4) & 0xF0000000u) | ((i & 0x03FFFFFFu) << 2);
                    break;

                case 0x04: Branch(R[rs] == R[rt], simm); break;
                case 0x05: Branch(R[rs] != R[rt], simm); break;
                case 0x06: Branch((int)R[rs] <= 0, simm); break;
                case 0x07: Branch((int)R[rs] > 0, simm); break;

                case 0x08: // ADDI
                    {
                        int a = (int)R[rs];
                        int r = unchecked(a + simm);
                        if (((a ^ r) & (simm ^ r)) < 0) { Exception(12, 0); return; }
                        W(rt, (uint)r);
                    }
                    break;

                case 0x09: W(rt, R[rs] + (uint)simm); break;                              // ADDIU
                case 0x0A: W(rt, (int)R[rs] < simm ? 1u : 0u); break;                     // SLTI
                case 0x0B: W(rt, R[rs] < (uint)simm ? 1u : 0u); break;                    // SLTIU
                case 0x0C: W(rt, R[rs] & uimm); break;                                    // ANDI
                case 0x0D: W(rt, R[rs] | uimm); break;                                    // ORI
                case 0x0E: W(rt, R[rs] ^ uimm); break;                                    // XORI
                case 0x0F: W(rt, uimm << 16); break;                                      // LUI

                case 0x10: // COP0
                    switch (rs)
                    {
                        case 0x00: Load(rt, ReadCop0(rd)); break;                         // MFC0
                        case 0x04: WriteCop0(rd, R[rt]); break;                           // MTC0
                        case 0x10:                                                        // RFE
                            if ((i & 0x3F) == 0x10) Sr = (Sr & ~0xFu) | ((Sr >> 2) & 0xFu);
                            break;
                    }
                    break;

                case 0x11: Exception(11, 1); break;   // COP1 tidak ada
                case 0x13: Exception(11, 3); break;   // COP3 tidak ada

                case 0x12: // COP2 (GTE)
                    if ((Sr & 0x40000000) == 0) { Exception(11, 2); return; }
                    if ((rs & 0x10) != 0) _gte.Execute(i & 0x01FFFFFF);
                    else
                    {
                        switch (rs)
                        {
                            case 0x00: Load(rt, _gte.ReadData(rd)); break;                // MFC2
                            case 0x02: Load(rt, _gte.ReadControl(rd)); break;             // CFC2
                            case 0x04: _gte.WriteData(rd, R[rt]); break;                  // MTC2
                            case 0x06: _gte.WriteControl(rd, R[rt]); break;               // CTC2
                        }
                    }
                    break;

                // ---------------------------------------------------------- loads
                case 0x20: // LB
                    {
                        uint a = R[rs] + (uint)simm;
                        Load(rt, (uint)(int)(sbyte)(byte)_bus.Read8(a));
                    }
                    break;

                case 0x21: // LH
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 1) != 0) { BadVAddr = a; Exception(4, 0); return; }
                        Load(rt, (uint)(int)(short)(ushort)_bus.Read16(a));
                    }
                    break;

                case 0x22: // LWL
                    {
                        uint a = R[rs] + (uint)simm;
                        uint aligned = _bus.Read32(a & ~3u);
                        uint cur = rt == _curLdReg ? _curLdVal : R[rt];
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = (cur & 0x00FFFFFFu) | (aligned << 24); break;
                            case 1: v = (cur & 0x0000FFFFu) | (aligned << 16); break;
                            case 2: v = (cur & 0x000000FFu) | (aligned << 8); break;
                            default: v = aligned; break;
                        }
                        Load(rt, v);
                    }
                    break;

                case 0x23: // LW
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 3) != 0) { BadVAddr = a; Exception(4, 0); return; }
                        Load(rt, _bus.Read32(a));
                    }
                    break;

                case 0x24: // LBU
                    Load(rt, _bus.Read8(R[rs] + (uint)simm));
                    break;

                case 0x25: // LHU
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 1) != 0) { BadVAddr = a; Exception(4, 0); return; }
                        Load(rt, _bus.Read16(a));
                    }
                    break;

                case 0x26: // LWR
                    {
                        uint a = R[rs] + (uint)simm;
                        uint aligned = _bus.Read32(a & ~3u);
                        uint cur = rt == _curLdReg ? _curLdVal : R[rt];
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = aligned; break;
                            case 1: v = (cur & 0xFF000000u) | (aligned >> 8); break;
                            case 2: v = (cur & 0xFFFF0000u) | (aligned >> 16); break;
                            default: v = (cur & 0xFFFFFF00u) | (aligned >> 24); break;
                        }
                        Load(rt, v);
                    }
                    break;

                // ---------------------------------------------------------- stores
                case 0x28: // SB
                    if ((Sr & 0x10000) == 0) _bus.Write8(R[rs] + (uint)simm, R[rt]);
                    break;

                case 0x29: // SH
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 1) != 0) { BadVAddr = a; Exception(5, 0); return; }
                        if ((Sr & 0x10000) == 0) _bus.Write16(a, R[rt]);
                    }
                    break;

                case 0x2A: // SWL
                    if ((Sr & 0x10000) == 0)
                    {
                        uint a = R[rs] + (uint)simm;
                        uint mem = _bus.Read32(a & ~3u);
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = (mem & 0xFFFFFF00u) | (R[rt] >> 24); break;
                            case 1: v = (mem & 0xFFFF0000u) | (R[rt] >> 16); break;
                            case 2: v = (mem & 0xFF000000u) | (R[rt] >> 8); break;
                            default: v = R[rt]; break;
                        }
                        _bus.Write32(a & ~3u, v);
                    }
                    break;

                case 0x2B: // SW
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 3) != 0) { BadVAddr = a; Exception(5, 0); return; }
                        if ((Sr & 0x10000) == 0) _bus.Write32(a, R[rt]);
                    }
                    break;

                case 0x2E: // SWR
                    if ((Sr & 0x10000) == 0)
                    {
                        uint a = R[rs] + (uint)simm;
                        uint mem = _bus.Read32(a & ~3u);
                        uint v;
                        switch (a & 3)
                        {
                            case 0: v = R[rt]; break;
                            case 1: v = (mem & 0x000000FFu) | (R[rt] << 8); break;
                            case 2: v = (mem & 0x0000FFFFu) | (R[rt] << 16); break;
                            default: v = (mem & 0x00FFFFFFu) | (R[rt] << 24); break;
                        }
                        _bus.Write32(a & ~3u, v);
                    }
                    break;

                case 0x32: // LWC2
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 3) != 0) { BadVAddr = a; Exception(4, 0); return; }
                        _gte.WriteData(rt, _bus.Read32(a));
                    }
                    break;

                case 0x3A: // SWC2
                    {
                        uint a = R[rs] + (uint)simm;
                        if ((a & 3) != 0) { BadVAddr = a; Exception(5, 0); return; }
                        if ((Sr & 0x10000) == 0) _bus.Write32(a, _gte.ReadData(rt));
                    }
                    break;

                default:
                    Log.Once("Opcode tak dikenal " + op.ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    Exception(10, 0);
                    break;
            }
        }

        private void ExecSpecial(uint i, uint rs, uint rt, uint rd)
        {
            int sh = (int)((i >> 6) & 31);

            switch (i & 0x3F)
            {
                case 0x00: W(rd, R[rt] << sh); break;                                   // SLL
                case 0x02: W(rd, R[rt] >> sh); break;                                   // SRL
                case 0x03: W(rd, (uint)((int)R[rt] >> sh)); break;                      // SRA
                case 0x04: W(rd, R[rt] << (int)(R[rs] & 31)); break;                    // SLLV
                case 0x06: W(rd, R[rt] >> (int)(R[rs] & 31)); break;                    // SRLV
                case 0x07: W(rd, (uint)((int)R[rt] >> (int)(R[rs] & 31))); break;       // SRAV

                case 0x08: // JR
                    _branchPending = true;
                    NextPc = R[rs];
                    break;

                case 0x09: // JALR
                    {
                        uint target = R[rs];
                        W(rd, CurrentPc + 8);
                        _branchPending = true;
                        NextPc = target;
                    }
                    break;

                case 0x0C: Exception(8, 0); break;                                      // SYSCALL
                case 0x0D: Exception(9, 0); break;                                      // BREAK

                case 0x10: W(rd, Hi); break;                                            // MFHI
                case 0x11: Hi = R[rs]; break;                                           // MTHI
                case 0x12: W(rd, Lo); break;                                            // MFLO
                case 0x13: Lo = R[rs]; break;                                           // MTLO

                case 0x18: // MULT
                    {
                        long r = (long)(int)R[rs] * (long)(int)R[rt];
                        Lo = (uint)r;
                        Hi = (uint)(r >> 32);
                    }
                    break;

                case 0x19: // MULTU
                    {
                        ulong r = (ulong)R[rs] * (ulong)R[rt];
                        Lo = (uint)r;
                        Hi = (uint)(r >> 32);
                    }
                    break;

                case 0x1A: // DIV
                    {
                        int n = (int)R[rs];
                        int d = (int)R[rt];
                        if (d == 0)
                        {
                            Lo = n >= 0 ? 0xFFFFFFFFu : 1u;
                            Hi = (uint)n;
                        }
                        else if (n == int.MinValue && d == -1)
                        {
                            Lo = 0x80000000u;
                            Hi = 0;
                        }
                        else
                        {
                            Lo = (uint)(n / d);
                            Hi = (uint)(n % d);
                        }
                    }
                    break;

                case 0x1B: // DIVU
                    {
                        uint n = R[rs];
                        uint d = R[rt];
                        if (d == 0)
                        {
                            Lo = 0xFFFFFFFFu;
                            Hi = n;
                        }
                        else
                        {
                            Lo = n / d;
                            Hi = n % d;
                        }
                    }
                    break;

                case 0x20: // ADD
                    {
                        int a = (int)R[rs];
                        int b = (int)R[rt];
                        int r = unchecked(a + b);
                        if (((a ^ r) & (b ^ r)) < 0) { Exception(12, 0); return; }
                        W(rd, (uint)r);
                    }
                    break;

                case 0x21: W(rd, R[rs] + R[rt]); break;                                 // ADDU

                case 0x22: // SUB
                    {
                        int a = (int)R[rs];
                        int b = (int)R[rt];
                        int r = unchecked(a - b);
                        if (((a ^ b) & (a ^ r)) < 0) { Exception(12, 0); return; }
                        W(rd, (uint)r);
                    }
                    break;

                case 0x23: W(rd, R[rs] - R[rt]); break;                                 // SUBU
                case 0x24: W(rd, R[rs] & R[rt]); break;                                 // AND
                case 0x25: W(rd, R[rs] | R[rt]); break;                                 // OR
                case 0x26: W(rd, R[rs] ^ R[rt]); break;                                 // XOR
                case 0x27: W(rd, ~(R[rs] | R[rt])); break;                              // NOR
                case 0x2A: W(rd, (int)R[rs] < (int)R[rt] ? 1u : 0u); break;             // SLT
                case 0x2B: W(rd, R[rs] < R[rt] ? 1u : 0u); break;                       // SLTU

                default:
                    Log.Once("SPECIAL tak dikenal " + (i & 0x3F).ToString("X2") + " di PC=" + CurrentPc.ToString("X8"));
                    Exception(10, 0);
                    break;
            }
        }
    }
}
