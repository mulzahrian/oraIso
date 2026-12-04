using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using oraISO.Emulation.Cd;
using oraISO.Emulation.Cpu;
using oraISO.Emulation.Graphics;
using oraISO.Emulation.Peripherals;
using oraISO.Infrastructure;

namespace oraISO.Emulation
{
    /// <summary>
    /// Menyatukan semua komponen: CPU, bus, GPU, DMA, CD-ROM, timer, pad.
    /// RunFrame() menjalankan emulasi sekitar satu frame video (263 scanline).
    /// </summary>
    public sealed class Emulator : IConsoleCore
    {
        private const int CyclesPerInstruction = 2;
        private const int BatchInstructions = 64;
        private const int CyclesPerLine = 2148;
        private const int LinesPerFrame = 263;
        private const int VBlankLine = 240;
        private const int CyclesPerLinePal = 2157;
        private const int LinesPerFramePal = 314;
        private const int VBlankLinePal = 288;
        private const uint ShellEntry = 0x80030000;

        public readonly Bus Bus = new Bus();
        public readonly R3000 Cpu;
        public readonly Gpu Gpu;
        public readonly Pad Pad;

        private DiscImage _disc;
        private int _lineAccum;
        private int _line;
        private bool _bootHook;

        public bool FastBoot = true;
        public long FrameCount { get; private set; }
        public string BootStatus { get; private set; }

        public void Dispose()
        {
            Pad.Card.Flush();
            Bus.Spu.Dispose();
            if (_disc != null) _disc.Dispose();
            _disc = null;
        }

        public Emulator()
        {
            var irq = new InterruptController();
            Bus.Irq = irq;
            Bus.Gpu = Gpu = new Gpu(irq);
            Bus.Dma = new Dma(Bus);
            Bus.Spu = new Spu(irq);
            Bus.CdRom = new CdRom(irq, Bus.Spu);
            Bus.Timers = new Timers(irq);
            Bus.Pad = Pad = new Pad(irq);
            Pad.Card.Attach(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "memcard1.mcr"));
            Bus.Mdec = new Mdec();
            Cpu = new R3000(Bus, new Gte());
            BootStatus = "Belum mulai";
        }

