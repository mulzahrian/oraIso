namespace oraISO.Emulation.Peripherals
{
    /// <summary>
    /// SPU stub: register hanya disimpan/dibaca balik supaya BIOS dan game tidak hang
    /// saat menunggu status. Belum ada suara.
    /// </summary>
    public sealed class Spu
    {
        private readonly ushort[] _regs = new ushort[0x200];   // 0x400 byte

        public uint Read(uint off, int size)
        {
            uint o = off & 0x3FE;
            uint lo = ReadReg(o);
            if (size == 4) return lo | (ReadReg((o + 2) & 0x3FE) << 16);
            return lo;
        }

        private uint ReadReg(uint o)
        {
            if (o == 0x1AE) return (uint)(_regs[0x1AA >> 1] & 0x3F);   // SPUSTAT mengikuti SPUCNT
            return _regs[o >> 1];
        }

        public void Write(uint off, uint v, int size)
        {
            uint o = off & 0x3FE;
            _regs[o >> 1] = (ushort)v;
            if (size == 4) _regs[((o + 2) & 0x3FE) >> 1] = (ushort)(v >> 16);
        }
    }
}
