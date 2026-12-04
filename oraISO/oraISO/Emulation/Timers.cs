namespace oraISO.Emulation
{
    /// <summary>
    /// 3 root counter PS1 (0x1F801100..0x1F80112F). Mendukung sumber clock (sysclk, dot clock,
    /// hblank, sysclk/8), mode sync (hblank untuk timer 0, vblank untuk timer 1, stop untuk timer 2),
    /// reset di target/0xFFFF, IRQ pulse/toggle, one-shot/repeat, serta flag "reached" bit 11/12.
    /// </summary>
    public sealed class Timers
    {
        private readonly InterruptController _irq;
        private readonly int[] _counter = new int[3];
        private readonly uint[] _mode = new uint[3];
        private readonly int[] _target = new int[3];
        private readonly bool[] _irqDone = new bool[3];
        private readonly bool[] _bit10 = { true, true, true };   // bit 10 mode: 1 = tidak ada IRQ
        private readonly bool[] _syncWait = new bool[3];         // sync mode 3: tunggu event pertama
        private double _dotAccum;
        private int _sys8Accum;

        public Timers(InterruptController irq)
        {
            _irq = irq;
        }

        public uint Read(uint off)
        {
            int t = (int)((off - 0x100) >> 4);
            if (t > 2) return 0;
            switch (off & 0xF)
            {
                case 0x0:
                    return (uint)(_counter[t] & 0xFFFF);
                case 0x4:
                    uint m = (_mode[t] & ~0x400u) | (_bit10[t] ? 0x400u : 0u);
                    _mode[t] &= ~0x1800u;            // bit 11/12 ke-reset setelah dibaca
                    return m;
                case 0x8:
                    return (uint)(_target[t] & 0xFFFF);
                default:
                    return 0;
            }
        }

        public void Write(uint off, uint v)
        {
            int t = (int)((off - 0x100) >> 4);
            if (t > 2) return;
            switch (off & 0xF)
            {
                case 0x0:
                    _counter[t] = (int)(v & 0xFFFF);
                    break;
                case 0x4:
                    _mode[t] = v & 0x3FF;
                    _counter[t] = 0;
                    _irqDone[t] = false;
                    _bit10[t] = true;
                    // sync mode 3 (timer 0/1) menunggu event blank pertama
                    _syncWait[t] = t < 2 && (_mode[t] & 1) != 0 && ((_mode[t] >> 1) & 3) == 3;
                    break;
                case 0x8:
                    _target[t] = (int)(v & 0xFFFF);
                    break;
            }
        }

        /// <param name="cycles">Jumlah clock CPU yang berlalu.</param>
        /// <param name="hblanks">Jumlah HBlank yang terjadi pada periode ini.</param>
        /// <param name="dotDivider">Pembagi dot clock (tergantung resolusi horizontal).</param>
        /// <param name="vblankStart">True jika VBlank dimulai pada periode ini.</param>
        /// <param name="inVBlank">True jika saat ini berada di VBlank.</param>
        public void Tick(int cycles, int hblanks, int dotDivider, bool vblankStart, bool inVBlank)
        {
            for (int t = 0; t < 3; t++)
            {
                uint mode = _mode[t];
                int src = (int)((mode >> 8) & 3);
                bool sync = (mode & 1) != 0;
                int syncMode = (int)((mode >> 1) & 3);

                int ticks;
                if (t == 0)
                {
                    if (src == 1 || src == 3)
                    {
                        _dotAccum += cycles * 11.0 / 7.0 / dotDivider;
                        ticks = (int)_dotAccum;
                        _dotAccum -= ticks;
                    }
                    else ticks = cycles;
                }
                else if (t == 1)
                {
                    ticks = (src == 1 || src == 3) ? hblanks : cycles;
                }
                else
                {
                    if (src == 2 || src == 3)
                    {
                        _sys8Accum += cycles;
                        ticks = _sys8Accum >> 3;
                        _sys8Accum &= 7;
                    }
                    else ticks = cycles;
                }

                if (sync)
                {
                    if (t == 2)
                    {
                        // mode 0 dan 3: counter berhenti
                        if (syncMode == 0 || syncMode == 3) ticks = 0;
                    }
                    else
                    {
                        bool gateEvent = t == 0 ? hblanks > 0 : vblankStart;
                        bool inGate = t == 0 ? false : inVBlank;   // hblank terlalu pendek untuk dimodelkan
                        switch (syncMode)
                        {
                            case 0: // pause saat blank
                                if (inGate) ticks = 0;
                                break;
                            case 1: // reset counter di awal blank
                                if (gateEvent) _counter[t] = 0;
                                break;
                            case 2: // reset di awal blank, hanya jalan saat blank
                                if (gateEvent) _counter[t] = 0;
                                if (!inGate) ticks = 0;
                                break;
                            default: // 3: pause sampai blank pertama, lalu jalan bebas
                                if (_syncWait[t])
                                {
                                    if (gateEvent) _syncWait[t] = false;
                                    else ticks = 0;
                                }
                                break;
                        }
                    }
                }

                if (ticks > 0) Advance(t, ticks);
            }
        }

        private void Advance(int t, int ticks)
        {
            int tgt = _target[t];
            bool resetOnTarget = (_mode[t] & 8) != 0;
            int remaining = ticks;

            while (remaining > 0)
            {
                int c = _counter[t];

                // satu tick lagi akan membuat counter wrap ke 0
                if (c >= 0xFFFF || (resetOnTarget && c == tgt))
                {
                    _counter[t] = 0;
                    remaining--;
                    if (tgt == 0) TargetEvent(t);
                    continue;
                }

                int stop = c < tgt ? tgt : 0xFFFF;
                int dist = stop - c;
                if (remaining < dist)
                {
                    _counter[t] = c + remaining;
                    break;
                }

                remaining -= dist;
                _counter[t] = stop;
                if (stop == tgt) TargetEvent(t);
                if (stop == 0xFFFF) MaxEvent(t);
            }
        }

        private void TargetEvent(int t)
        {
            _mode[t] |= 0x800;
            if ((_mode[t] & 0x10) != 0) FireIrq(t);
        }

        private void MaxEvent(int t)
        {
            _mode[t] |= 0x1000;
            if ((_mode[t] & 0x20) != 0) FireIrq(t);
        }

        private void FireIrq(int t)
        {
            bool repeat = (_mode[t] & 0x40) != 0;
            bool toggle = (_mode[t] & 0x80) != 0;
            if (_irqDone[t] && !repeat) return;

            if (toggle)
            {
                _bit10[t] = !_bit10[t];
                if (_bit10[t]) return;       // IRQ hanya saat garis turun ke 0
            }
            _irq.Raise(InterruptController.Timer0 + t);
            if (!repeat) _irqDone[t] = true;
        }
    }
}
