using System;

namespace oraISO.Emulation
{
    /// <summary>Antarmuka minimal yang dipakai UI untuk menjalankan konsol apa pun (PS1 atau PS2).</summary>
    public interface IConsoleCore : IDisposable
    {
        double FrameRate { get; }
        string BootStatus { get; }
        uint ProgramCounter { get; }
        void RunFrame();
        void CopyFrame(int[] pixels, out int width, out int height);
        void SetButton(int bit, bool down);
    }
}
