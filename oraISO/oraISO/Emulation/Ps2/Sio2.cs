using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// SIO2 (pad dan memory card). Satu transfer = daftar entri SEND3 (port, jumlah byte kirim/terima) + aliran byte masuk
    /// dari DMA11/FIFO. Perangkat yang ditiru: satu pad digital di port 0; port lain dan memory card dianggap kosong.
    /// </summary>
    public sealed class Sio2
    {
        private readonly IopBus _bus;

        public readonly uint[] Send3 = new uint[16];
        public readonly uint[] Send1 = new uint[4];
        public readonly uint[] Send2 = new uint[4];
        private uint _ctrl;
        private uint _recv1, _recv2, _recv3;
        private uint _istat;

        private readonly byte[] _in = new byte[0x2000];
        private int _inLen;
        private readonly byte[] _out = new byte[0x2000];
        private int _outLen;
        private int _outPos;

        /// <summary>Bit tombol yang sedang ditekan (susunan sama dengan PS1: bit 0 Select ... bit 15 Square).</summary>
        public volatile int PadMask;

        public long Transfers;
        public long PadPolls;
        public readonly System.Collections.Generic.Dictionary<string, int> Signatures = new System.Collections.Generic.Dictionary<string, int>();
        public readonly System.Collections.Generic.List<string> Notes = new System.Collections.Generic.List<string>();

        private void Note(string message)
        {
            if (Notes.Count < 60) Notes.Add(message);
        }

        // DMA out (ch12) menunggu hasil transfer
        private bool _outDmaArmed;
        private uint _outDmaMadr;
        private int _outDmaWords;

        public Sio2(IopBus bus)
        {
            _bus = bus;
        }

        public void Reset()
        {
            Array.Clear(Send3, 0, 16);
            Array.Clear(Send1, 0, 4);
            Array.Clear(Send2, 0, 4);
            _ctrl = _recv1 = _recv2 = _recv3 = _istat = 0;
            _inLen = _outLen = _outPos = 0;
            _outDmaArmed = false;
            Transfers = PadPolls = 0;
        }

        // ------------------------------------------------------------ register

        public bool Handles(uint p)
        {
            return p >= 0x1F808200 && p < 0x1F808300;
        }

        public System.Collections.Generic.List<string> RegTrace;
        public Func<uint> PcProvider;

        public uint Read(uint p)
        {
            uint v = ReadInner(p);
            if (RegTrace != null && RegTrace.Count < 300) RegTrace.Add((PcProvider != null ? PcProvider().ToString("X8") : "") + " R " + (p & 0xFF).ToString("X2") + " = " + v.ToString("X8"));
            return v;
        }

        private uint ReadInner(uint p)
        {
            uint off = p & 0xFF;
            if (off < 0x40) return Send3[off >> 2];
            if (off < 0x50) return Send1[(off - 0x40) >> 2 & 3];
            if (off >= 0x50 && off < 0x60) return Send2[(off - 0x50) >> 2 & 3];
            switch (off)
            {
                case 0x64: return _outPos < _outLen ? _out[_outPos++] : 0xFFu;      // FIFO keluar
                case 0x68: return _ctrl;
                case 0x6C: return _recv1;
                case 0x70: return _recv2;
                case 0x74: return _recv3;
                case 0x80: return _istat;
            }
            return 0;
        }

        public void Write(uint p, uint v)
        {
            if (RegTrace != null && RegTrace.Count < 300) RegTrace.Add((PcProvider != null ? PcProvider().ToString("X8") : "") + " W " + (p & 0xFF).ToString("X2") + " = " + v.ToString("X8"));
            uint off = p & 0xFF;
            if (off < 0x40) { Send3[off >> 2] = v; return; }
            if (off < 0x50) { Send1[(off - 0x40) >> 2 & 3] = v; return; }
            if (off >= 0x50 && off < 0x60) { Send2[(off - 0x50) >> 2 & 3] = v; return; }
            switch (off)
            {
                case 0x60:                                                           // FIFO masuk
                    if (_inLen < _in.Length) _in[_inLen++] = (byte)v;
                    TryExecute();
                    return;
                case 0x68:
                    _ctrl = v & ~1u;
                    if ((v & 0xC) != 0) { _inLen = 0; _outLen = 0; _outPos = 0; }    // reset FIFO
                    if ((v & 1) != 0) { _startRequested = true; _resultReady = false; TryExecute(); }
                    return;
                case 0x80: _istat &= ~v; return;
            }
        }

        // ------------------------------------------------------------ DMA

        /// <summary>DMA11 (RAM -> SIO2): ambil byte transfer dari RAM IOP.</summary>
        public void DmaIn(uint[] ram, uint madr, int words)
        {
            _inLen = 0;
            for (int i = 0; i < words && _inLen + 4 <= _in.Length; i++)
            {
                uint w = ram[((madr + (uint)i * 4) & 0x1FFFFC) >> 2];
                _in[_inLen++] = (byte)w;
                _in[_inLen++] = (byte)(w >> 8);
                _in[_inLen++] = (byte)(w >> 16);
                _in[_inLen++] = (byte)(w >> 24);
            }
            TryExecute();
        }

        /// <summary>DMA12 (SIO2 -> RAM): hasil transfer ditulis saat transfer dijalankan.</summary>
        public void ArmOutDma(uint madr, int words)
        {
            _outDmaArmed = true;
            _outDmaMadr = madr;
            _outDmaWords = words;
            if (_resultReady) DeliverOut();
        }

        private bool _startRequested;
        private bool _resultReady;

        private void TryExecute()
        {
            if (!_startRequested) return;
            int need = 0;
            for (int e = 0; e < 16 && Send3[e] != 0; e++) need += (int)((Send3[e] >> 8) & 0x1FF);
            if (_inLen < need) return;
            _startRequested = false;
            Execute();
        }

        private void DeliverOut()
        {
            for (int i = 0; i < _outDmaWords * 4; i += 4)
            {
                uint w = 0;
                for (int k = 0; k < 4; k++) w |= (uint)(i + k < _outLen ? _out[i + k] : (byte)0xFF) << (8 * k);
                _bus.WriteRam(_outDmaMadr + (uint)i, w);
            }
            _outDmaArmed = false;
            _resultReady = false;
            _outPos = _outLen;
            _bus.FinishSifDma(12);
        }

        // ------------------------------------------------------------ transfer

        private void Execute()
        {
            Transfers++;
            if (Transfers <= 400 && (Transfers <= 6 || Transfers % 50 == 0))
            {
                string entries = "";
                for (int e = 0; e < 16 && Send3[e] != 0; e++) entries += " " + Send3[e].ToString("X8");
                string data = "";
                for (int i = 0; i < Math.Min(_inLen, 24); i++) data += _in[i].ToString("X2") + " ";
                Note("SIO2 #" + Transfers + " send3:" + entries + " inLen=" + _inLen + " in: " + data);
            }
            for (int e = 0, ip = 0; e < 16 && Send3[e] != 0; e++)
            {
                int tx0 = (int)((Send3[e] >> 8) & 0x1FF);
                string key = "port" + (Send3[e] & 3) + " tx=" + tx0 + " rx=" + ((Send3[e] >> 18) & 0x1FF) + " b0=" + (ip < _inLen ? _in[ip].ToString("X2") : "--") + " b1=" + (ip + 1 < _inLen ? _in[ip + 1].ToString("X2") : "--");
                int cnt; Signatures.TryGetValue(key, out cnt); Signatures[key] = cnt + 1;
                ip += tx0;
            }
            _outLen = 0;
            _outPos = 0;
            int inPos = 0;
            uint recv1 = 0;

            for (int e = 0; e < 16; e++)
            {
                uint entry = Send3[e];
                if (entry == 0) break;
                int port = (int)(entry & 3);
                int tx = (int)((entry >> 8) & 0x1FF);
                int rx = (int)((entry >> 18) & 0x1FF);
                int len = Math.Max(tx, rx);

                byte[] cmd = new byte[Math.Max(1, len)];
                for (int i = 0; i < tx && inPos + i < _inLen; i++) cmd[i] = _in[inPos + i];
                inPos += tx;

                byte[] resp = new byte[Math.Max(1, len)];
                bool present = Device(port, cmd, tx, resp);
                if (port == 0 && present) recv1 |= 0x1D100;
                else recv1 |= 0x1000;

                for (int i = 0; i < rx && _outLen < _out.Length; i++) _out[_outLen++] = resp[i];
            }

            _recv1 = recv1 != 0 ? recv1 : 0x1000;
            _recv2 = 0xF;
            _recv3 = 0;
            _istat |= 1;

            _resultReady = true;
            if (_outDmaArmed) DeliverOut();
            _bus.Raise(17);
        }

        private bool Device(int port, byte[] cmd, int tx, byte[] resp)
        {
            for (int i = 0; i < resp.Length; i++) resp[i] = 0xFF;
            if (port != 0 || tx == 0) return false;

            if (cmd[0] == 0x01)                                   // pad
            {
                int btn = ~PadMask & 0xFFFF;
                resp[0] = 0xFF;
                if (resp.Length > 1) resp[1] = 0x41;              // ID pad digital
                if (resp.Length > 2) resp[2] = 0x5A;
                byte c = tx > 1 ? cmd[1] : (byte)0;
                if (c == 0x42)
                {
                    PadPolls++;
                    if (resp.Length > 3) resp[3] = (byte)btn;
                    if (resp.Length > 4) resp[4] = (byte)(btn >> 8);
                    for (int i = 5; i < resp.Length; i++) resp[i] = 0x00;
                }
                else
                {
                    for (int i = 3; i < resp.Length; i++) resp[i] = 0x00;
                }
                return true;
            }
            return false;                                         // memory card dan lainnya: tidak ada
        }
    }
}
