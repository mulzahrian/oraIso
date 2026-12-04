using System;
using oraISO.Emulation.Cd;
using oraISO.Emulation.Graphics;
using oraISO.Emulation.Peripherals;
using oraISO.Infrastructure;

namespace oraISO.Emulation
{
    /// <summary>
    /// Memory map PS1. RAM/BIOS disimpan sebagai uint[] supaya akses 32-bit cepat.
    /// 0x00000000 RAM 2MB (mirror), 0x1F800000 scratchpad, 0x1F801000 I/O, 0x1FC00000 BIOS.
    /// KUSEG/KSEG0/KSEG1 cukup di-mask dengan 0x1FFFFFFF.
    /// </summary>
    public sealed class Bus : ICpuBus
    {
        public readonly uint[] Ram = new uint[0x80000];       // 2 MB
        private readonly uint[] _bios = new uint[0x20000];    // 512 KB
        private readonly uint[] _scratch = new uint[0x100];   // 1 KB
        private readonly uint[] _memCtrl = new uint[9];
        private uint _ramSize = 0x00000B88;
        private uint _cacheControl;

        public InterruptController Irq;
        public Dma Dma;
        public Gpu Gpu;
        public CdRom CdRom;
        public Timers Timers;
        public Pad Pad;
        public Spu Spu;
        public Mdec Mdec;

        public bool BiosLoaded { get; private set; }

        public bool IrqPending { get { return Irq.Pending; } }

        /// <summary>Region BIOS ("SCEA", "SCEE", "SCEI") dari string versi ROM, atau null jika tidak terbaca.</summary>
        public string BiosRegion { get; private set; }

        public void LoadBios(byte[] data)
        {
            Array.Clear(_bios, 0, _bios.Length);
            Buffer.BlockCopy(data, 0, _bios, 0, Math.Min(data.Length, 0x80000));
            BiosLoaded = true;
            BiosRegion = DetectBiosRegion(data);
        }

        // String versi di ROM berbentuk "System ROM Version 2.2 12/04/95 A" (A = NA, E = EU, J = JP).
        private static string DetectBiosRegion(byte[] data)
        {
            const string marker = "System ROM Version";
            int found = -1;
            for (int i = 0; i + marker.Length < data.Length; i++)
            {
                int k = 0;
                while (k < marker.Length && data[i + k] == (byte)marker[k]) k++;
                if (k == marker.Length) found = i;
            }
            if (found < 0) return null;

            for (int i = found + marker.Length; i < data.Length && i < found + 48; i++)
            {
                if (data[i] == 0) break;
                char c = (char)data[i];
                bool lastOfString = i + 1 >= data.Length || data[i + 1] == 0 || data[i + 1] == 0x0A;
                if (lastOfString || data[i + 1] < 0x20)
                {
                    if (c == 'A') return "SCEA";
                    if (c == 'E') return "SCEE";
                    if (c == 'J') return "SCEI";
                    break;
                }
            }
            return null;
        }

        // ------------------------------------------------------------ READ

