namespace oraISO.Emulation.Peripherals
{
    /// <summary>
    /// MDEC stub (decoder video FMV belum diimplementasi). Status dikembalikan "kosong"
    /// supaya game tidak menunggu selamanya di register ini.
    /// </summary>
    public sealed class Mdec
    {
        public uint ReadData()
        {
            return 0;
        }

        public uint ReadStatus()
        {
            return 0x80040000;   // data-out FIFO kosong, tidak busy
        }

        public void WriteData(uint value)
        {
        }

        public void WriteControl(uint value)
        {
        }
    }
}
