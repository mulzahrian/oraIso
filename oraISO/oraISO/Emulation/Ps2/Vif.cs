using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// VIF0/VIF1: penerjemah kode VIF (UNPACK, MPG, DIRECT, MSCAL, STCYCL, STMASK, dst.). Semua berjalan sinkron:
    /// MSCAL langsung menjalankan mikroprogram VU sampai selesai.
    /// </summary>
    public sealed class Vif : IQuadSink
    {
        private enum State { Idle, Mask, Row, Col, Mpg, Direct, Unpack }

        private readonly bool _isVif1;
        private readonly Vu _vu;
        private readonly GifPath _path2;

        private State _state = State.Idle;
        private int _need;
        private readonly uint[] _buf = new uint[4096 * 4];
        private int _have;

        private uint _cl = 1, _wl = 1, _mode, _mask;
        private readonly uint[] _row = new uint[4];
        private readonly uint[] _col = new uint[4];
        private uint _base, _ofst, _tops, _itops;
        private bool _dbf;

        // UNPACK saat ini
        private int _upFmt, _upAddr, _upNum;
        private bool _upFlg, _upUsn;
        private int _mpgAddr;

        public long Commands, Unpacks, Mscals, Directs, Words;
        public readonly int[] Hist = new int[128];

        public Vif(bool isVif1, Vu vu, GifPath path2)
        {
            _isVif1 = isVif1;
            _vu = vu;
            _path2 = path2;
        }

        public void Reset()
        {
            _state = State.Idle;
            _cl = _wl = 1;
            _mode = _mask = 0;
            Array.Clear(_row, 0, 4);
            Array.Clear(_col, 0, 4);
            _base = _ofst = _tops = _itops = 0;
            _dbf = false;
            Commands = Unpacks = Mscals = Directs = Words = 0;
            Array.Clear(Hist, 0, Hist.Length);
        }

        public bool Dbf { get { return _dbf; } }

        public void WriteTagData(ulong value)
        {
            Word((uint)value);
            Word((uint)(value >> 32));
        }

        public void WriteQuad(ulong lo, ulong hi)
        {
            Word((uint)lo);
            Word((uint)(lo >> 32));
            Word((uint)hi);
            Word((uint)(hi >> 32));
        }

        private void Word(uint w)
        {
            Words++;
            switch (_state)
            {
                case State.Idle:
                    Command(w);
                    return;
                case State.Mask:
                    _mask = w;
                    _state = State.Idle;
                    return;
                case State.Row:
                    _row[_have++] = w;
                    if (_have == 4) _state = State.Idle;
                    return;
                case State.Col:
                    _col[_have++] = w;
                    if (_have == 4) _state = State.Idle;
                    return;
                case State.Mpg:
                    _buf[_have++] = w;
                    if (_have == _need) FinishMpg();
                    return;
                case State.Direct:
                    _buf[_have++] = w;
                    if (_have == 4)
                    {
                        if (_path2 != null) _path2.WriteQuad(_buf[0] | ((ulong)_buf[1] << 32), _buf[2] | ((ulong)_buf[3] << 32));
                        _have = 0;
                        _need -= 4;
                        if (_need <= 0) _state = State.Idle;
                    }
                    return;
                case State.Unpack:
                    _buf[_have++] = w;
                    if (_have == _need) FinishUnpack();
                    return;
            }
        }

        private void Command(uint w)
        {
            Commands++;
            int cmd = (int)((w >> 24) & 0x7F);
            int num = (int)((w >> 16) & 0xFF);
            int imm = (int)(w & 0xFFFF);
            Hist[cmd]++;

            if (cmd >= 0x60)
            {
                BeginUnpack(cmd, num, imm);
                return;
            }

            switch (cmd)
            {
                case 0x00: break;                                                    // NOP
                case 0x01: _cl = (uint)(imm & 0xFF); _wl = (uint)((imm >> 8) & 0xFF); if (_wl == 0) _wl = 1; break;   // STCYCL
                case 0x02: _ofst = (uint)(imm & 0x3FF); _dbf = false; _tops = _base; break;                         // OFFSET
                case 0x03: _base = (uint)(imm & 0x3FF); break;                       // BASE
                case 0x04: _itops = (uint)(imm & 0x3FF); break;                      // ITOP
                case 0x05: _mode = (uint)(imm & 3); break;                           // STMOD
                case 0x06: break;                                                    // MSKPATH3
                case 0x07: break;                                                    // MARK
                case 0x10:
                case 0x11:
                case 0x13: break;                                                    // FLUSH*
                case 0x14:
                case 0x15: StartMicro((uint)imm * 1u); break;                        // MSCAL / MSCALF
                case 0x17: StartMicro(_vu.Tpc); break;                               // MSCNT
                case 0x20: _state = State.Mask; break;                               // STMASK
                case 0x30: _state = State.Row; _have = 0; break;                     // STROW
                case 0x31: _state = State.Col; _have = 0; break;                     // STCOL
                case 0x4A:                                                           // MPG
                    _mpgAddr = imm & 0x7FF;
                    _need = (num == 0 ? 256 : num) * 2;
                    _have = 0;
                    _state = State.Mpg;
                    break;
                case 0x50:
                case 0x51:                                                           // DIRECT / DIRECTHL
                    Directs++;
                    _need = (imm == 0 ? 65536 : imm) * 4;
                    _have = 0;
                    _state = State.Direct;
                    break;
                default:
                    Log.Once("VIF" + (_isVif1 ? "1" : "0") + " perintah belum dikenal: " + cmd.ToString("X2"));
                    break;
            }
        }

        // ------------------------------------------------------------ MPG / MSCAL

        private void FinishMpg()
        {
            int mask = _vu.Micro.Length - 1;
            int words = _need;
            int baseWord = (_mpgAddr * 2) & mask;
            for (int i = 0; i < words; i++) _vu.Micro[(baseWord + i) & mask] = _buf[i];
            _state = State.Idle;
        }

        private void StartMicro(uint address)
        {
            Mscals++;
            _vu.Top = _tops;
            _vu.Itop = _itops;
            if (_isVif1)
            {
                _tops = _dbf ? _base : _base + _ofst;
                _dbf = !_dbf;
            }
            _vu.Run(address);
        }

        // ------------------------------------------------------------ UNPACK

        private static int BitsPerVector(int fmt)
        {
            switch (fmt)
            {
                case 0x0: return 32;
                case 0x1: return 16;
                case 0x2: return 8;
                case 0x4: return 64;
                case 0x5: return 32;
                case 0x6: return 16;
                case 0x8: return 96;
                case 0x9: return 48;
                case 0xA: return 24;
                case 0xC: return 128;
                case 0xD: return 64;
                case 0xE: return 32;
                case 0xF: return 16;
            }
            return 0;
        }

        private void BeginUnpack(int cmd, int num, int imm)
        {
            Unpacks++;
            _upFmt = cmd & 0xF;
            _upNum = num == 0 ? 256 : num;
            _upAddr = imm & 0x3FF;
            _upFlg = (imm & 0x8000) != 0;
            _upUsn = (imm & 0x4000) != 0;

            int bits = BitsPerVector(_upFmt);
            if (bits == 0)
            {
                Log.Once("VIF UNPACK format tak dikenal: " + _upFmt.ToString("X"));
                return;
            }
            int srcCount = _cl >= _wl ? _upNum : (_upNum / (int)_wl) * (int)_cl + Math.Min(_upNum % (int)_wl, (int)_cl);
            _need = (srcCount * bits + 31) / 32;
            _have = 0;
            if (_need == 0) return;
            if (_need > _buf.Length) _need = _buf.Length;
            _state = State.Unpack;
        }

        private uint GetBits(int bitOffset, int count)
        {
            int word = bitOffset >> 5;
            int shift = bitOffset & 31;
            ulong v = _buf[word];
            if (shift + count > 32 && word + 1 < _buf.Length) v |= (ulong)_buf[word + 1] << 32;
            return (uint)((v >> shift) & ((1UL << count) - 1));
        }

        private uint Extend(uint value, int bits)
        {
            if (_upUsn) return value;
            return (uint)(((int)(value << (32 - bits))) >> (32 - bits));
        }

        private void FinishUnpack()
        {
            _state = State.Idle;
            int bits = BitsPerVector(_upFmt);
            int mask = _vu.Data.Length / 4 - 1;
            int destBase = _upAddr + (_upFlg && _isVif1 ? (int)_tops : 0);
            uint cl = _cl, wl = _wl;
            int srcIndex = 0;
            var vec = new uint[4];

            for (int i = 0; i < _upNum; i++)
            {
                int writeCycle;
                int pos;
                bool fill = false;
                if (cl >= wl)
                {
                    pos = destBase + (int)((i / wl) * cl + (i % wl));
                    writeCycle = (int)(i % wl);
                }
                else
                {
                    pos = destBase + i;
                    writeCycle = (int)(i % wl);
                    if (writeCycle >= cl) fill = true;
                }

                if (!fill)
                {
                    int bo = srcIndex * bits;
                    switch (_upFmt)
                    {
                        case 0x0: vec[0] = vec[1] = vec[2] = vec[3] = GetBits(bo, 32); break;
                        case 0x1: vec[0] = vec[1] = vec[2] = vec[3] = Extend(GetBits(bo, 16), 16); break;
                        case 0x2: vec[0] = vec[1] = vec[2] = vec[3] = Extend(GetBits(bo, 8), 8); break;
                        case 0x4: vec[0] = GetBits(bo, 32); vec[1] = GetBits(bo + 32, 32); vec[2] = 0; vec[3] = 0; break;
                        case 0x5: vec[0] = Extend(GetBits(bo, 16), 16); vec[1] = Extend(GetBits(bo + 16, 16), 16); vec[2] = 0; vec[3] = 0; break;
                        case 0x6: vec[0] = Extend(GetBits(bo, 8), 8); vec[1] = Extend(GetBits(bo + 8, 8), 8); vec[2] = 0; vec[3] = 0; break;
                        case 0x8: vec[0] = GetBits(bo, 32); vec[1] = GetBits(bo + 32, 32); vec[2] = GetBits(bo + 64, 32); vec[3] = 0; break;
                        case 0x9: vec[0] = Extend(GetBits(bo, 16), 16); vec[1] = Extend(GetBits(bo + 16, 16), 16); vec[2] = Extend(GetBits(bo + 32, 16), 16); vec[3] = 0; break;
                        case 0xA: vec[0] = Extend(GetBits(bo, 8), 8); vec[1] = Extend(GetBits(bo + 8, 8), 8); vec[2] = Extend(GetBits(bo + 16, 8), 8); vec[3] = 0; break;
                        case 0xC: for (int k = 0; k < 4; k++) vec[k] = GetBits(bo + 32 * k, 32); break;
                        case 0xD: for (int k = 0; k < 4; k++) vec[k] = Extend(GetBits(bo + 16 * k, 16), 16); break;
                        case 0xE: for (int k = 0; k < 4; k++) vec[k] = Extend(GetBits(bo + 8 * k, 8), 8); break;
                        case 0xF:
                            {
                                uint v = GetBits(bo, 16);
                                vec[0] = (v & 0x1F) << 3;
                                vec[1] = ((v >> 5) & 0x1F) << 3;
                                vec[2] = ((v >> 10) & 0x1F) << 3;
                                vec[3] = ((v >> 15) & 1) << 7;
                            }
                            break;
                    }
                    srcIndex++;
                }
                else
                {
                    vec[0] = vec[1] = vec[2] = vec[3] = 0;
                }

                int dst = (pos & mask) * 4;
                int cyc = writeCycle > 3 ? 3 : writeCycle;
                for (int k = 0; k < 4; k++)
                {
                    uint value = vec[k];
                    uint m = (_mask >> ((cyc * 4 + k) * 2)) & 3;
                    if (m == 3) continue;                                  // write protect
                    if (m == 1) value = _row[k];
                    else if (m == 2) value = _col[cyc];
                    else
                    {
                        if (_mode == 1) value += _row[k];
                        else if (_mode == 2) { value += _row[k]; _row[k] = value; }
                    }
                    _vu.Data[dst + k] = value;
                }
            }
        }
    }
}
