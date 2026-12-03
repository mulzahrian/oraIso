namespace oraISO.Emulation
{
    /// <summary>
    /// DMA PS1 (0x1F801080..0x1F8010F4). Transfer dilakukan instan saat channel dipicu.
    /// Channel: 0 MDEC-in, 1 MDEC-out, 2 GPU, 3 CD-ROM, 4 SPU, 5 PIO, 6 OTC.
    /// </summary>
    public sealed class Dma
    {
        private readonly Bus _bus;
        private readonly uint[] _madr = new uint[7];
        private readonly uint[] _bcr = new uint[7];
        private readonly uint[] _chcr = new uint[7];
        private uint _dpcr = 0x07654321;
        private uint _dicr;
        private bool _masterPrev;

        public Dma(Bus bus)
        {
            _bus = bus;
        }

        public uint Read(uint off)
        {
            if (off < 0xF0)
            {
                int ch = (int)((off - 0x80) >> 4);
                switch (off & 0xF)
                {
                    case 0x0: return _madr[ch];
                    case 0x4: return _bcr[ch];
                    case 0x8: return _chcr[ch];
                    default: return 0;
                }
            }
            if (off == 0xF0) return _dpcr;
            if (off == 0xF4) return _dicr | (MasterFlag() ? 0x80000000u : 0u);
            return 0;
        }

        public void Write(uint off, uint v)
        {
            if (off < 0xF0)
            {
                int ch = (int)((off - 0x80) >> 4);
                switch (off & 0xF)
                {
                    case 0x0:
                        _madr[ch] = v & 0xFFFFFF;
                        break;
                    case 0x4:
                        _bcr[ch] = v;
                        break;
                    case 0x8:
                        _chcr[ch] = ch == 6 ? ((v & 0x51000000u) | 2u) : v;
                        if ((_chcr[ch] & 0x01000000) != 0) Run(ch);
                        break;
                }
                return;
            }
            if (off == 0xF0)
            {
                _dpcr = v;
            }
            else if (off == 0xF4)
            {
                // bit 24-30 = flag, ditulis 1 untuk clear
                _dicr = (v & 0x00FF803Fu) | (_dicr & 0x7F000000u & ~(v & 0x7F000000u));
                UpdateIrq();
            }
        }

        private bool MasterFlag()
        {
            bool force = (_dicr & (1u << 15)) != 0;
            bool enable = (_dicr & (1u << 23)) != 0;
            uint en = (_dicr >> 16) & 0x7F;
            uint fl = (_dicr >> 24) & 0x7F;
            return force || (enable && (en & fl) != 0);
        }

        private void UpdateIrq()
        {
            bool master = MasterFlag();
            if (master && !_masterPrev) _bus.Irq.Raise(InterruptController.Dma);
            _masterPrev = master;
        }

        private void Complete(int ch)
        {
            if (((_dicr >> (16 + ch)) & 1) != 0) _dicr |= 1u << (24 + ch);
            UpdateIrq();
        }

        private uint ReadRam(uint addr)
        {
            return _bus.Ram[(addr & 0x1FFFFC) >> 2];
        }

        private void WriteRam(uint addr, uint value)
        {
            _bus.Ram[(addr & 0x1FFFFC) >> 2] = value;
        }

        private void Run(int ch)
        {
            uint chcr = _chcr[ch];
            int sync = (int)((chcr >> 9) & 3);
            if (sync == 0 && (chcr & 0x10000000) == 0) return;   // menunggu trigger manual

            bool fromRam = (chcr & 1) != 0;
            uint step = (chcr & 2) != 0 ? 0xFFFFFFFCu : 4u;
            uint addr = _madr[ch] & 0x1FFFFC;
            uint bcr = _bcr[ch];

            int words;
            if (sync == 0)
            {
                words = (int)(bcr & 0xFFFF);
                if (words == 0) words = 0x10000;
            }
            else
            {
                words = (int)((bcr & 0xFFFF) * (bcr >> 16));
            }

            switch (ch)
            {
                case 2: // GPU
                    if (sync == 2)
                    {
                        RunLinkedList(addr);
                    }
                    else if (fromRam)
                    {
                        for (int i = 0; i < words; i++)
                        {
                            _bus.Gpu.Gp0(ReadRam(addr));
                            addr = (addr + step) & 0x1FFFFC;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < words; i++)
                        {
                            WriteRam(addr, _bus.Gpu.ReadData());
                            addr = (addr + step) & 0x1FFFFC;
                        }
                    }
                    break;

                case 3: // CD-ROM -> RAM
                    for (int i = 0; i < words; i++)
                    {
                        WriteRam(addr, _bus.CdRom.ReadDataWord());
                        addr = (addr + step) & 0x1FFFFC;
                    }
                    break;

                case 6: // OTC: bangun ordering table kosong (linked list mundur)
                    for (int i = 0; i < words; i++)
                    {
                        uint value = (i == words - 1) ? 0x00FFFFFFu : ((addr - 4) & 0x1FFFFF);
                        WriteRam(addr, value);
                        addr = (addr - 4) & 0x1FFFFC;
                    }
                    break;

                case 0: // MDEC input: RAM -> MDEC
                    for (int i = 0; i < words; i++)
                    {
                        _bus.Mdec.WriteDmaWord(ReadRam(addr));
                        addr = (addr + step) & 0x1FFFFC;
                    }
                    break;

                case 1: // MDEC output: MDEC -> RAM
                    for (int i = 0; i < words; i++)
                    {
                        WriteRam(addr, _bus.Mdec.ReadData());
                        addr = (addr + step) & 0x1FFFFC;
                    }
                    break;

                case 5:
                default:
                    break;

                case 4: // SPU: RAM -> SPU atau SPU -> RAM
                    for (int i = 0; i < words; i++)
                    {
                        if (fromRam) _bus.Spu.WriteDmaWord(ReadRam(addr));
                        else WriteRam(addr, _bus.Spu.ReadDmaWord());
                        addr = (addr + step) & 0x1FFFFC;
                    }
                    break;
            }

            _madr[ch] = addr;
            _chcr[ch] &= ~0x11000000u;
            Complete(ch);
        }

        private void RunLinkedList(uint addr)
        {
            uint a = addr & 0x1FFFFC;
            for (int guard = 0; guard < 0x40000; guard++)
            {
                uint header = ReadRam(a);
                int n = (int)(header >> 24);
                for (int i = 1; i <= n; i++)
                    _bus.Gpu.Gp0(ReadRam(a + (uint)(i * 4)));
                if ((header & 0x800000) != 0) break;
                a = header & 0x1FFFFC;
            }
        }
    }
}
