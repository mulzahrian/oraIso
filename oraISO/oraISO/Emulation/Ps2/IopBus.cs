using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// Bus dan hardware dasar IOP PS2 (R3000A 36.864 MHz): RAM 2 MB (dibagi dengan EE di 0x1C000000), BIOS ROM,
    /// scratchpad, INTC, 6 timer, 13 channel DMA, dan register SIF sisi IOP (0x1D000000).
    /// Perangkat yang belum diemulasikan (CDVD, SPU2, SIO2, DEV9, USB, FireWire) menyimpan nilai terakhir
    /// yang ditulis; beberapa register status diberi nilai "siap" supaya driver tidak menunggu selamanya.
    /// </summary>
    public sealed class IopBus : ICpuBus
    {
        private readonly Ps2Bus _ee;
        private readonly uint[] _ram;
        private readonly uint[] _bios;
        private readonly uint[] _spad = new uint[0x100];
        private readonly uint[] _hw = new uint[0x4000];          // 0x1F801000..0x1F80FFFF
        private readonly uint[] _spu2 = new uint[0x400];         // 0x1F900000..0x1F900FFF
        private readonly uint[] _cdvd = new uint[0x40];          // 0x1F402000..0x1F4020FF

        // INTC
        public uint IStat, IMask, ICtrl;
        public bool IrqPending { get { return ICtrl != 0 && (IStat & IMask) != 0; } }

        // timer 0..5
        private readonly uint[] _tCount = new uint[6];
        private readonly uint[] _tMode = new uint[6];
        private readonly uint[] _tTarget = new uint[6];
        private readonly long[] _tAcc = new long[6];

        // DMA 0..13
        private readonly uint[] _dMadr = new uint[14];
        private readonly uint[] _dBcr = new uint[14];
        private readonly uint[] _dChcr = new uint[14];
        private readonly uint[] _dTadr = new uint[14];
        private readonly int[] _dDelay = new int[14];           // sisa cycle IOP sampai transfer non-SIF dianggap selesai
        private uint _dpcr, _dpcr2, _dicr, _dicr2;

        // statistik / diagnostik
        public readonly int[] DmaRuns = new int[14];
        public readonly int[] HwReadHist = new int[0x4000];
        public long UnmappedAccess;
        public System.Collections.Generic.List<string> Trace;
        public SifDma Sif;
        public readonly Sio2 Sio2;
        public readonly Cdvd Cdvd;

        public IopBus(Ps2Bus ee)
        {
            _ee = ee;
            Cdvd = new Cdvd(this);
            Sio2 = new Sio2(this);
            _ram = ee.IopRam;
            _bios = ee.Bios;
        }

        public void Reset()
        {
            Array.Clear(_spad, 0, _spad.Length);
            Array.Clear(_hw, 0, _hw.Length);
            Array.Clear(_spu2, 0, _spu2.Length);
            Cdvd.Reset();
            Array.Clear(HwReadHist, 0, HwReadHist.Length);
            Array.Clear(DmaRuns, 0, DmaRuns.Length);
            IStat = IMask = ICtrl = 0;
            for (int i = 0; i < 6; i++) { _tCount[i] = _tMode[i] = _tTarget[i] = 0; _tAcc[i] = 0; }
            for (int i = 0; i < 14; i++) { _dMadr[i] = _dBcr[i] = _dChcr[i] = _dTadr[i] = 0; }
            _dpcr = 0x07654321;
            _dpcr2 = 0x07654321;
            _dicr = _dicr2 = 0;
            Sio2.Reset();
            UnmappedAccess = 0;
        }

        public void Raise(int bit)
        {
            IStat |= 1u << bit;
        }

        /// <summary>Ringkasan timer IOP untuk diagnostik.</summary>
        public string DescribeTimers()
        {
            var parts = new System.Collections.Generic.List<string>();
            for (int t = 0; t < 6; t++)
                parts.Add("T" + t + "[c=" + _tCount[t].ToString("X") + " m=" + _tMode[t].ToString("X") + " t=" + _tTarget[t].ToString("X") + "]");
            return string.Join(" ", parts.ToArray());
        }

        // ------------------------------------------------------------ waktu

        private static readonly int[] TimerIrqBit = { 4, 5, 6, 14, 15, 16 };

        public void Tick(int cycles)
        {
            Cdvd.Tick(cycles);
            for (int ch = 0; ch < 14; ch++)
            {
                if (_dDelay[ch] <= 0) continue;
                _dDelay[ch] -= cycles;
                if (_dDelay[ch] <= 0)
                {
                    _dDelay[ch] = 0;
                    FinishSifDma(ch);
                }
            }
            for (int t = 0; t < 6; t++)
            {
                uint mode = _tMode[t];
                long div = 1;
                if (t == 0 && (mode & 0x100) != 0) div = 3;              // clock piksel (~13.5 MHz)
                else if (t == 1 && (mode & 0x100) != 0) div = 2345;      // hblank
                else if (t == 2 && (mode & 0x200) != 0) div = 8;
                else if (t >= 3)
                {
                    switch ((mode >> 13) & 3)
                    {
                        case 1: div = 8; break;
                        case 2: div = 16; break;
                        case 3: div = 256; break;
                    }
                }
                _tAcc[t] += cycles;
                long add = _tAcc[t] / div;
                _tAcc[t] %= div;
                if (add == 0) continue;

                ulong limit = t >= 3 ? 0xFFFFFFFFUL : 0xFFFFUL;
                ulong value = _tCount[t] + (ulong)add;
                uint target = _tTarget[t];
                if (_tCount[t] < target && value >= target)
                {
                    _tMode[t] |= 0x800;
                    if ((mode & 0x10) != 0) Raise(TimerIrqBit[t]);
                    if ((mode & 0x08) != 0) value = value - target;
                }
                if (value > limit)
                {
                    _tMode[t] |= 0x1000;
                    if ((mode & 0x20) != 0) Raise(TimerIrqBit[t]);
                    value &= limit;
                }
                _tCount[t] = (uint)value;
            }
        }

        // ------------------------------------------------------------ baca

        public uint Read8(uint addr)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p >= 0x1F402000 && p < 0x1F402100) return Cdvd.Read(p & 0xFF);
            return Extract(ReadWord(p), addr, 1);
        }

        public uint Read16(uint addr)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p >= 0x1F402000 && p < 0x1F402100) return (uint)(Cdvd.Read(p & 0xFF) | (Cdvd.Read((p & 0xFF) + 1) << 8));
            return Extract(ReadWord(p), addr, 2);
        }
        public uint Read32(uint addr) { return ReadWord(addr & 0x1FFFFFFF); }

        private static uint Extract(uint word, uint addr, int size)
        {
            if (size == 2) return (word >> (int)((addr & 2) * 8)) & 0xFFFF;
            return (word >> (int)((addr & 3) * 8)) & 0xFF;
        }

        private uint ReadWord(uint p)
        {
            if (p < 0x00800000) return _ram[(p & 0x1FFFFC) >> 2];
            if (p >= 0x1FC00000) return _bios[(p & 0x3FFFFC) >> 2];
            if (p >= 0x1F801000 && p < 0x1F810000) return ReadHw(p & ~3u);
            if (p >= 0x1F800000 && p < 0x1F800400) return _spad[(p & 0x3FC) >> 2];
            if (p >= 0x1D000000 && p < 0x1D000080) return ReadSif(p & ~3u);
            if (p >= 0x1F900000 && p < 0x1F901000)
            {
                if (Trace != null) Trace.Add("R " + p.ToString("X8") + " = " + _spu2[(p & 0xFFC) >> 2].ToString("X8"));
                // STATX (core0 0x344 / core1 0x744): bit 7 = DMA siap
                if ((p & 0xFFF) == 0x344 || (p & 0xFFF) == 0x744) return _spu2[(p & 0xFFC) >> 2] | 0x80;
                return _spu2[(p & 0xFFC) >> 2];
            }
            if (p >= 0x1F402000 && p < 0x1F402100) { uint o = p & 0xFC; return (uint)(Cdvd.Read(o) | (Cdvd.Read(o + 1) << 8) | (Cdvd.Read(o + 2) << 16) | (Cdvd.Read(o + 3) << 24)); }
            if (p == 0x1FFE0130) return 0;
            if (p >= 0x1E000000 && p < 0x1FC00000) return 0;
            UnmappedAccess++;
            Log.Once("IOP baca alamat tak dikenal: " + p.ToString("X8"));
            return 0;
        }

        private uint ReadSif(uint p)
        {
            switch (p & 0xFF)
            {
                case 0x00: return _ee.SifMscom;
                case 0x10: return _ee.SifSmcom;
                case 0x20: return _ee.SifMsflg;
                case 0x30: return _ee.SifSmflg;
                case 0x40: return _ee.SifCtrl;
                case 0x60: return _ee.SifBd6;
            }
            return 0;
        }

        private uint ReadCdvd(uint p)
        {
            uint off = p & 0xFF;
            // status "siap" supaya driver tidak menunggu perangkat yang belum ada
            if (off == 0x04 || off == 0x08 || off == 0x14) return 0x40404040;
            return _cdvd[off >> 2];
        }

        private uint ReadHw(uint p)
        {
            uint off = p - 0x1F801000;
            HwReadHist[off >> 2]++;

            switch (p)
            {
                case 0x1F801070: return IStat;
                case 0x1F801074: return IMask;
                case 0x1F801078:
                    {
                        uint ctrl = ICtrl;
                        ICtrl = 0;                 // membaca I_CTRL menonaktifkan interupsi (critical section intrman)
                        return ctrl;
                    }
                case 0x1F8010F0: return _dpcr;
                case 0x1F8010F4: return Dicr(_dicr);
                case 0x1F801570: return _dpcr2;
                case 0x1F801574: return Dicr(_dicr2);
            }

            if (Sio2.Handles(p)) return Sio2.Read(p);

            int t = TimerIndex(p);
            if (t >= 0)
            {
                switch (p & 0xC)
                {
                    case 0x0: return _tCount[t];
                    case 0x4:
                        {
                            uint mode = _tMode[t];
                            _tMode[t] &= ~0x1800u;                // flag target/overflow dihapus saat dibaca
                            return mode;
                        }
                    case 0x8: return _tTarget[t];
                }
            }

            int ch = DmaIndex(p);
            if (ch >= 0)
            {
                switch (p & 0xC)
                {
                    case 0x0: return _dMadr[ch];
                    case 0x4: return _dBcr[ch];
                    case 0x8: return _dChcr[ch];
                    case 0xC: return _dTadr[ch];
                }
            }
            return _hw[off >> 2];
        }

        private static uint Dicr(uint dicr)
        {
            bool force = (dicr & 0x8000) != 0;
            bool enable = (dicr & 0x800000) != 0;
            uint en = (dicr >> 16) & 0x7F;
            uint fl = (dicr >> 24) & 0x7F;
            return dicr | ((force || (enable && (en & fl) != 0)) ? 0x80000000u : 0u);
        }

        private static int TimerIndex(uint p)
        {
            if (p >= 0x1F801100 && p < 0x1F801130) return (int)((p - 0x1F801100) >> 4);
            if (p >= 0x1F801480 && p < 0x1F8014B0) return 3 + (int)((p - 0x1F801480) >> 4);
            return -1;
        }

        private static int DmaIndex(uint p)
        {
            if (p >= 0x1F801080 && p < 0x1F8010F0) return (int)((p - 0x1F801080) >> 4);
            if (p >= 0x1F801500 && p < 0x1F801560) return 7 + (int)((p - 0x1F801500) >> 4);
            return -1;
        }

        // ------------------------------------------------------------ tulis

        public void Write8(uint addr, uint v)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000)
            {
                int sh = (int)((p & 3) * 8);
                uint i = (p & 0x1FFFFC) >> 2;
                _ram[i] = (_ram[i] & ~(0xFFu << sh)) | ((v & 0xFF) << sh);
                return;
            }
            if (p >= 0x1F402000 && p < 0x1F402100) { Cdvd.Write(p & 0xFF, (byte)v); return; }
            WriteNarrow(p, v, 1);
        }

        public void Write16(uint addr, uint v)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000)
            {
                int sh = (int)((p & 2) * 8);
                uint i = (p & 0x1FFFFC) >> 2;
                _ram[i] = (_ram[i] & ~(0xFFFFu << sh)) | ((v & 0xFFFF) << sh);
                return;
            }
            if (p >= 0x1F402000 && p < 0x1F402100) { Cdvd.Write(p & 0xFF, (byte)v); Cdvd.Write((p & 0xFF) + 1, (byte)(v >> 8)); return; }
            WriteNarrow(p, v, 2);
        }

        public void Write32(uint addr, uint v)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000) { _ram[(p & 0x1FFFFC) >> 2] = v; return; }
            WriteWord(p & ~3u, v);
        }

        private void WriteNarrow(uint p, uint v, int size)
        {
            uint aligned = p & ~3u;
            int sh = size == 2 ? (int)((p & 2) * 8) : (int)((p & 3) * 8);
            uint mask = size == 2 ? 0xFFFFu : 0xFFu;

            // register dengan efek samping (INTC/DMA/timer/SIF) menerima nilai yang sudah digabung dengan isi lama
            uint old = PeekWord(aligned);
            WriteWord(aligned, (old & ~(mask << sh)) | ((v & mask) << sh));
        }

        // baca tanpa efek samping untuk penggabungan tulis sempit
        private uint PeekWord(uint p)
        {
            if (p >= 0x1F801000 && p < 0x1F810000)
            {
                switch (p)
                {
                    case 0x1F801070: return IStat;
                    case 0x1F801074: return IMask;
                    case 0x1F801078: return ICtrl;
                }
                int t = TimerIndex(p);
                if (t >= 0)
                {
                    switch (p & 0xC)
                    {
                        case 0x0: return _tCount[t];
                        case 0x4: return _tMode[t];
                        case 0x8: return _tTarget[t];
                    }
                }
                int ch = DmaIndex(p);
                if (ch >= 0)
                {
                    switch (p & 0xC)
                    {
                        case 0x0: return _dMadr[ch];
                        case 0x4: return _dBcr[ch];
                        case 0x8: return _dChcr[ch];
                        case 0xC: return _dTadr[ch];
                    }
                }
                return _hw[(p - 0x1F801000) >> 2];
            }
            if (p >= 0x1F800000 && p < 0x1F800400) return _spad[(p & 0x3FC) >> 2];
            if (p >= 0x1F900000 && p < 0x1F901000) return _spu2[(p & 0xFFC) >> 2];
            if (p >= 0x1F402000 && p < 0x1F402100) return _cdvd[(p & 0xFC) >> 2];
            if (p >= 0x1D000000 && p < 0x1D000080) return ReadSif(p);
            return 0;
        }

        private void WriteWord(uint p, uint v)
        {
            if (Trace != null) Trace.Add("W " + p.ToString("X8") + " = " + v.ToString("X8"));

            if (p >= 0x1F801000 && p < 0x1F810000) { WriteHw(p, v); return; }
            if (p >= 0x1F800000 && p < 0x1F800400) { _spad[(p & 0x3FC) >> 2] = v; return; }
            if (p >= 0x1D000000 && p < 0x1D000080) { WriteSif(p, v); return; }
            if (p >= 0x1F900000 && p < 0x1F901000) { _spu2[(p & 0xFFC) >> 2] = v; return; }
            if (p >= 0x1F402000 && p < 0x1F402100) { uint o = p & 0xFC; for (uint i = 0; i < 4; i++) Cdvd.Write(o + i, (byte)(v >> (int)(8 * i))); return; }
            if (p >= 0x1FC00000 || p == 0x1FFE0130) return;
            if (p >= 0x1E000000) return;
            UnmappedAccess++;
            Log.Once("IOP tulis alamat tak dikenal: " + p.ToString("X8") + " = " + v.ToString("X8"));
        }

        private void WriteSif(uint p, uint v)
        {
            switch (p & 0xFF)
            {
                case 0x00: break;                                   // MSCOM: hanya ditulis EE
                case 0x10:
                    _ee.SifSmcom = v;
                    break;
                case 0x20: _ee.SifMsflg &= ~v; break;               // IOP menghapus bit MSFLG
                case 0x30:
                    _ee.SifSmflg |= v;                              // IOP menyalakan bit SMFLG
                    _ee.RaiseSbusIrq();
                    break;
                case 0x40:
                    _ee.SifCtrl = (_ee.SifCtrl & ~0xF0u) | (v & 0xF0);
                    break;
                case 0x60: _ee.SifBd6 = v; break;
            }
        }

        private void WriteHw(uint p, uint v)
        {
            switch (p)
            {
                case 0x1F801070: IStat &= v; return;
                case 0x1F801074: IMask = v; return;
                case 0x1F801078: ICtrl = v & 1; return;
                case 0x1F8010F0: _dpcr = v; return;
                case 0x1F8010F4: _dicr = (v & 0x00FFFFFFu) | (_dicr & 0x7F000000u & ~v); return;
                case 0x1F801570: _dpcr2 = v; return;
                case 0x1F801574: _dicr2 = (v & 0x00FFFFFFu) | (_dicr2 & 0x7F000000u & ~v); return;
            }

            if (Sio2.Handles(p)) { Sio2.Write(p, v); return; }

            int t = TimerIndex(p);
            if (t >= 0)
            {
                switch (p & 0xC)
                {
                    case 0x0: _tCount[t] = v; return;
                    case 0x4: _tMode[t] = v & 0x3FFFu; _tCount[t] = 0; return;
                    case 0x8: _tTarget[t] = v; return;
                }
            }

            int ch = DmaIndex(p);
            if (ch >= 0)
            {
                switch (p & 0xC)
                {
                    case 0x0: _dMadr[ch] = v & 0xFFFFFF; return;
                    case 0x4: _dBcr[ch] = v; return;
                    case 0xC: _dTadr[ch] = v & 0xFFFFFF; return;
                    case 0x8:
                        _dChcr[ch] = v;
                        if ((v & 0x01000000) != 0) RunDma(ch);
                        return;
                }
            }

            _hw[(p - 0x1F801000) >> 2] = v;
        }

        // ------------------------------------------------------------ DMA

        // Transfer belum memindahkan data (kecuali SIF); channel lain dianggap langsung selesai.
        private void RunDma(int ch)
        {
            DmaRuns[ch]++;
            if ((ch == 9 || ch == 10) && Sif != null)
            {
                Sif.IopStart(ch);                // tetap sibuk sampai sisi EE mengirim/menerima
                return;
            }
            uint bcr = _dBcr[ch];
            long words = (bcr >> 16) == 0 ? (bcr & 0xFFFF) : (long)(bcr & 0xFFFF) * (bcr >> 16);
            if (words == 0) words = 0x10000;
            if (ch == 3)
            {
                int copied = Cdvd.DmaRead(_ram, _dMadr[3], (int)words);
                _dMadr[3] = (_dMadr[3] + (uint)copied * 4) & 0xFFFFFF;
            }
            else if (ch == 11)
            {
                Sio2.DmaIn(_ram, _dMadr[11], (int)words);
            }
            else if (ch == 12)
            {
                Sio2.ArmOutDma(_dMadr[12], (int)words);
                return;                            // selesai saat transfer SIO2 dijalankan
            }
            _dDelay[ch] = (int)Math.Min(Math.Max(256, words * 4), 2000000);
        }

        /// <summary>Selesaikan channel DMA: turunkan bit sibuk, set flag DICR, dan angkat IRQ DMA bila diaktifkan.</summary>
        public void FinishSifDma(int ch)
        {
            _dChcr[ch] &= ~0x11000000u;
            if (ch == 3) Cdvd.DmaFinished();
            if (ch < 7)
            {
                if (((_dicr >> (16 + ch)) & 1) != 0)
                {
                    _dicr |= 1u << (24 + ch);
                    Raise(3);
                }
            }
            else
            {
                int n = ch - 7;
                if (ch >= 9 && ch <= 10 && Log.Verbose) Log.Write("IOP DMA ch" + ch + " selesai: dpcr2=" + _dpcr2.ToString("X8") + " dicr2=" + _dicr2.ToString("X8") + " imask=" + IMask.ToString("X8") + " chcr=" + _dChcr[ch].ToString("X8") + " bcr=" + _dBcr[ch].ToString("X8") + " madr=" + _dMadr[ch].ToString("X8") + " tadr=" + _dTadr[ch].ToString("X8"));
                if (((_dicr2 >> (16 + n)) & 1) != 0)
                {
                    _dicr2 |= 1u << (24 + n);
                    Raise(3);
                }
            }
        }

        public uint DmaTadr(int ch)
        {
            return _dTadr[ch];
        }

        public uint ReadRam(uint addr)
        {
            return _ram[(addr & 0x1FFFFC) >> 2];
        }

        public void WriteRam(uint addr, uint value)
        {
            _ram[(addr & 0x1FFFFC) >> 2] = value;
        }
    }
}
