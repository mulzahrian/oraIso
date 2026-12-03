using System;
using System.Collections.Generic;
using oraISO.Emulation.Peripherals;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Cd
{
    /// <summary>
    /// Controller CD-ROM PS1 (0x1F801800..03). Mendukung command utama untuk boot dan membaca data:
    /// Getstat, Setloc, ReadN/ReadS, Pause, Init, Setmode, GetID, SeekL/P, Test, GetTN/TD, dll.
    /// Audio XA 4-bit dasar diteruskan ke input CD pada SPU.
    /// </summary>
    public sealed class CdRom
    {
        private sealed class CdEvent
        {
            public int Delay;
            public int Int;
            public byte[] Resp;
            public bool ClearsBusy;
        }

        private const int DelayFirst = 30000;
        private const int DelaySecond = 100000;
        private const int DelayFirstSector = 200000;
        private const int SectorDelaySingle = 451584;   // 33868800 / 75
        private const int SectorDelayDouble = 225792;   // 33868800 / 150

        private readonly InterruptController _irq;
        private readonly Spu _spu;
        private DiscImage _disc;
        private string _region = "SCEA";

        private int _index;
        private byte _irqEnable;
        private byte _irqFlag;

        private readonly byte[] _param = new byte[16];
        private int _paramCount;
        private readonly byte[] _resp = new byte[16];
        private int _respPos;
        private int _respLen;

        private readonly List<CdEvent> _events = new List<CdEvent>();
        private byte _mode;
        private bool _motorOn = true;
        private bool _reading;
        private bool _busy;
        private int _curLba;
        private int _seekLba;
        private bool _seekPending;
        private int _sectorTimer;

        private readonly byte[] _sector = new byte[2352];
        private readonly byte[] _data = new byte[2352];
        private int _dataPos;
        private int _dataLen;
        private int _sectorSize = 0x800;
        private int _xaLeft1;
        private int _xaLeft2;
        private int _xaRight1;
        private int _xaRight2;

        public CdRom(InterruptController irq, Spu spu)
        {
            _irq = irq;
            _spu = spu;
        }

        public void Insert(DiscImage disc, string region)
        {
            _disc = disc;
            _region = region;
        }

        // ------------------------------------------------------------ registers

        public byte Read(uint reg)
        {
            switch (reg)
            {
                case 0:
                    int status = _index;
                    if (_paramCount == 0) status |= 0x08;       // parameter FIFO kosong
                    if (_paramCount < 16) status |= 0x10;       // parameter FIFO belum penuh
                    if (_respPos < _respLen) status |= 0x20;    // response FIFO tidak kosong
                    if (_dataPos < _dataLen) status |= 0x40;    // data FIFO tidak kosong
                    if (_busy) status |= 0x80;
                    return (byte)status;
                case 1:
                    return _respPos < _respLen ? _resp[_respPos++] : (byte)0;
                case 2:
                    return ReadDataByte();
                case 3:
                    if (_index == 0 || _index == 2) return (byte)(_irqEnable | 0xE0);
                    return (byte)(_irqFlag | 0xE0);
            }
            return 0;
        }

        public void Write(uint reg, byte v)
        {
            switch (reg)
            {
                case 0:
                    _index = v & 3;
                    break;
                case 1:
                    if (_index == 0) Command(v);
                    break;
                case 2:
                    if (_index == 0)
                    {
                        if (_paramCount < 16) _param[_paramCount++] = v;
                    }
                    else if (_index == 1)
                    {
                        _irqEnable = (byte)(v & 0x1F);
                    }
                    break;
                case 3:
                    if (_index == 0)
                    {
                        if ((v & 0x80) != 0) LoadDataFifo();     // BFRD: minta data sektor
                        else _dataLen = 0;
                    }
                    else if (_index == 1)
                    {
                        _irqFlag = (byte)(_irqFlag & ~(v & 0x1F));
                        if ((v & 0x40) != 0) _paramCount = 0;
                    }
                    break;
            }
        }

        private void LoadDataFifo()
        {
            // BFRD dapat diminta lebih dari sekali untuk sektor yang sama
            // (BIOS biasanya membaca header 12 byte lalu payload 2048 byte).
            // Jangan mengulang FIFO ke awal jika masih ada data yang belum dibaca.
            if (_dataPos < _dataLen) return;

            int off = (_mode & 0x20) != 0 ? 12 : 24;
            Array.Copy(_sector, off, _data, 0, _sectorSize);
            _dataPos = 0;
            _dataLen = _sectorSize;
        }

        private byte ReadDataByte()
        {
            return _dataPos < _dataLen ? _data[_dataPos++] : (byte)0;
        }

        /// <summary>Dipakai DMA channel 3.</summary>
        public uint ReadDataWord()
        {
            uint w = 0;
            for (int i = 0; i < 4; i++) w |= (uint)ReadDataByte() << (8 * i);
            return w;
        }

        // ------------------------------------------------------------ commands

        private byte Stat()
        {
            byte s = 0;
            if (_disc == null) s |= 0x10;       // shell terbuka / tidak ada disc
            if (_motorOn) s |= 0x02;
            if (_reading) s |= 0x20;
            return s;
        }

        private static int FromBcd(byte b)
        {
            return ((b >> 4) * 10) + (b & 0xF);
        }

        private static byte ToBcd(int v)
        {
            return (byte)(((v / 10) << 4) | (v % 10));
        }

        private void Respond(int delay, int intNum, bool first, params byte[] bytes)
        {
            _events.Add(new CdEvent { Delay = delay, Int = intNum, Resp = bytes, ClearsBusy = first });
        }

        private void CancelSectorReads()
        {
            _reading = false;
        }

        private void Command(byte cmd)
        {
            int pc = _paramCount;
            _paramCount = 0;
            _busy = true;

            switch (cmd)
            {
                case 0x01: // Getstat
                    Respond(DelayFirst, 3, true, Stat());
                    break;

                case 0x02: // Setloc
                    if (pc >= 3)
                    {
                        int mm = FromBcd(_param[0]);
                        int ss = FromBcd(_param[1]);
                        int ff = FromBcd(_param[2]);
                        _seekLba = ((mm * 60 + ss) * 75 + ff) - 150;
                        _seekPending = true;
                    }
                    Respond(DelayFirst, 3, true, Stat());
                    break;

                case 0x03: // Play (audio): diabaikan
                case 0x04: // Forward
                case 0x05: // Backward
                case 0x07: // MotorOn
                    if (cmd == 0x07) _motorOn = true;
                    Respond(DelayFirst, 3, true, Stat());
                    if (cmd == 0x07) Respond(DelaySecond, 2, false, Stat());
                    break;

                case 0x06: // ReadN
                case 0x1B: // ReadS
                    if (_seekPending)
                    {
                        _curLba = _seekLba;
                        _seekPending = false;
                    }
                    _reading = true;
                    _sectorTimer = DelayFirstSector;
                    Respond(DelayFirst, 3, true, Stat());
                    break;

                case 0x08: // Stop
                    Respond(DelayFirst, 3, true, Stat());
                    CancelSectorReads();
                    _motorOn = false;
                    Respond(DelaySecond, 2, false, Stat());
                    break;

                case 0x09: // Pause
                    Respond(DelayFirst, 3, true, Stat());
                    CancelSectorReads();
                    Respond(DelaySecond, 2, false, Stat());
                    break;

                case 0x0A: // Init
                    _mode = 0;
                    _motorOn = true;
                    CancelSectorReads();
                    Respond(DelayFirst, 3, true, Stat());
                    Respond(DelaySecond, 2, false, Stat());
                    break;

                case 0x0B: // Mute
                case 0x0C: // Demute
                case 0x0D: // Setfilter
                    Respond(DelayFirst, 3, true, Stat());
                    break;

                case 0x0E: // Setmode
                    if (pc >= 1) _mode = _param[0];
                    Respond(DelayFirst, 3, true, Stat());
                    break;

                case 0x0F: // Getparam
                    Respond(DelayFirst, 3, true, Stat(), _mode, 0, 0, 0);
                    break;

                case 0x10: // GetlocL
                    Respond(DelayFirst, 3, true,
                        _sector[12], _sector[13], _sector[14], _sector[15],
                        _sector[16], _sector[17], _sector[18], _sector[19]);
                    break;

                case 0x11: // GetlocP
                    {
                        int lba = _curLba;
                        int rel = Math.Max(0, lba);
                        int abs = lba + 150;
                        Respond(DelayFirst, 3, true,
                            0x01, 0x01,
                            ToBcd(rel / 75 / 60), ToBcd(rel / 75 % 60), ToBcd(rel % 75),
                            ToBcd(abs / 75 / 60), ToBcd(abs / 75 % 60), ToBcd(abs % 75));
                    }
                    break;

                case 0x13: // GetTN
                    Respond(DelayFirst, 3, true, Stat(), 0x01, 0x01);
                    break;

                case 0x14: // GetTD
                    {
                        int track = pc >= 1 ? FromBcd(_param[0]) : 0;
                        if (track == 0)
                        {
                            int end = (_disc != null ? _disc.SectorCount : 0) + 150;
                            Respond(DelayFirst, 3, true, Stat(), ToBcd(end / 75 / 60), ToBcd(end / 75 % 60));
                        }
                        else
                        {
                            Respond(DelayFirst, 3, true, Stat(), 0x00, 0x02);
                        }
                    }
                    break;

                case 0x15: // SeekL
                case 0x16: // SeekP
                    CancelSectorReads();
                    if (_seekPending)
                    {
                        _curLba = _seekLba;
                        _seekPending = false;
                    }
                    Respond(DelayFirst, 3, true, Stat());
                    Respond(DelaySecond, 2, false, Stat());
                    break;

                case 0x19: // Test
                    if (pc >= 1 && _param[0] == 0x20)
                        Respond(DelayFirst, 3, true, 0x94, 0x09, 0x19, 0xC0);   // versi/tanggal controller
                    else
                        Respond(DelayFirst, 5, true, 0x11, 0x10);
                    break;

                case 0x1A: // GetID
                    if (_disc == null)
                    {
                        Respond(DelayFirst, 3, true, Stat());
                        Respond(DelaySecond / 3, 5, false, 0x08, 0x40, 0, 0, 0, 0, 0, 0);
                    }
                    else
                    {
                        Respond(DelayFirst, 3, true, Stat());
                        Respond(DelaySecond / 3, 2, false,
                            0x02, 0x00, 0x20, 0x00,
                            (byte)_region[0], (byte)_region[1], (byte)_region[2], (byte)_region[3]);
                    }
                    break;

                case 0x1E: // ReadTOC
                    Respond(DelayFirst, 3, true, Stat());
                    Respond(DelaySecond, 2, false, Stat());
                    break;

                default:
                    Log.Once("CD command tak dikenal: " + cmd.ToString("X2"));
                    Respond(DelayFirst, 5, true, (byte)(Stat() | 0x01), 0x40);
                    break;
            }
        }

        // ------------------------------------------------------------ timing

        private void Deliver(int intNum, byte[] bytes)
        {
            _irqFlag = (byte)intNum;
            _respLen = Math.Min(bytes.Length, 16);
            Array.Copy(bytes, _resp, _respLen);
            _respPos = 0;
            if ((_irqEnable & intNum) != 0) _irq.Raise(InterruptController.CdRom);
        }

        public void Tick(int cycles)
        {
            if (_events.Count > 0)
            {
                CdEvent e = _events[0];
                e.Delay -= cycles;
                if (e.Delay <= 0 && _irqFlag == 0)
                {
                    _events.RemoveAt(0);
                    Deliver(e.Int, e.Resp);
                    if (e.ClearsBusy) _busy = false;
                }
                return;
            }

            if (_reading)
            {
                _sectorTimer -= cycles;
                if (_sectorTimer <= 0 && _irqFlag == 0) DeliverSector();
            }
        }

        private void DeliverSector()
        {
            int delay = (_mode & 0x80) != 0 ? SectorDelayDouble : SectorDelaySingle;
            _sectorTimer = delay;

            if (_disc == null || _curLba >= _disc.SectorCount)
            {
                _reading = false;
                Deliver(4, new byte[] { (byte)(Stat() | 0x04), 0x04 });
                return;
            }

            _disc.ReadRaw(_curLba, _sector);
            _curLba++;
            _dataPos = 0;
            _dataLen = 0;

            // XA audio dikirim langsung ke mixer SPU, bukan ke FIFO data CPU.
            bool xaAudio = (_mode & 0x40) != 0 && (_sector[18] & 0x04) != 0;
            if (xaAudio)
            {
                DecodeXaSector();
                // Audio XA masuk langsung ke mixer SPU. Sektor audio tidak
                // dikirim sebagai INT1/data FIFO; hanya sektor data berikutnya
                // yang membangunkan CPU CD-ROM.
                return;
            }

            _sectorSize = (_mode & 0x20) != 0 ? 0x924 : 0x800;
            Deliver(1, new byte[] { Stat() });
        }

        private void DecodeXaSector()
        {
            byte coding = _sector[19];
            if ((coding & 0x30) != 0) return; // emulator belum menerima XA 8-bit

            bool stereo = (coding & 3) != 0;
            int channels = stereo ? 2 : 1;
            int sampleRate = (coding & 4) != 0 ? 18900 : 37800;
            int framesPerGroup = stereo ? 112 : 224;
            short[] pcm = new short[18 * framesPerGroup * channels];
            int outputFrame = 0;

            for (int group = 0; group < 18; group++)
            {
                int groupOffset = 24 + group * 128;
                int[][] decoded = new int[channels][];
                for (int channel = 0; channel < channels; channel++)
                {
                    decoded[channel] = new int[framesPerGroup];
                    int subframes = stereo ? 4 : 8;
                    for (int subframe = 0; subframe < subframes; subframe++)
                    {
                        int unit = stereo ? subframe * 2 + channel : subframe;
                        byte header = _sector[groupOffset + 4 + unit];
                        int range = header & 0x0F;
                        int filter = (header >> 4) & 3;
                        if (range > 12) range = 12;
                        int f1 = XaFilter1[filter];
                        int f2 = XaFilter2[filter];
                        for (int sample = 0; sample < 28; sample++)
                        {
                            int dataOffset = groupOffset + 0x10 + sample * 4;
                            int byteIndex = stereo ? subframe * 2 + channel : subframe / 2;
                            int packed = _sector[dataOffset + byteIndex];
                            int nibble = stereo
                                ? (channel == 0 ? packed & 0x0F : packed >> 4)
                                : ((subframe & 1) == 0 ? packed & 0x0F : packed >> 4);
                            if ((nibble & 8) != 0) nibble -= 16;
                            int value = (nibble << 12) >> range;
                            int previous1 = channel == 0 ? _xaLeft1 : _xaRight1;
                            int previous2 = channel == 0 ? _xaLeft2 : _xaRight2;
                            value += (previous1 * f1 + previous2 * f2 + 32) >> 6;
                            if (channel == 0)
                            {
                                _xaLeft2 = _xaLeft1;
                                _xaLeft1 = value;
                            }
                            else
                            {
                                _xaRight2 = _xaRight1;
                                _xaRight1 = value;
                            }
                            decoded[channel][subframe * 28 + sample] = Clamp16(value);
                        }
                    }
                }

                for (int sample = 0; sample < framesPerGroup; sample++)
                {
                    pcm[outputFrame++] = (short)decoded[0][sample];
                    if (stereo) pcm[outputFrame++] = (short)decoded[1][sample];
                }
            }

            _spu.QueueXaPcm(pcm, sampleRate, stereo);
        }

        private static int Clamp16(int value)
        {
            if (value > short.MaxValue) return short.MaxValue;
            if (value < short.MinValue) return short.MinValue;
            return value;
        }

        private static readonly int[] XaFilter1 = { 0, 60, 115, 98 };
        private static readonly int[] XaFilter2 = { 0, 0, -52, -55 };
    }
}
