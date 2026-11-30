namespace oraISO.Emulation
{
    /// <summary>
    /// 3 root counter PS1 (0x1F801100..0x1F80112F). Versi sederhana:
    /// sync mode diabaikan, IRQ hanya mode pulse.
    /// </summary>
    public sealed class Timers
    {
        private readonly InterruptController _irq;
        private readonly int[] _counter = new int[3];
        private readonly uint[] _mode = new uint[3];
        private readonly int[] _target = new int[3];
        private readonly bool[] _irqDone = new bool[3];
        private double _dotAccum;
        private int _sys8Accum;

        public Timers(InterruptController irq)
        {
            _irq = irq;
        }

        public uint Read(uint off)
        {
            int t = (int)((off - 0x100) >> 4);
            switch (off & 0xF)
            {
                case 0x0:
                    return (uint)(_counter[t] & 0xFFFF);
                case 0x4:
                    uint m = _mode[t] | 0x400;       // bit 10 = 1 (tidak ada IRQ)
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
            switch (off & 0xF)
            {
                case 0x0:
                    _counter[t] = (int)(v & 0xFFFF);
                    break;
                case 0x4:
                    _mode[t] = v & 0x3FF;
                    _counter[t] = 0;
                    _irqDone[t] = false;
                    break;
                case 0x8:
                    _target[t] = (int)(v & 0xFFFF);
                    break;
            }
        }

        /// <param name="cycles">Jumlah clock CPU yang berlalu.</param>
        /// <param name="hblanks">Jumlah HBlank yang terjadi pada periode ini.</param>
        /// <param name="dotDivider">Pembagi dot clock (tergantung resolusi horizontal).</param>
        public void Tick(int cycles, int hblanks, int dotDivider)
        {
            for (int t = 0; t < 3; t++)
            {
                int src = (int)((_mode[t] >> 8) & 3);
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
                if (ticks > 0) Advance(t, ticks);
            }
        }

        private void Advance(int t, int ticks)
        {
            int prev = _counter[t];
            long c = prev + (long)ticks;
            int tgt = _target[t];
            bool resetOnTarget = (_mode[t] & 8) != 0;
            bool hitTarget = (prev < tgt && c >= tgt) || (resetOnTarget && c > tgt);
            bool hitMax = false;

            if (resetOnTarget)
            {
                if (c > tgt) c = tgt == 0 ? 0 : (c - tgt - 1) % (tgt + 1);
            }
            else if (c > 0xFFFF)
            {
                hitMax = true;
                c &= 0xFFFF;
            }
            _counter[t] = (int)c;

            if (hitTarget)
            {
                _mode[t] |= 0x800;
                if ((_mode[t] & 0x10) != 0) FireIrq(t);
            }
            if (hitMax)
            {
                _mode[t] |= 0x1000;
                if ((_mode[t] & 0x20) != 0) FireIrq(t);
            }
        }

        private void FireIrq(int t)
        {
            bool repeat = (_mode[t] & 0x40) != 0;
            if (_irqDone[t] && !repeat) return;
            _irq.Raise(InterruptController.Timer0 + t);
            if (!repeat) _irqDone[t] = true;
        }
    }
}
