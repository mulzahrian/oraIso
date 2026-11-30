namespace oraISO.Emulation
{
    /// <summary>I_STAT (0x1F801070) dan I_MASK (0x1F801074).</summary>
    public sealed class InterruptController
    {
        public const int VBlank = 0;
        public const int Gpu = 1;
        public const int CdRom = 2;
        public const int Dma = 3;
        public const int Timer0 = 4;
        public const int Timer1 = 5;
        public const int Timer2 = 6;
        public const int Pad = 7;
        public const int Spu = 9;

        public uint Stat;
        public uint Mask;

        public bool Pending
        {
            get { return (Stat & Mask) != 0; }
        }

        public void Raise(int line)
        {
            Stat |= 1u << line;
        }

        public void Reset()
        {
            Stat = 0;
            Mask = 0;
        }
    }
}
