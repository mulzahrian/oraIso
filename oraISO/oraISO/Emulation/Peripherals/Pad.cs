namespace oraISO.Emulation.Peripherals
{
    /// <summary>
    /// SIO0 (0x1F801040..) dengan satu digital pad di port 1.
    /// Bit tombol (aktif-low, 0 = ditekan):
    /// 0 Select, 3 Start, 4 Up, 5 Right, 6 Down, 7 Left, 8 L2, 9 R2, 10 L1, 11 R1,
    /// 12 Triangle, 13 Circle, 14 Cross, 15 Square.
    /// </summary>
    public sealed class Pad
    {
        private readonly InterruptController _irq;
        private int _buttons = 0xFFFF;
        private int _state;
        private byte _rx = 0xFF;
        private bool _rxReady;
        private bool _irqFlag;
        private bool _ack;
        private int _ackPulse;
        private uint _mode;
        private uint _ctrl;
        private uint _baud;
        private int _ackTimer;

        public Pad(InterruptController irq)
        {
            _irq = irq;
        }

        public void SetButton(int bit, bool pressed)
        {
            if (pressed) _buttons &= ~(1 << bit);
            else _buttons |= (1 << bit);
        }

        public uint Read(uint off, int size)
        {
            switch (off)
            {
                case 0x40:
                    uint v = _rx;
                    _rxReady = false;
                    return v;
                case 0x44:
                    return 0x5u | (_rxReady ? 0x2u : 0u) | (_ack ? 0x80u : 0u) | (_irqFlag ? 0x200u : 0u);
                case 0x48: return _mode;
                case 0x4A: return _ctrl;
                case 0x4E: return _baud;
                default: return 0;
            }
        }

        public void Write(uint off, uint v, int size)
        {
            switch (off)
            {
                case 0x40:
                    Transmit((byte)v);
                    break;
                case 0x48:
                    _mode = v & 0xFFFF;
                    break;
                case 0x4A:
                    _ctrl = v & 0xFFFF;
                    if ((_ctrl & 0x40) != 0)         // reset
                    {
                        _state = 0;
                        _rxReady = false;
                        _irqFlag = false;
                        _ack = false;
                        _ackPulse = 0;
                        _ctrl = 0;
                        _ackTimer = 0;
                    }
                    if ((_ctrl & 0x10) != 0)         // acknowledge IRQ
                    {
                        _irqFlag = false;
                        _ctrl &= ~0x10u;
                    }
                    if ((_ctrl & 0x2) == 0) _state = 0;   // /JOYn tidak dipilih -> reset protokol
                    break;
                case 0x4E:
                    _baud = v & 0xFFFF;
                    break;
            }
        }

        private void Transmit(byte b)
        {
            if ((_ctrl & 0x2) == 0) return;

            _ack = false;
            _ackPulse = 0;

            if ((_ctrl & 0x2000) != 0)   // port 2: tidak ada device
            {
                _rx = 0xFF;
                _rxReady = true;
                return;
            }

            bool ack = false;
            switch (_state)
            {
                case 0: // alamat device
                    _rx = 0xFF;
                    if (b == 0x01) { ack = true; _state = 1; }
                    else _state = 99;        // memory card (0x81) dll: tidak ada respons
                    break;
                case 1: // command (0x42 = poll)
                    _rx = 0x41;              // ID digital pad
                    ack = true;
                    _state = 2;
                    break;
                case 2:
                    _rx = 0x5A;
                    ack = true;
                    _state = 3;
                    break;
                case 3:
                    _rx = (byte)(_buttons & 0xFF);
                    ack = true;
                    _state = 4;
                    break;
                case 4:
                    _rx = (byte)((_buttons >> 8) & 0xFF);
                    _state = 0;
                    break;
                default:
                    _rx = 0xFF;
                    break;
            }
            _rxReady = true;
            if (ack) _ackTimer = 400;
        }

        public void Tick(int cycles)
        {
            if (_ackTimer > 0)
            {
                _ackTimer -= cycles;
                if (_ackTimer <= 0)
                {
                    _ackTimer = 0;
                    _ack = true;
                    _ackPulse = 100;
                    if ((_ctrl & 0x1000) != 0)       // ACK interrupt enable
                    {
                        _irqFlag = true;
                        _irq.Raise(InterruptController.Pad);
                    }
                }
                return;
            }

            TickAckPulse(cycles);
        }

        private void TickAckPulse(int cycles)
        {
            if (!_ack) return;
            _ackPulse -= cycles;
            if (_ackPulse <= 0)
            {
                _ackPulse = 0;
                _ack = false;
            }
        }
    }
}
