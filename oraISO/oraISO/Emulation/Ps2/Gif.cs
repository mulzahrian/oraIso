using System;

namespace oraISO.Emulation.Ps2
{
    /// <summary>Sink quadword 128-bit (GIF, VIF) yang bisa diberi data oleh DMAC EE.</summary>
    public interface IQuadSink
    {
        void WriteQuad(ulong lo, ulong hi);

        /// <summary>64 bit atas tag DMA (TTE=1): hanya 2 kata, bukan satu quadword.</summary>
        void WriteTagData(ulong value);
    }

    /// <summary>Satu jalur GIF (PATH1 XGKICK, PATH2 VIF1 DIRECT, PATH3 DMA/FIFO). Tiap jalur punya status tag sendiri.</summary>
    public sealed class GifPath : IQuadSink
    {
        private readonly Gs _gs;

        private uint _nloop;
        private bool _eop = true;
        private int _flg;
        private int _nreg;
        private ulong _regs;
        private int _ri;
        private long _units;      // sisa unit 64-bit untuk REGLIST

        public long Quadwords;
        public long Tags;
        public System.Collections.Generic.List<string> TagLog;
        public System.Collections.Generic.List<string> RawLog;

        public GifPath(Gs gs)
        {
            _gs = gs;
        }

        public void Reset()
        {
            _nloop = 0;
            _eop = true;
            _ri = 0;
            _units = 0;
        }

        public bool Busy { get { return _nloop != 0; } }

        /// <summary>True bila paket terakhir (tag dengan EOP) sudah selesai dibaca seluruhnya.</summary>
        public bool PacketDone { get { return _nloop == 0 && _eop; } }

        public void WriteTagData(ulong value)
        {
        }

        public void WriteQuad(ulong lo, ulong hi)
        {
            Quadwords++;
            if (_nloop == 0)
            {
                _nloop = (uint)(lo & 0x7FFF);
                _eop = ((lo >> 15) & 1) != 0;
                bool pre = ((lo >> 46) & 1) != 0;
                ulong prim = (lo >> 47) & 0x7FF;
                _flg = (int)((lo >> 58) & 3);
                _nreg = (int)((lo >> 60) & 0xF);
                if (_nreg == 0) _nreg = 16;
                _regs = hi;
                _ri = 0;
                Tags++;
                if (TagLog != null && TagLog.Count < 60)
                    TagLog.Add("nloop=" + _nloop + " eop=" + _eop + " pre=" + pre + " prim=" + prim.ToString("X") + " flg=" + _flg + " nreg=" + _nreg + " regs=" + _regs.ToString("X16"));
                if (pre && _flg == 0) _gs.WriteRegister(0, prim);
                if (_flg == 1) _units = (long)_nloop * _nreg;
                if (_nloop == 0) return;
                return;
            }

            switch (_flg)
            {
                case 0: Packed(lo, hi); break;
                case 1: RegList(lo, hi); break;
                default:
                    _gs.HostWrite64(lo);
                    _gs.HostWrite64(hi);
                    _nloop--;
                    break;
            }
        }

        private void RegList(ulong lo, ulong hi)
        {
            for (int k = 0; k < 2 && _units > 0; k++)
            {
                ulong value = k == 0 ? lo : hi;
                int reg = (int)((_regs >> (4 * _ri)) & 0xF);
                if (reg != 0xF) _gs.WriteRegister(reg, value);
                _ri++;
                _units--;
                if (_ri == _nreg) _ri = 0;
            }
            if (_units <= 0) _nloop = 0;
        }

        private void Packed(ulong lo, ulong hi)
        {
            int reg = (int)((_regs >> (4 * _ri)) & 0xF);
            if (RawLog != null && RawLog.Count < 80) RawLog.Add("reg=" + reg.ToString("X") + " lo=" + lo.ToString("X16") + " hi=" + hi.ToString("X16"));
            switch (reg)
            {
                case 0x0: _gs.WriteRegister(0, lo & 0x7FF); break;
                case 0x1:
                    _gs.WritePackedRgbaq((uint)lo, (uint)(lo >> 32), (uint)hi, (uint)(hi >> 32));
                    break;
                case 0x2:
                    _gs.WriteRegister(2, lo);
                    _gs.SetQ((uint)hi);
                    break;
                case 0x3: _gs.WriteRegister(3, (lo & 0x3FFF) | (((lo >> 32) & 0x3FFF) << 16)); break;
                case 0x4:
                    {
                        ulong x = lo & 0xFFFF, y = (lo >> 32) & 0xFFFF;
                        ulong z = (hi >> 4) & 0xFFFFFF;
                        ulong f = (hi >> 36) & 0xFF;
                        bool adc = ((hi >> 47) & 1) != 0;
                        _gs.WriteRegister(adc ? 0xC : 0x4, x | (y << 16) | (z << 32) | (f << 56));
                    }
                    break;
                case 0x5:
                    {
                        ulong x = lo & 0xFFFF, y = (lo >> 32) & 0xFFFF;
                        ulong z = hi & 0xFFFFFFFFUL;
                        bool adc = ((hi >> 47) & 1) != 0;
                        _gs.WriteRegister(adc ? 0xD : 0x5, x | (y << 16) | (z << 32));
                    }
                    break;
                case 0x6: _gs.WriteRegister(6, lo); break;
                case 0x7: _gs.WriteRegister(7, lo); break;
                case 0x8: _gs.WriteRegister(8, lo); break;
                case 0x9: _gs.WriteRegister(9, lo); break;
                case 0xA: _gs.WriteRegister(0xA, ((hi >> 36) & 0xFF) << 56); break;
                case 0xC:
                    {
                        ulong x = lo & 0xFFFF, y = (lo >> 32) & 0xFFFF;
                        ulong z = (hi >> 4) & 0xFFFFFF;
                        ulong f = (hi >> 36) & 0xFF;
                        _gs.WriteRegister(0xC, x | (y << 16) | (z << 32) | (f << 56));
                    }
                    break;
                case 0xD:
                    {
                        ulong x = lo & 0xFFFF, y = (lo >> 32) & 0xFFFF;
                        ulong z = hi & 0xFFFFFFFFUL;
                        _gs.WriteRegister(0xD, x | (y << 16) | (z << 32));
                    }
                    break;
                case 0xE: _gs.WriteRegister((int)(hi & 0xFF), lo); break;
                default: break;
            }
            _ri++;
            if (_ri == _nreg)
            {
                _ri = 0;
                _nloop--;
            }
        }
    }
}
