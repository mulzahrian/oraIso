using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// Memory map dan hardware dasar PS2 sisi Emotion Engine (EE): RAM 32 MB, BIOS 4 MB, scratchpad,
    /// register I/O (timer, INTC, DMAC, SIF, GIF/VIF), register privileged GS, dan RAM IOP.
    /// Alamat fisik: RAM 0x00000000, register EE 0x10000000, VU 0x11000000, GS 0x12000000,
    /// RAM IOP 0x1C000000, BIOS 0x1FC00000, scratchpad 0x70000000 (virtual langsung).
    /// Register yang belum diemulasikan menyimpan nilai terakhir yang ditulis supaya polling sederhana tetap berjalan.
    /// </summary>
    public sealed class Ps2Bus
    {
        public const uint RamSize = 0x02000000;
        private const double CyclesPerLineNtsc = 18779;

        public readonly uint[] Ram = new uint[0x800000];          // 32 MB
        public readonly uint[] Bios = new uint[0x100000];       // 4 MB
        private readonly uint[] _spr = new uint[0x1000];          // 16 KB
        public readonly uint[] IopRam = new uint[0x80000];      // 2 MB
        private readonly uint[] _io = new uint[0x4000];           // 0x10000000..0x1000FFFF
        private readonly uint[] _vu = new uint[0x4000];           // 0x11000000..0x1100FFFF
        private readonly uint[] _gs = new uint[0x800];            // 0x12000000..0x12001FFF
        private readonly uint[] _misc = new uint[0x40000];        // 0x1F800000..0x1F8FFFFF (register IOP)
        private readonly uint[] _dev1A = new uint[0x4000];        // 0x1A000000..0x1A00FFFF

        // INTC
        public uint IntcStat;
        public uint IntcMask;
        public bool IntcPending { get { return (IntcStat & IntcMask) != 0; } }

        // DMAC
        public uint DCtrl;
        public uint DStat;
        public bool DmacPending { get { return (DStat & (DStat >> 16) & 0x3FF) != 0; } }

        // timer EE 0..3
        public readonly uint[] TCount = new uint[4];
        public readonly uint[] TMode = new uint[4];
        public readonly uint[] TComp = new uint[4];
        private readonly uint[] _tHold = new uint[4];
        private readonly int[] _tAcc = new int[4];

        // GS
        private uint _gsCsr;
        private bool _gsField;
        public uint GsBgColor { get { return _gs[0xE0 >> 2]; } }
        public bool GsDisplayEnabled { get { return (_gs[0] & 3) != 0; } }

        // RDRAM (MCH)
        // BIOS menulis INIT (SOP=1) sekali yang menambah hitungan ini; total harus 2 chip (BIOS meminta jumlah genap)
        private int _rdramDevices = 1;
        private int _rdramSdevId;

        // SIF: register bersama sisi EE (0x1000F2x0) dan sisi IOP (0x1D0000x0)
        public uint SifMscom, SifSmcom, SifMsflg, SifSmflg, SifCtrl, SifBd6;

        /// <summary>Dipanggil saat IOP menulis register SIF yang seharusnya memicu interupsi SBUS di EE.</summary>
        public void RaiseSbusIrq()
        {
            IntcStat |= 1u << 1;
        }

        public bool BiosLoaded { get; private set; }

        /// <summary>Jika tidak null, setiap tulis register I/O EE dicatat (untuk debugging).</summary>
        public System.Collections.Generic.List<string> Trace;

        // statistik untuk log diagnostik
        public readonly int[] IoReadHist = new int[0x4000];
        public readonly int[] DmaRuns = new int[10];
        public long GifQuadwords;
        public long VifQuadwords;
        public long UnmappedAccess;

        public Ps2Bus()
        {
            _io[0xF520 >> 2] = 0x1201;      // D_ENABLER
        }

        public void LoadBios(byte[] data)
        {
            Array.Clear(Bios, 0, Bios.Length);
            Buffer.BlockCopy(data, 0, Bios, 0, Math.Min(data.Length, 0x400000));
            BiosLoaded = true;
        }

        public void ResetHardware()
        {
            Array.Clear(Ram, 0, Ram.Length);
            Array.Clear(_spr, 0, _spr.Length);
            Array.Clear(IopRam, 0, IopRam.Length);
            Array.Clear(_io, 0, _io.Length);
            Array.Clear(_vu, 0, _vu.Length);
            Array.Clear(_gs, 0, _gs.Length);
            Array.Clear(IoReadHist, 0, IoReadHist.Length);
            Array.Clear(DmaRuns, 0, DmaRuns.Length);
            _io[0xF520 >> 2] = 0x1201;
            IntcStat = IntcMask = 0;
            DCtrl = DStat = 0;
            for (int t = 0; t < 4; t++) { TCount[t] = TMode[t] = TComp[t] = _tHold[t] = 0; _tAcc[t] = 0; }
            SifMscom = SifSmcom = SifMsflg = SifSmflg = SifCtrl = SifBd6 = 0;
            _gsCsr = 0;
            _gsField = false;
            _rdramDevices = 1;
            _rdramSdevId = 0;
            GifQuadwords = VifQuadwords = UnmappedAccess = 0;
        }

        // ------------------------------------------------------------ waktu

        public void Tick(int cycles, int hblanks)
        {
            for (int t = 0; t < 4; t++)
            {
                if ((TMode[t] & 0x80) == 0) continue;           // CUE: hitung aktif
                int src = (int)(TMode[t] & 3);
                long add;
                if (src == 3)
                {
                    add = hblanks;
                }
                else
                {
                    int div = src == 0 ? 2 : (src == 1 ? 32 : 512);     // BUSCLK = EE / 2
                    _tAcc[t] += cycles;
                    add = _tAcc[t] / div;
                    _tAcc[t] %= div;
                }
                if (add == 0) continue;

                uint old = TCount[t];
                long next = old + add;
                uint comp = TComp[t];
                if (old < comp && next >= comp)
                {
                    TMode[t] |= 0x400;
                    if ((TMode[t] & 0x100) != 0) IntcStat |= 1u << (9 + t);
                    if ((TMode[t] & 0x40) != 0) next = next - comp;
                }
                if (next > 0xFFFF)
                {
                    TMode[t] |= 0x800;
                    if ((TMode[t] & 0x200) != 0) IntcStat |= 1u << (9 + t);
                    next &= 0xFFFF;
                }
                TCount[t] = (uint)next;
            }
        }

        public void VBlankStart()
        {
            _gsCsr |= 0x08;                  // VSINT
            _gsField = !_gsField;
            IntcStat |= 1u << 2;             // VBLANK_START
            if ((_gs[0x1010 >> 2] & 0x800) == 0) IntcStat |= 1;      // interupsi GS (VSINT tidak di-mask)
        }

        /// <summary>Dinyalakan oleh GS: bit CSR (FINISH = 0x02, SIGNAL = 0x01) dan interupsi GS bila tidak di-mask di IMR.</summary>
        public void GsSetCsr(uint bits)
        {
            _gsCsr |= bits;
            uint imr = _gs[0x1010 >> 2];
            if (((bits & 0x02) != 0 && (imr & 0x200) == 0) || ((bits & 0x01) != 0 && (imr & 0x100) == 0)) IntcStat |= 1;
        }

        public uint[] GsPriv { get { return _gs; } }

        public void VBlankEnd()
        {
            IntcStat |= 1u << 3;             // VBLANK_END
        }

        // ------------------------------------------------------------ baca

        public uint Read8(uint p)
        {
            return (Read32(p & ~3u) >> (int)((p & 3) * 8)) & 0xFF;
        }

        public uint Read16(uint p)
        {
            return (Read32(p & ~3u) >> (int)((p & 2) * 8)) & 0xFFFF;
        }

        public uint Read32(uint p)
        {
            if (p < RamSize) return Ram[p >> 2];
            if (p >= 0x1FC00000 && p < 0x20000000) return Bios[(p & 0x3FFFFF) >> 2];
            if (p >= 0x70000000 && p < 0x70004000) return _spr[(p & 0x3FFF) >> 2];
            if (p >= 0x10000000 && p < 0x10010000) return ReadIo(p);
            if (p >= 0x12000000 && p < 0x12002000) return ReadGs(p);
            if (p >= 0x11000000 && p < 0x11010000) return VuRead(p);
            if (p >= 0x1C000000 && p < 0x1C200000) return IopRam[(p & 0x1FFFFF) >> 2];
            if (p >= 0x1A000000 && p < 0x1A010000)
            {
                // perangkat serial di 0x1A000000 (dipakai kernel awal): status selesai di +6 selalu menyala
                uint word = _dev1A[(p & 0xFFFF) >> 2];
                return (p & 0xFFFC) == 0x4 ? word | 0x00010000u : word;
            }
            if (p >= 0x1E000000 && p < 0x1FC00000) return p >= 0x1F800000 && p < 0x1F900000 ? _misc[(p & 0xFFFFF) >> 2] : 0;     // ROM1/ROM2/EROM kosong; 0x1F80xxxx = register IOP
            UnmappedAccess++;
            Log.Once("PS2 baca alamat tak dikenal: " + p.ToString("X8"));
            return 0;
        }

        public ulong Read64(uint p)
        {
            return Read32(p) | ((ulong)Read32(p + 4) << 32);
        }

        public void Read128(uint p, out ulong lo, out ulong hi)
        {
            lo = Read64(p);
            hi = Read64(p + 8);
        }

        private uint ReadIo(uint p)
        {
            uint off = p & 0xFFFF;
            IoReadHist[off >> 2]++;

            if (off < 0x2000)
            {
                int t = (int)(off >> 11);
                switch (off & 0x7F0)
                {
                    case 0x000: return TCount[t];
                    case 0x010: return TMode[t];
                    case 0x020: return TComp[t];
                    case 0x030: return _tHold[t];
                }
            }

            switch (off)
            {
                case 0xE000: return DCtrl;
                case 0xE010: return DStat;
                case 0xF000: return IntcStat;
                case 0xF010: return IntcMask;
                case 0xF200: return SifMscom;
                case 0xF210: return SifSmcom;
                case 0xF220: return SifMsflg;
                case 0xF230: return SifSmflg;
                case 0xF240: return SifCtrl | 0xF0000102u;
                case 0xF260: return SifBd6;
                case 0xF440: return ReadMchDrd();
            }
            return _io[off >> 2];
        }

        private uint ReadMchDrd()
        {
            uint ricm = _io[0xF430 >> 2];
            if (((ricm >> 6) & 0xF) != 0) return 0;
            switch ((ricm >> 16) & 0xFFF)
            {
                case 0x21:
                    if (_rdramSdevId < _rdramDevices) { _rdramSdevId++; return 0x1F; }
                    return 0;
                case 0x23: return 0x0D0D;
                case 0x24: return 0x0090;
                case 0x40: return ricm & 0x1F;
            }
            return 0;
        }

        private uint ReadGs(uint p)
        {
            uint off = p & 0x1FFF;
            if (off == 0x1000)
            {
                // CSR: bit 12 NFIELD, bit 13 FIELD, FIFO kosong (bit 14), REV 0x1B, ID 0x55
                return (_gsCsr & 0x1F) | (_gsField ? 0x2000u : 0u) | 0x4000u | 0x551B0000u;
            }
            return _gs[off >> 2];
        }

        // ------------------------------------------------------------ tulis

        public void Write8(uint p, uint v)
        {
            if (p < RamSize)
            {
                int sh = (int)((p & 3) * 8);
                Ram[p >> 2] = (Ram[p >> 2] & ~(0xFFu << sh)) | ((v & 0xFF) << sh);
                return;
            }
            WriteSub(p, v, 1);
        }

        public void Write16(uint p, uint v)
        {
            if (p < RamSize)
            {
                int sh = (int)((p & 2) * 8);
                Ram[p >> 2] = (Ram[p >> 2] & ~(0xFFFFu << sh)) | ((v & 0xFFFF) << sh);
                return;
            }
            WriteSub(p, v, 2);
        }

        public void Write32(uint p, uint v)
        {
            if (p < RamSize) { Ram[p >> 2] = v; return; }
            if (p >= 0x70000000 && p < 0x70004000) { _spr[(p & 0x3FFF) >> 2] = v; return; }
            if (p >= 0x10000000 && p < 0x10010000) { WriteIo(p, v); return; }
            if (p >= 0x12000000 && p < 0x12002000) { WriteGs(p, v); return; }
            if (p >= 0x11000000 && p < 0x11010000) { VuWrite(p, v); return; }
            if (p >= 0x1C000000 && p < 0x1C200000) { IopRam[(p & 0x1FFFFF) >> 2] = v; return; }
            if (p >= 0x1A000000 && p < 0x1A010000) { _dev1A[(p & 0xFFFF) >> 2] = v; return; }
            if (p >= 0x1F800000 && p < 0x1F900000) { _misc[(p & 0xFFFFF) >> 2] = v; return; }
            if (p >= 0x1FC00000) return;                    // ROM
            UnmappedAccess++;
            Log.Once("PS2 tulis alamat tak dikenal: " + p.ToString("X8") + " = " + v.ToString("X8"));
        }

        // tulis 8/16-bit ke area non-RAM: gabungkan dengan nilai lama lalu tulis 32-bit
        private void WriteSub(uint p, uint v, int size)
        {
            uint aligned = p & ~3u;
            int sh = (int)((p & 3) * 8);
            uint mask = size == 1 ? 0xFFu : 0xFFFFu;
            if (p >= 0x10000000 && p < 0x10010000 && !(p >= 0x10004000 && p < 0x10008000))
            {
                uint old = _io[(p & 0xFFFF) >> 2];
                // register INTC/DMAC/timer ditulis 32-bit oleh game; akses sempit cukup disimpan
                _io[(p & 0xFFFF) >> 2] = (old & ~(mask << sh)) | ((v & mask) << sh);
                return;
            }
            if (p >= 0x70000000 && p < 0x70004000)
            {
                uint old = _spr[(p & 0x3FFF) >> 2];
                _spr[(p & 0x3FFF) >> 2] = (old & ~(mask << sh)) | ((v & mask) << sh);
                return;
            }
            if (p >= 0x1C000000 && p < 0x1C200000)
            {
                uint old = IopRam[(p & 0x1FFFFF) >> 2];
                IopRam[(p & 0x1FFFFF) >> 2] = (old & ~(mask << sh)) | ((v & mask) << sh);
                return;
            }
            if (p >= 0x11000000 && p < 0x11010000)
            {
                uint old = VuRead(p);
                VuWrite(p, (old & ~(mask << sh)) | ((v & mask) << sh));
                return;
            }
            if (p >= 0x1F800000 && p < 0x1F900000)
            {
                uint old = _misc[(p & 0xFFFFF) >> 2];
                _misc[(p & 0xFFFFF) >> 2] = (old & ~(mask << sh)) | ((v & mask) << sh);
                return;
            }
            if (p >= 0x1A000000 && p < 0x1A010000)
            {
                uint old = _dev1A[(p & 0xFFFF) >> 2];
                _dev1A[(p & 0xFFFF) >> 2] = (old & ~(mask << sh)) | ((v & mask) << sh);
                return;
            }
            if (p >= 0x1FC00000) return;
            if (p >= 0x12000000 && p < 0x12002000) { WriteGs(aligned, (v & mask) << sh); return; }
            UnmappedAccess++;
            Log.Once("PS2 tulis sempit alamat tak dikenal: " + p.ToString("X8"));
        }

        public void Write64(uint p, ulong v)
        {
            Write32(p, (uint)v);
            Write32(p + 4, (uint)(v >> 32));
        }

        public void Write128(uint p, ulong lo, ulong hi)
        {
            // FIFO GIF/VIF/IPU menerima quadword; isi belum diproses
            if (p >= 0x10006000 && p < 0x10006010) { GifQuadwords++; if (GifSink != null) GifSink.WriteQuad(lo, hi); return; }
            if (p >= 0x10004000 && p < 0x10005000) { VifQuadwords++; if (Vif0Sink != null) Vif0Sink.WriteQuad(lo, hi); return; }
            if (p >= 0x10005000 && p < 0x10006000) { VifQuadwords++; if (Vif1Sink != null) Vif1Sink.WriteQuad(lo, hi); return; }
            Write64(p, lo);
            Write64(p + 8, hi);
        }

        private void WriteIo(uint p, uint v)
        {
            uint off = p & 0xFFFF;
            if (Trace != null) Trace.Add("W " + p.ToString("X8") + " = " + v.ToString("X8"));

            if (off < 0x2000)
            {
                int t = (int)(off >> 11);
                switch (off & 0x7F0)
                {
                    case 0x000: TCount[t] = v & 0xFFFF; return;
                    case 0x010:
                        // bit 0..9 kontrol; bit 10/11 (flag equal/overflow) dihapus dengan menulis 1
                        TMode[t] = (v & 0x3FF) | (TMode[t] & 0xC00 & ~v);
                        return;
                    case 0x020: TComp[t] = v & 0xFFFF; return;
                    case 0x030: _tHold[t] = v & 0xFFFF; return;
                }
            }

            if (off >= 0x8000 && off < 0xE000 && (off & 0xFF) == 0)
            {
                WriteDmaChcr(off, v);
                return;
            }

            switch (off)
            {
                case 0xE000: DCtrl = v; return;
                case 0xE010:
                    // 0..15 flag (tulis 1 = hapus), 16..31 mask (tulis 1 = toggle)
                    DStat = (DStat & ~(v & 0xFFFF)) ^ (v & 0xFFFF0000);
                    return;
                case 0xF000: IntcStat &= ~v; return;
                case 0xF010: IntcMask ^= v; return;
                case 0xF430:
                    // MCH_RICM: bit 31 (sibuk) otomatis turun; INIT (SOP=1) memberi device ID ke satu chip RDRAM
                    if (((v >> 16) & 0xFFF) == 0x21 && ((v >> 6) & 0xF) == 1 && ((_io[0xF440 >> 2] >> 7) & 1) == 0)
                        _rdramDevices++;
                    _io[off >> 2] = v & ~0x80000000u;
                    return;
                case 0xF200: SifMscom = v; return;                            // SIF_MSCOM
                case 0xF210: return;                                          // SIF_SMCOM: hanya ditulis IOP
                case 0xF400:
                case 0xF410:
                case 0xF420:
                    _io[off >> 2] = v & ~0x80000000u;                         // register kontrol memori: bit 31 (sibuk) langsung turun
                    return;
                case 0xF220: SifMsflg |= v; return;                           // SIF_MSFLG: EE menyalakan bit
                case 0xF230: SifSmflg &= ~v; return;                          // SIF_SMFLG: EE menghapus bit
                case 0xF240: SifCtrl = (v & 0x100) != 0 ? SifCtrl | 0x100u : SifCtrl & ~0x100u; return;
                case 0xF260: SifBd6 = 0; return;
            }
            _io[off >> 2] = v;
        }

        private static int DmaChannelIndex(uint off)
        {
            switch (off)
            {
                case 0x8000: return 0;      // VIF0
                case 0x9000: return 1;      // VIF1
                case 0xA000: return 2;      // GIF
                case 0xB000: return 3;      // IPU_FROM
                case 0xB400: return 4;      // IPU_TO
                case 0xC000: return 5;      // SIF0
                case 0xC400: return 6;      // SIF1
                case 0xC800: return 7;      // SIF2
                case 0xD000: return 8;      // SPR_FROM
                case 0xD400: return 9;      // SPR_TO
                default: return -1;
            }
        }

        // DMA belum mengirim data ke GIF/VIF/SIF; hanya SPR (scratchpad) yang disalin. Channel lain dianggap langsung selesai.
        private void WriteDmaChcr(uint off, uint v)
        {
            int ch = DmaChannelIndex(off);
            if (ch < 0) { _io[off >> 2] = v; return; }

            if ((v & 0x100) == 0)
            {
                _io[off >> 2] = v;
                return;
            }

            DmaRuns[ch]++;
            if (ch == 8 || ch == 9) RunSprDma(ch, off);

            if ((ch == 5 || ch == 6) && Sif != null)
            {
                _io[off >> 2] = v;                      // tetap STR sampai transfer SIF selesai
                Sif.EeStart(ch);
                return;
            }

            if (ch == 0 || ch == 1 || ch == 2)
            {
                _io[off >> 2] = v;
                RunPeripheralDma(ch, off, ch == 0 ? Vif0Sink : (ch == 1 ? Vif1Sink : GifSink));
                return;
            }

            _io[off >> 2] = v & ~0x100u;                    // STR turun: transfer selesai
            DStat |= 1u << ch;                              // flag selesai channel
        }

        public Vu Vu0, Vu1;

        private uint VuRead(uint p)
        {
            uint o = p & 0xFFFF;
            if (Vu0 == null || Vu1 == null) return _vu[o >> 2];
            if (o < 0x1000) return Vu0.Micro[o >> 2];
            if (o >= 0x4000 && o < 0x5000) return Vu0.Data[(o - 0x4000) >> 2];
            if (o >= 0x8000 && o < 0xC000) return Vu1.Micro[(o - 0x8000) >> 2];
            if (o >= 0xC000) return Vu1.Data[(o - 0xC000) >> 2];
            return _vu[o >> 2];
        }

        private void VuWrite(uint p, uint v)
        {
            uint o = p & 0xFFFF;
            if (Vu0 == null || Vu1 == null) { _vu[o >> 2] = v; return; }
            if (o < 0x1000) Vu0.Micro[o >> 2] = v;
            else if (o >= 0x4000 && o < 0x5000) Vu0.Data[(o - 0x4000) >> 2] = v;
            else if (o >= 0x8000 && o < 0xC000) Vu1.Micro[(o - 0x8000) >> 2] = v;
            else if (o >= 0xC000) Vu1.Data[(o - 0xC000) >> 2] = v;
            else _vu[o >> 2] = v;
        }

        public IQuadSink Vif0Sink, Vif1Sink, GifSink;

        private void DmaReadQuad(uint addr, out ulong lo, out ulong hi)
        {
            if ((addr & 0x80000000u) != 0) addr = 0x70000000 | (addr & 0x3FF0);
            else addr &= 0x1FFFFF0;
            Read128(addr & ~0xFu, out lo, out hi);
        }

        /// <summary>Transfer RAM -> VIF/GIF (mode normal dan chain) secara sinkron.</summary>
        private void RunPeripheralDma(int ch, uint off, IQuadSink sink)
        {
            uint chcr = _io[off >> 2];
            uint mod = (chcr >> 2) & 3;
            bool tte = (chcr & 0x40) != 0;
            bool tie = (chcr & 0x80) != 0;
            uint madr = _io[(off + 0x10) >> 2];
            uint qwc = _io[(off + 0x20) >> 2] & 0xFFFF;
            uint tadr = _io[(off + 0x30) >> 2];
            uint tagBits = 0;
            long sent = 0;

            if (mod == 0 || mod == 2)
            {
                for (uint i = 0; i < qwc; i++)
                {
                    ulong lo, hi;
                    DmaReadQuad(madr + i * 16, out lo, out hi);
                    if (sink != null) sink.WriteQuad(lo, hi);
                }
                madr += qwc * 16;
                sent = qwc;
                qwc = 0;
            }
            else
            {
                uint asr0 = 0, asr1 = 0;
                int depth = 0;
                for (int guard = 0; guard < 0x20000; guard++)
                {
                    ulong tlo, thi;
                    DmaReadQuad(tadr, out tlo, out thi);
                    uint tq = (uint)(tlo & 0xFFFF);
                    uint id = (uint)((tlo >> 28) & 7);
                    bool irq = (tlo & 0x80000000UL) != 0;
                    uint addr = (uint)((tlo >> 32) & 0x7FFFFFFF) | ((tlo >> 63) != 0 ? 0x80000000u : 0u);
                    tagBits = (uint)(tlo >> 16) & 0xFFFF;

                    if (tte && sink != null) sink.WriteTagData(thi);        // 64 bit atas tag (dikirim sebagai kata terpisah)

                    uint data;
                    bool end = false;
                    switch (id)
                    {
                        case 0: data = addr; tadr += 16; end = true; break;                          // REFE
                        case 1: data = tadr + 16; tadr = data + tq * 16; break;                      // CNT
                        case 2: data = tadr + 16; tadr = addr; break;                                // NEXT
                        case 3:
                        case 4: data = addr; tadr += 16; break;                                      // REF / REFS
                        case 5:                                                                      // CALL
                            data = tadr + 16;
                            if (depth == 0) asr0 = data + tq * 16; else asr1 = data + tq * 16;
                            depth++;
                            tadr = addr;
                            break;
                        case 6:                                                                      // RET
                            data = tadr + 16;
                            if (depth > 0) { depth--; tadr = depth == 0 ? asr0 : asr1; } else end = true;
                            break;
                        default: data = tadr + 16; tadr = data + tq * 16; end = true; break;        // END
                    }

                    for (uint i = 0; i < tq; i++)
                    {
                        ulong lo, hi;
                        DmaReadQuad(data + i * 16, out lo, out hi);
                        if (sink != null) sink.WriteQuad(lo, hi);
                    }
                    sent += tq;
                    madr = data + tq * 16;
                    qwc = 0;
                    if (end || (irq && tie)) break;
                }
            }

            _io[(off + 0x10) >> 2] = madr;
            _io[(off + 0x20) >> 2] = qwc;
            _io[(off + 0x30) >> 2] = tadr;
            _io[off >> 2] = (chcr & ~0x100u & 0xFFFFu) | (tagBits << 16);
            DStat |= 1u << ch;
            DmaQuads[ch] += sent;
        }

        public readonly long[] DmaQuads = new long[10];

        public SifDma Sif;

        private static uint DmaChannelBase(int ch)
        {
            switch (ch)
            {
                case 5: return 0xC000;
                case 6: return 0xC400;
                default: return 0;
            }
        }

        /// <summary>Baca register channel DMA EE (offset 0x00 CHCR, 0x10 MADR, 0x20 QWC, 0x30 TADR).</summary>
        public uint ReadDmaReg(int ch, uint offset)
        {
            return _io[(DmaChannelBase(ch) + offset) >> 2];
        }

        /// <summary>Nyalakan flag selesai channel di D_STAT (interupsi muncul bila mask channel aktif).</summary>
        public void RaiseDmaFlag(int ch)
        {
            DStat |= 1u << ch;
        }

        public void SetDmaReg(int ch, uint offset, uint value)
        {
            _io[(DmaChannelBase(ch) + offset) >> 2] = value;
        }

        /// <summary>Selesaikan transfer DMA EE: STR turun dan flag channel di D_STAT dinyalakan.</summary>
        public void FinishDma(int ch)
        {
            uint reg = DmaChannelBase(ch) >> 2;
            _io[reg] &= ~0x100u;
            DStat |= 1u << ch;
        }

        private void RunSprDma(int ch, uint chcrOff)
        {
            uint madr = _io[(chcrOff + 0x10) >> 2] & 0x1FFFFFF0;
            uint qwc = _io[(chcrOff + 0x20) >> 2] & 0xFFFF;
            uint sadr = _io[(chcrOff + 0x80) >> 2] & 0x3FF0;
            uint chcr = _io[chcrOff >> 2];
            if (((chcr >> 2) & 3) != 0) return;             // hanya mode normal
            for (uint q = 0; q < qwc * 4; q++)
            {
                uint w = (sadr >> 2) + q;
                uint mw = (madr >> 2) + q;
                if (mw >= Ram.Length) break;
                if (ch == 8) Ram[mw] = _spr[w & 0xFFF];      // SPR -> RAM
                else _spr[w & 0xFFF] = Ram[mw];              // RAM -> SPR
            }
        }

        private void WriteGs(uint p, uint v)
        {
            uint off = p & 0x1FFF;
            if (off == 0x1000)
            {
                _gsCsr &= ~(v & 0x1F);                       // bit flag dihapus dengan menulis 1
                if ((v & 0x200) != 0) _gsCsr = 0;            // RESET
                return;
            }
            _gs[off >> 2] = v;
        }
    }
}
