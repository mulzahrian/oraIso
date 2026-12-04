using System;
using System.IO;
using oraISO.Infrastructure;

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

        public readonly MemoryCard Card = new MemoryCard();
        private bool _cardActive;

        public Pad(InterruptController irq)
        {
            _irq = irq;
        }

        private void ResetProtocol()
        {
            _state = 0;
            _cardActive = false;
            Card.Reset();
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
                        ResetProtocol();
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
                    if ((_ctrl & 0x2) == 0) ResetProtocol();   // /JOYn tidak dipilih -> reset protokol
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
            if (_cardActive)
            {
                _rx = Card.Transfer(b, out ack);
                _rxReady = true;
                if (ack) _ackTimer = 400;
                return;
            }

            switch (_state)
            {
                case 0: // alamat device
                    _rx = 0xFF;
                    if (b == 0x01) { ack = true; _state = 1; }
                    else if (b == 0x81)      // memory card
                    {
                        _cardActive = true;
                        _rx = Card.Transfer(b, out ack);
                    }
                    else _state = 99;        // device lain: tidak ada respons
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

    /// <summary>
    /// Memory card PS1 128 KB (1024 sektor x 128 byte) lewat protokol SIO0 (alamat 0x81).
    /// Isinya disimpan di file .mcr supaya save game tetap ada setelah emulator ditutup.
    /// </summary>
    public sealed class MemoryCard
    {
        public const int SectorSize = 128;
        public const int SectorCount = 1024;
        private const int Size = SectorSize * SectorCount;

        private enum St
        {
            Idle, Command,
            ReadId1, ReadId2, ReadAddrMsb, ReadAddrLsb, ReadAck1, ReadAck2, ReadConfMsb, ReadConfLsb, ReadData, ReadChecksum, ReadEnd,
            WriteId1, WriteId2, WriteAddrMsb, WriteAddrLsb, WriteData, WriteChecksum, WriteAck1, WriteAck2, WriteEnd,
            StatusSeq,
            Done
        }

        private static readonly byte[] StatusReply = { 0x5A, 0x5D, 0x5C, 0x5D, 0x04, 0x00, 0x00, 0x80 };

        private readonly byte[] _data = new byte[Size];
        private readonly byte[] _writeBuf = new byte[SectorSize];
        private string _path;
        private byte _flag = 0x08;       // bit 3 = kartu baru / belum pernah ditulis
        private St _st = St.Idle;
        private int _addr;
        private bool _bad;
        private int _idx;
        private byte _checksum;
        private byte _recvChecksum;
        private byte _prev;

        public bool Dirty { get; private set; }

        public MemoryCard()
        {
            Format();
        }

        public void Attach(string path)
        {
            _path = path;
            try
            {
                if (File.Exists(path))
                {
                    byte[] raw = File.ReadAllBytes(path);
                    if (raw.Length == Size)
                    {
                        Array.Copy(raw, _data, Size);
                        _flag = 0x00;
                    }
                    else if (raw.Length == Size + 0x40 && raw[0] == (byte)'M')
                    {
                        // format DexDrive (.gme): header 0x40 byte
                        Array.Copy(raw, 0x40, _data, 0, Size);
                        _flag = 0x00;
                    }
                }
            }
            catch (Exception ex) { Log.Write("Gagal baca memory card: " + ex.Message); }
        }

        public void Flush()
        {
            if (!Dirty || _path == null) return;
            try
            {
                File.WriteAllBytes(_path, _data);
                Dirty = false;
            }
            catch (Exception ex) { Log.Write("Gagal simpan memory card: " + ex.Message); }
        }

        /// <summary>Kartu kosong yang sudah terformat (header, directory kosong, broken sector list).</summary>
        private void Format()
        {
            Array.Clear(_data, 0, Size);
            _data[0] = (byte)'M';
            _data[1] = (byte)'C';
            _data[127] = (byte)('M' ^ 'C');
            for (int s = 1; s <= 15; s++)
            {
                int o = s * SectorSize;
                _data[o] = 0xA0;
                _data[o + 8] = 0xFF;
                _data[o + 9] = 0xFF;
                _data[o + 127] = 0xA0;
            }
            for (int s = 16; s <= 35; s++)
            {
                int o = s * SectorSize;
                _data[o] = _data[o + 1] = _data[o + 2] = _data[o + 3] = 0xFF;
            }
        }

        public void Reset()
        {
            _st = St.Idle;
        }

        /// <summary>Satu byte transfer. Mengembalikan byte balasan; ack=false untuk byte terakhir.</summary>
        public byte Transfer(byte b, out bool ack)
        {
            ack = true;
            byte o = 0xFF;
            switch (_st)
            {
                case St.Idle:
                    if (b == 0x81) _st = St.Command;
                    else { _st = St.Done; ack = false; }
                    break;

                case St.Command:
                    o = _flag;
                    if (b == 0x52) _st = St.ReadId1;
                    else if (b == 0x57) _st = St.WriteId1;
                    else if (b == 0x53) { _st = St.StatusSeq; _idx = 0; }
                    else { _st = St.Done; ack = false; }
                    break;

                case St.StatusSeq:
                    o = StatusReply[_idx++];
                    if (_idx >= StatusReply.Length) { _st = St.Done; ack = false; }
                    break;

                // ---------------------------------------------------- read
                case St.ReadId1: o = 0x5A; _st = St.ReadId2; break;
                case St.ReadId2: o = 0x5D; _st = St.ReadAddrMsb; break;
                case St.ReadAddrMsb: _addr = b << 8; o = 0x00; _st = St.ReadAddrLsb; break;
                case St.ReadAddrLsb:
                    _addr |= b;
                    o = (byte)(_addr >> 8);
                    _bad = _addr >= SectorCount;
                    _st = St.ReadAck1;
                    break;
                case St.ReadAck1: o = 0x5C; _st = St.ReadAck2; break;
                case St.ReadAck2: o = 0x5D; _st = St.ReadConfMsb; break;
                case St.ReadConfMsb: o = _bad ? (byte)0xFF : (byte)(_addr >> 8); _st = St.ReadConfLsb; break;
                case St.ReadConfLsb:
                    o = _bad ? (byte)0xFF : (byte)_addr;
                    if (_bad) { _st = St.Done; ack = false; }
                    else
                    {
                        _checksum = (byte)((_addr >> 8) ^ _addr);
                        _idx = 0;
                        _st = St.ReadData;
                    }
                    break;
                case St.ReadData:
                    o = _data[_addr * SectorSize + _idx];
                    _checksum ^= o;
                    if (++_idx >= SectorSize) _st = St.ReadChecksum;
                    break;
                case St.ReadChecksum: o = _checksum; _st = St.ReadEnd; break;
                case St.ReadEnd: o = 0x47; _st = St.Done; ack = false; break;

                // ---------------------------------------------------- write
                case St.WriteId1: o = 0x5A; _st = St.WriteId2; break;
                case St.WriteId2: o = 0x5D; _st = St.WriteAddrMsb; break;
                case St.WriteAddrMsb: _addr = b << 8; o = 0x00; _st = St.WriteAddrLsb; break;
                case St.WriteAddrLsb:
                    _addr |= b;
                    o = (byte)(_addr >> 8);
                    _bad = _addr >= SectorCount;
                    _checksum = (byte)((_addr >> 8) ^ _addr);
                    _prev = (byte)_addr;
                    _idx = 0;
                    _st = St.WriteData;
                    break;
                case St.WriteData:
                    o = _prev;
                    _prev = b;
                    _writeBuf[_idx] = b;
                    _checksum ^= b;
                    if (++_idx >= SectorSize) _st = St.WriteChecksum;
                    break;
                case St.WriteChecksum: o = _prev; _recvChecksum = b; _st = St.WriteAck1; break;
                case St.WriteAck1: o = 0x5C; _st = St.WriteAck2; break;
                case St.WriteAck2: o = 0x5D; _st = St.WriteEnd; break;
                case St.WriteEnd:
                    if (_bad) o = 0xFF;
                    else if (_recvChecksum != _checksum) o = 0x4E;
                    else
                    {
                        o = 0x47;
                        Array.Copy(_writeBuf, 0, _data, _addr * SectorSize, SectorSize);
                        _flag &= 0xF7;
                        Dirty = true;
                    }
                    _st = St.Done;
                    ack = false;
                    break;

                default:
                    ack = false;
                    break;
            }
            return o;
        }
    }
}
