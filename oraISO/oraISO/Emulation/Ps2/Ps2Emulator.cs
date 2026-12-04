using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using oraISO.Emulation.Cd;
using oraISO.Emulation.Cpu;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// Konsol PS2 (tahap awal): menjalankan BIOS pada CPU EE dengan hardware dasar (INTC, timer, DMAC minimal, GS register).
    /// Belum ada IOP, SIF, VU, maupun rendering GS, jadi BIOS akan berhenti menunggu IOP dan game belum bisa dijalankan.
    /// Log diagnostik berkala di oraISO.log menunjukkan sejauh mana BIOS berjalan.
    /// </summary>
    public sealed class Ps2Emulator : IConsoleCore
    {
        private const int CyclesPerInstruction = 2;
        private const int BatchInstructions = 64;
        private const int CyclesPerFrame = 4920000;             // 294.912 MHz / 59.94 Hz
        private const int VBlankStartCycles = 4430000;
        private const double CyclesPerLine = 18779;
        private const int FrameWidth = 640;
        private const int FrameHeight = 448;

        private const int DiagnosticInterval = 60;
        private const int DiagnosticMaxLines = 120;

        public readonly Ps2Bus Bus = new Ps2Bus();
        public readonly R5900 Cpu;
        public readonly IopBus IopBus;
        public readonly R3000 Iop;
        public readonly SifDma Sif;
        public readonly Gs Gs;
        public readonly GifPath Gif1, Gif2, Gif3;
        public readonly Vu Vu0, Vu1;
        public readonly Vif Vif0, Vif1;

        private DiscImage _disc;
        private string _gameId;
        private double _lineAccum;
        private int _diagLines;
        private long _frames;

        public long FrameCount { get { return _frames; } }
        public string BootStatus { get; private set; }
        public double FrameRate { get { return 59.94; } }
        public uint ProgramCounter { get { return Cpu.CurrentPc; } }

        public Ps2Emulator()
        {
            Cpu = new R5900(Bus);
            IopBus = new IopBus(Bus);
            Iop = new R3000(IopBus, new Gte());
            Iop.PRId = 0x1F;
            IopBus.Sio2.PcProvider = () => Iop.CurrentPc;
            Sif = new SifDma(Bus, IopBus);
            Gs = new Gs(Bus.GsPriv);
            Gs.SetCsr = Bus.GsSetCsr;
            Gif1 = new GifPath(Gs);
            Gif2 = new GifPath(Gs);
            Gif3 = new GifPath(Gs);
            Vu1 = new Vu(true, Gif1);
            Vu0 = new Vu(false, null);
            Vif1 = new Vif(true, Vu1, Gif2);
            Vif0 = new Vif(false, Vu0, null);
            Bus.GifSink = Gif3;
            Bus.Vif0Sink = Vif0;
            Bus.Vif1Sink = Vif1;
            Bus.Vu0 = Vu0;
            Bus.Vu1 = Vu1;
            Bus.Sif = Sif;
            IopBus.Sif = Sif;
            BootStatus = "PS2: belum mulai";
        }

        public void Dispose()
        {
            if (_disc != null) _disc.Dispose();
            _disc = null;
        }

        public void LoadBios(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length != 0x400000)
                throw new InvalidDataException("BIOS PS2 harus 4 MB (4194304 byte), ukuran file ini " + data.Length + " byte.");
            Bus.LoadBios(data);
        }

        public void InsertDisc(string path)
        {
            _disc = DiscImage.Open(path);
            IopBus.Cdvd.InsertDisc(_disc);
            _gameId = null;
            try
            {
                byte[] cnf = Iso9660.ReadFile(_disc, "SYSTEM.CNF");
                if (cnf != null)
                {
                    Match m = Regex.Match(Encoding.ASCII.GetString(cnf), @"BOOT2\s*=\s*cdrom0:\\?([^;\s]+)", RegexOptions.IgnoreCase);
                    if (m.Success) _gameId = m.Groups[1].Value;
                }
            }
            catch (Exception ex)
            {
                Log.Write("PS2: gagal membaca SYSTEM.CNF: " + ex.Message);
            }
            Log.Write("PS2: disc " + path + " ID game=" + (_gameId ?? "(tidak terbaca)"));
        }

        public void Reset()
        {
            Bus.ResetHardware();
            IopBus.Reset();
            Sif.Reset();
            Gs.Reset();
            Gif1.Reset(); Gif2.Reset(); Gif3.Reset();
            Vu0.Reset(); Vu1.Reset();
            Vif0.Reset(); Vif1.Reset();
            Cpu.Reset();
            Iop.Reset();
            _lineAccum = 0;
            _frames = 0;
            _diagLines = 0;
            BootStatus = "PS2: menjalankan BIOS (EE)" + (_gameId != null ? "  |  disc: " + _gameId : "");
        }

        public void SetButton(int bit, bool down)
        {
            if (bit < 0 || bit > 15) return;
            int mask = IopBus.Sio2.PadMask;
            IopBus.Sio2.PadMask = down ? mask | (1 << bit) : mask & ~(1 << bit);
        }

        /// <summary>Jalankan (dengan timer dan interupsi) sampai PC mencapai alamat tertentu. Untuk debugging.</summary>
        public bool RunUntilPc(uint pc, long maxInstructions)
        {
            long n = 0;
            while (n < maxInstructions)
            {
                for (int i = 0; i < BatchInstructions; i++)
                {
                    if (Cpu.Pc == pc) return true;
                    Cpu.Step();
                }
                n += BatchInstructions;
                AdvanceHardware(BatchInstructions * CyclesPerInstruction);
            }
            return false;
        }

        private void AdvanceHardware(int batchCycles)
        {
            // IOP berjalan 8x lebih lambat dari EE
            int iopCycles = batchCycles / 8;
            for (int i = 0; i < iopCycles; i++) Iop.Step();
            IopBus.Tick(iopCycles);

            int hblanks = 0;
            _lineAccum += batchCycles;
            while (_lineAccum >= CyclesPerLine) { _lineAccum -= CyclesPerLine; hblanks++; }
            Bus.Tick(batchCycles, hblanks);
        }

        public void RunFrame()
        {
            int cycles = 0;
            bool vblank = false;
            while (cycles < CyclesPerFrame)
            {
                for (int i = 0; i < BatchInstructions; i++) Cpu.Step();
                int batchCycles = BatchInstructions * CyclesPerInstruction;
                cycles += batchCycles;
                AdvanceHardware(batchCycles);

                if (!vblank && cycles >= VBlankStartCycles)
                {
                    vblank = true;
                    Bus.VBlankStart();
                    IopBus.Raise(0);                // VBLANK_START IOP
                }
            }
            Bus.VBlankEnd();
            IopBus.Raise(11);                   // VBLANK_END (EVBLANK) IOP

            _frames++;
            if (_frames % DiagnosticInterval == 0 && _diagLines < DiagnosticMaxLines) WriteDiagnostic();
        }

        public void CopyFrame(int[] pixels, out int width, out int height)
        {
            Gs.Compose(pixels, out width, out height);
        }

        // ------------------------------------------------------------ diagnostik

        private void WriteDiagnostic()
        {
            _diagLines++;
            var hot = new System.Collections.Generic.List<string>();
            for (int n = 0; n < 4; n++)
            {
                int best = -1;
                int bestCount = 0;
                for (int k = 0; k < Bus.IoReadHist.Length; k++)
                {
                    if (Bus.IoReadHist[k] > bestCount) { bestCount = Bus.IoReadHist[k]; best = k; }
                }
                if (best < 0) break;
                hot.Add((0x10000000u + (uint)best * 4).ToString("X8") + " x" + bestCount);
                Bus.IoReadHist[best] = 0;
            }
            Array.Clear(Bus.IoReadHist, 0, Bus.IoReadHist.Length);

            string disc = _gameId != null ? "  |  disc: " + _gameId : "";
            if (Sif.Sif1Transfers > 20)
                BootStatus = "PS2: BIOS memuat modul IOP lewat SIF (" + Sif.Sif1Transfers + " paket); CDVD, GS, dan VU1 belum ada, game belum bisa jalan" + disc;
            else if (hot.Count > 0 && hot[0].StartsWith("1000F2"))
                BootStatus = "PS2: BIOS (EE) menunggu IOP via SIF" + disc;
            else if (hot.Count > 0)
                BootStatus = "PS2: BIOS (EE) berjalan, polling " + hot[0] + disc;
            Log.Write("[ps2] f=" + _frames + " pc=" + Cpu.CurrentPc.ToString("X8") + " sr=" + Cpu.Status.ToString("X8") +
                      " cause=" + Cpu.Cause.ToString("X8") + " instr=" + Cpu.InstructionCount +
                      " intc=" + Bus.IntcStat.ToString("X4") + "/" + Bus.IntcMask.ToString("X4") +
                      " dmac=" + Bus.DStat.ToString("X8"));
            Log.Write("[ps2]   io polling: " + (hot.Count == 0 ? "(tidak ada)" : string.Join(", ", hot.ToArray())) +
                      "  gif=" + Bus.GifQuadwords + "qw vif=" + Bus.VifQuadwords + "qw unmapped=" + Bus.UnmappedAccess);
            var iopHot = new System.Collections.Generic.List<string>();
            for (int n = 0; n < 4; n++)
            {
                int best = -1;
                int bestCount = 0;
                for (int k = 0; k < IopBus.HwReadHist.Length; k++)
                {
                    if (IopBus.HwReadHist[k] > bestCount) { bestCount = IopBus.HwReadHist[k]; best = k; }
                }
                if (best < 0) break;
                iopHot.Add((0x1F801000u + (uint)best * 4).ToString("X8") + " x" + bestCount);
                IopBus.HwReadHist[best] = 0;
            }
            Array.Clear(IopBus.HwReadHist, 0, IopBus.HwReadHist.Length);
            Log.Write("[iop] pc=" + Iop.CurrentPc.ToString("X8") + " sr=" + Iop.Sr.ToString("X8") +
                      " istat=" + IopBus.IStat.ToString("X8") + " imask=" + IopBus.IMask.ToString("X8") + " ictrl=" + IopBus.ICtrl +
                      " | sif msflg=" + Bus.SifMsflg.ToString("X8") + " smflg=" + Bus.SifSmflg.ToString("X8") +
                      " ctrl=" + Bus.SifCtrl.ToString("X8") + " mscom=" + Bus.SifMscom.ToString("X8") + " smcom=" + Bus.SifSmcom.ToString("X8"));
            Log.Write("[iop]   hw polling: " + (iopHot.Count == 0 ? "(tidak ada)" : string.Join(", ", iopHot.ToArray())) +
                      "  dma runs=" + string.Join(",", Array.ConvertAll(IopBus.DmaRuns, x => x.ToString())) + " unmapped=" + IopBus.UnmappedAccess);
            Log.Flush();
        }
    }
}