        public void LoadBios(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length != 0x80000)
                throw new InvalidDataException("File BIOS harus 512 KB (524288 byte), ukuran file ini " + data.Length + " byte.");
            Bus.LoadBios(data);
        }

        public void InsertDisc(string path)
        {
            _disc = DiscImage.Open(path);
            // Region yang dilaporkan GetID mengikuti BIOS, bukan disc, supaya disc dari region mana pun
            // lolos pemeriksaan lisensi BIOS (disc PAL/JP di BIOS NA tidak lagi berhenti di layar lisensi).
            string region = Bus.BiosRegion;
            if (region == null)
            {
                region = "SCEA";
                try
                {
                    string boot = FindBootFile(_disc);
                    if (boot != null) region = RegionFromBootName(boot);
                }
                catch (Exception ex)
                {
                    Log.Write("Gagal deteksi region: " + ex.Message);
                }
            }
            Bus.CdRom.Insert(_disc, region);
        }

        /// <summary>Frame rate target video saat ini (PAL 50 Hz, NTSC 59.94 Hz).</summary>
        public double FrameRate
        {
            get { return Gpu.IsPal ? 50.0 : 59.94; }
        }

        public uint ProgramCounter
        {
            get { return Cpu.Pc; }
        }

        public void CopyFrame(int[] pixels, out int width, out int height)
        {
            Gpu.CopyFrame(pixels, out width, out height);
        }

        public void SetButton(int bit, bool down)
        {
            Pad.SetButton(bit, down);
        }

        public void Reset()
        {
            Cpu.Reset();
            Bus.Irq.Reset();
            _line = 0;
            _lineAccum = 0;
            FrameCount = 0;
            _bootHook = FastBoot && _disc != null;
            BootStatus = _bootHook ? "Menjalankan BIOS (menunggu shell)..." : "Boot BIOS normal";
        }

        // ------------------------------------------------------------ main loop

        public void RunFrame()
        {
            bool frameDone = false;
            while (!frameDone)
            {
                for (int i = 0; i < BatchInstructions; i++)
                {
                    if (_bootHook && Cpu.Pc == ShellEntry)
                    {
                        _bootHook = false;
                        SideLoadGame();
                    }
                    Cpu.Step();
                }
                frameDone = AdvanceTime(BatchInstructions * CyclesPerInstruction);
            }
            FrameCount++;
            if (FrameCount % 300 == 0) Pad.Card.Flush();
            if (FrameCount % DiagnosticInterval == 0 && _diagLines < DiagnosticMaxLines) WriteDiagnostic();
        }

        // ------------------------------------------------------------ diagnostik

        private const int DiagnosticInterval = 120;     // ~2 detik
        private const int DiagnosticMaxLines = 150;     // ~5 menit pertama
        private int _diagLines;

        /// <summary>Tulis ringkasan aktivitas hardware ke oraISO.log untuk membantu mencari penyebab layar hitam / macet.</summary>
        private void WriteDiagnostic()
        {
            _diagLines++;
            var d = Bus.Dma;
            string dma = "";
            for (int ch = 0; ch < 7; ch++)
                if (d.StatRuns[ch] > 0) dma += " ch" + ch + "=" + d.StatRuns[ch] + "x/" + d.StatWords[ch] + "w";
            var g = Gpu;
            var m = Bus.Mdec;
            var c = Bus.CdRom;
            Log.Write("[diag] f=" + FrameCount + " pc=" + Cpu.Pc.ToString("X8") + " sr=" + Cpu.Sr.ToString("X8") +
                      " istat=" + Bus.Irq.Stat.ToString("X3") + " imask=" + Bus.Irq.Mask.ToString("X3"));
            Log.Write("[diag]   gpu: poly=" + g.StatPoly + " rect=" + g.StatRect + " line=" + g.StatLine + " fill=" + g.StatFill +
                      " copy=" + g.StatCopy + " upload=" + g.StatUpload + " " + g.DescribeState());
            Log.Write("[diag]   dma:" + (dma.Length == 0 ? " (tidak ada)" : dma) + " " + d.DescribeState());
            Log.Write("[diag]   mdec: cmd=" + m.StatDecodeCommands + " in=" + m.StatInWords + " mb=" + m.StatMacroblocks +
                      " out=" + m.StatOutWords + " emptyReads=" + m.StatEmptyReads + " " + m.DescribeState());
            Log.Write("[diag]   cd: cmds=" + c.StatCommands + " int1=" + c.StatInt1 + " bfrd=" + c.StatBfrd +
                      " xa=" + c.StatXaSectors + " xaFiltered=" + c.StatXaFiltered + " " + c.DescribeState());
            g.ResetStats();
            m.ResetStats();
            d.ResetStats();
            c.ResetStats();
            Log.Flush();
        }

        private bool AdvanceTime(int cycles)
        {
            bool frameDone = false;
            bool vblankStart = false;
            int hblanks = 0;

            // video mode PAL (GP1 08h bit 3): 314 baris @ 50 Hz, NTSC: 263 baris @ 59.94 Hz
            bool pal = Gpu.IsPal;
            int cyclesPerLine = pal ? CyclesPerLinePal : CyclesPerLine;
            int linesPerFrame = pal ? LinesPerFramePal : LinesPerFrame;
            int vblankLine = pal ? VBlankLinePal : VBlankLine;

            _lineAccum += cycles;
            while (_lineAccum >= cyclesPerLine)
            {
                _lineAccum -= cyclesPerLine;
                hblanks++;
                _line++;
                if (_line == vblankLine)
                {
                    vblankStart = true;
                    Bus.Irq.Raise(InterruptController.VBlank);
                }
                if (_line >= linesPerFrame)
                {
                    _line = 0;
                    Gpu.EndFrame();
                    frameDone = true;
                }
                Gpu.SetScanline(_line);
            }

            Bus.Timers.Tick(cycles, hblanks, Gpu.DotDivider, vblankStart, _line >= vblankLine);
            Bus.Dma.Tick(cycles);
            Bus.CdRom.Tick(cycles);
            Bus.Spu.Tick(cycles);
            Pad.Tick(cycles);
            return frameDone;
        }

        // ------------------------------------------------------------ side-load game

        private static string FindBootFile(DiscImage disc)
        {
            byte[] cnf = Iso9660.ReadFile(disc, "SYSTEM.CNF");
            if (cnf == null) return null;
            string text = Encoding.ASCII.GetString(cnf);
            Match m = Regex.Match(text, @"BOOT\s*=\s*cdrom:\\?([^;\s]+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string RegionFromBootName(string boot)
        {
            string n = boot.Replace('\\', '/');
            int slash = n.LastIndexOf('/');
            if (slash >= 0) n = n.Substring(slash + 1);
            n = n.ToUpperInvariant();
            if (n.StartsWith("SLES") || n.StartsWith("SCES") || n.StartsWith("SCED") || n.StartsWith("SLED")) return "SCEE";
            if (n.StartsWith("SLPS") || n.StartsWith("SLPM") || n.StartsWith("SCPS") || n.StartsWith("SCPM")) return "SCEI";
            return "SCEA";
        }

        private void SideLoadGame()
        {
            try
            {
                string boot = FindBootFile(_disc);
                if (boot == null)
                {
                    Log.Write("SYSTEM.CNF / BOOT tidak ditemukan, coba PSX.EXE");
                    boot = "PSX.EXE";
                }
                byte[] exe = Iso9660.ReadFile(_disc, boot);
                if (exe == null)
                {
                    BootStatus = "Gagal: file boot '" + boot + "' tidak ada di disc";
                    Log.Write(BootStatus);
                    return;
                }
                LoadExe(exe);
                BootStatus = "Game dimuat: " + boot;
                Log.Write(BootStatus + " PC=" + Cpu.Pc.ToString("X8"));
            }
            catch (Exception ex)
            {
                BootStatus = "Gagal side-load: " + ex.Message;
                Log.Write(ex.ToString());
            }
        }

        private void LoadExe(byte[] exe)
        {
            if (exe.Length < 0x800 || Encoding.ASCII.GetString(exe, 0, 8) != "PS-X EXE")
                throw new InvalidDataException("Bukan file PS-X EXE");

            uint pc = BitConverter.ToUInt32(exe, 0x10);
            uint gp = BitConverter.ToUInt32(exe, 0x14);
            uint dest = BitConverter.ToUInt32(exe, 0x18);
            uint size = BitConverter.ToUInt32(exe, 0x1C);
            uint sp = BitConverter.ToUInt32(exe, 0x30);
            uint spOff = BitConverter.ToUInt32(exe, 0x34);

            int count = (int)Math.Min(size, (uint)(exe.Length - 0x800));
            uint addr = dest & 0x1FFFFF;
            for (int i = 0; i < count; i++)
            {
                uint a = (addr + (uint)i) & 0x1FFFFF;
                int word = (int)(a >> 2);
                int shift = (int)((a & 3) * 8);
                Bus.Ram[word] = (Bus.Ram[word] & ~(0xFFu << shift)) | ((uint)exe[0x800 + i] << shift);
            }

            Cpu.R[28] = gp;
            uint stack = sp != 0 ? sp + spOff : 0x801FFF00;
            Cpu.R[29] = stack;
            Cpu.R[30] = stack;
            Cpu.R[4] = 1;
            Cpu.R[5] = 0;
            Cpu.JumpTo(pc);
        }
    }
}