        public uint Read32(uint addr)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000) return Ram[(p & 0x1FFFFC) >> 2];
            if (p >= 0x1FC00000 && p < 0x1FC80000) return _bios[(p & 0x7FFFC) >> 2];
            return ReadOther(p, 4);
        }

        public uint Read16(uint addr)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000) return (Ram[(p & 0x1FFFFC) >> 2] >> (int)((p & 2) * 8)) & 0xFFFF;
            if (p >= 0x1FC00000 && p < 0x1FC80000) return (_bios[(p & 0x7FFFC) >> 2] >> (int)((p & 2) * 8)) & 0xFFFF;
            return ReadOther(p, 2);
        }

        public uint Read8(uint addr)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000) return (Ram[(p & 0x1FFFFC) >> 2] >> (int)((p & 3) * 8)) & 0xFF;
            if (p >= 0x1FC00000 && p < 0x1FC80000) return (_bios[(p & 0x7FFFC) >> 2] >> (int)((p & 3) * 8)) & 0xFF;
            return ReadOther(p, 1);
        }

        private static uint Extract(uint word, uint p, int size)
        {
            if (size == 4) return word;
            if (size == 2) return (word >> (int)((p & 2) * 8)) & 0xFFFF;
            return (word >> (int)((p & 3) * 8)) & 0xFF;
        }

        private static uint OpenBus(int size)
        {
            return size == 4 ? 0xFFFFFFFFu : (size == 2 ? 0xFFFFu : 0xFFu);
        }

        private uint ReadOther(uint p, int size)
        {
            if (p >= 0x1F800000 && p < 0x1F800400) return Extract(_scratch[(p & 0x3FC) >> 2], p, size);
            if (p >= 0x1F801000 && p < 0x1F802000) return ReadIo(p, size);
            if (p >= 0x1FC00000 && p < 0x1FC80000) return Extract(_bios[(p & 0x7FFFC) >> 2], p, size);
            if (p >= 0x1F000000 && p < 0x1F800000) return OpenBus(size);  // expansion 1: kosong
            if (p >= 0x1F802000 && p < 0x1F804000) return 0;               // expansion 2
            if (p == 0x1FFE0130) return _cacheControl;
            Log.Once("Read alamat tak dikenal: " + p.ToString("X8"));
            return OpenBus(size);
        }

        private uint ReadIo(uint p, int size)
        {
            uint off = p - 0x1F801000;
            int shift = (int)((p & 3) * 8);
            uint mask = size == 4 ? 0xFFFFFFFFu : (size == 2 ? 0xFFFFu : 0xFFu);

            if (off < 0x24) return (_memCtrl[off >> 2] >> shift) & mask;
            if (off >= 0x40 && off < 0x50) return Pad.Read(off, size);
            if (off == 0x60) return (_ramSize >> shift) & mask;
            if (off >= 0x70 && off < 0x78)
            {
                uint reg = off < 0x74 ? Irq.Stat : Irq.Mask;
                return (reg >> shift) & mask;
            }
            if (off >= 0x80 && off < 0xF8) return (Dma.Read(off & ~3u) >> shift) & mask;
            if (off >= 0x100 && off < 0x130) return Timers.Read(off);
            if (off >= 0x800 && off < 0x804) return CdRom.Read(off - 0x800);
            if (off >= 0x810 && off < 0x818)
            {
                uint v = off < 0x814 ? Gpu.ReadData() : Gpu.ReadStatus();
                return (v >> shift) & mask;
            }
            if (off >= 0x820 && off < 0x828)
            {
                uint v = off < 0x824 ? Mdec.ReadData() : Mdec.ReadStatus();
                return (v >> shift) & mask;
            }
            if (off >= 0xC00 && off < 0x1000) return Spu.Read(off - 0xC00, size);

            Log.Once("Read I/O tak dikenal: " + p.ToString("X8"));
            return 0;
        }

        // ----------------------------------------------------------- WRITE

        public void Write32(uint addr, uint v)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000) { Ram[(p & 0x1FFFFC) >> 2] = v; return; }
            WriteOther(p, v, 4);
        }

        public void Write16(uint addr, uint v)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000)
            {
                int sh = (int)((p & 2) * 8);
                uint m = 0xFFFFu << sh;
                int i = (int)((p & 0x1FFFFC) >> 2);
                Ram[i] = (Ram[i] & ~m) | ((v & 0xFFFF) << sh);
                return;
            }
            WriteOther(p, v, 2);
        }

        public void Write8(uint addr, uint v)
        {
            uint p = addr & 0x1FFFFFFF;
            if (p < 0x00800000)
            {
                int sh = (int)((p & 3) * 8);
                uint m = 0xFFu << sh;
                int i = (int)((p & 0x1FFFFC) >> 2);
                Ram[i] = (Ram[i] & ~m) | ((v & 0xFF) << sh);
                return;
            }
            WriteOther(p, v, 1);
        }

        private void WriteOther(uint p, uint v, int size)
        {
            if (p >= 0x1F800000 && p < 0x1F800400)
            {
                int i = (int)((p & 0x3FC) >> 2);
                _scratch[i] = Merge(_scratch[i], p, v, size);
                return;
            }
            if (p >= 0x1F801000 && p < 0x1F802000) { WriteIo(p, v, size); return; }
            if (p == 0x1FFE0130) { _cacheControl = v; return; }
            if (p >= 0x1F802000 && p < 0x1F804000) return;                  // POST / debug: abaikan
            if (p >= 0x1FC00000 && p < 0x1FC80000) return;                  // BIOS ROM
            if (p >= 0x1F000000 && p < 0x1F800000) return;
            Log.Once("Write alamat tak dikenal: " + p.ToString("X8"));
        }

        private static uint Merge(uint old, uint p, uint v, int size)
        {
            if (size == 4) return v;
            if (size == 2)
            {
                int sh = (int)((p & 2) * 8);
                return (old & ~(0xFFFFu << sh)) | ((v & 0xFFFF) << sh);
            }
            int s8 = (int)((p & 3) * 8);
            return (old & ~(0xFFu << s8)) | ((v & 0xFF) << s8);
        }

        private void WriteIo(uint p, uint v, int size)
        {
            uint off = p - 0x1F801000;

            if (off < 0x24) { int i = (int)(off >> 2); _memCtrl[i] = Merge(_memCtrl[i], p, v, size); return; }
            if (off >= 0x40 && off < 0x50) { Pad.Write(off, v, size); return; }
            if (off == 0x60) { _ramSize = v; return; }
            if (off >= 0x70 && off < 0x78)
            {
                int shift = (int)((p & 3) * 8);
                uint mask = size == 4 ? 0xFFFFFFFFu : (size == 2 ? 0xFFFFu : 0xFFu);
                uint val = (v & mask) << shift;
                if (off < 0x74)
                {
                    // I_STAT: tulis 0 = acknowledge, bit yang tidak ditulis tidak berubah
                    Irq.Stat &= val | ~(mask << shift);
                }
                else
                {
                    Irq.Mask = (Irq.Mask & ~(mask << shift)) | val;
                }
                return;
            }
            if (off >= 0x80 && off < 0xF8) { Dma.Write(off & ~3u, v); return; }
            if (off >= 0x100 && off < 0x130) { Timers.Write(off, v); return; }
            if (off >= 0x800 && off < 0x804) { CdRom.Write(off - 0x800, (byte)v); return; }
            if (off >= 0x810 && off < 0x818)
            {
                if (off < 0x814) Gpu.Gp0(v); else Gpu.Gp1(v);
                return;
            }
            if (off >= 0x820 && off < 0x828)
            {
                if (off < 0x824) Mdec.WriteData(v); else Mdec.WriteControl(v);
                return;
            }
            if (off >= 0xC00 && off < 0x1000) { Spu.Write(off - 0xC00, v, size); return; }

            Log.Once("Write I/O tak dikenal: " + p.ToString("X8") + " = " + v.ToString("X"));
        }
    }
}
