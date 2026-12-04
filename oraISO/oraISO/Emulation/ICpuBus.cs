namespace oraISO.Emulation
{
    /// <summary>Bus memori yang dipakai interpreter R3000 (PS1 maupun IOP PS2).</summary>
    public interface ICpuBus
    {
        bool IrqPending { get; }
        uint Read8(uint addr);
        uint Read16(uint addr);
        uint Read32(uint addr);
        void Write8(uint addr, uint value);
        void Write16(uint addr, uint value);
        void Write32(uint addr, uint value);
    }
}
