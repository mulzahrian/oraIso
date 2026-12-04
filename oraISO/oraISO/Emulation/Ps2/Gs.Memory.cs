using System;

namespace oraISO.Emulation.Ps2
{
    public sealed partial class Gs
    {
        public const uint PsmCt32 = 0x00, PsmCt24 = 0x01, PsmCt16 = 0x02, PsmCt16S = 0x0A;
        public const uint PsmT8 = 0x13, PsmT4 = 0x14, PsmT8H = 0x1B, PsmT4HL = 0x24, PsmT4HH = 0x2C;
        public const uint PsmZ32 = 0x30, PsmZ24 = 0x31, PsmZ16 = 0x32, PsmZ16S = 0x3A;

        private static readonly int[,] Block32 =
        {
            { 0, 1, 4, 5, 16, 17, 20, 21 }, { 2, 3, 6, 7, 18, 19, 22, 23 },
            { 8, 9, 12, 13, 24, 25, 28, 29 }, { 10, 11, 14, 15, 26, 27, 30, 31 }
        };

        private static readonly int[,] Block16 =
        {
            { 0, 2, 8, 10 }, { 1, 3, 9, 11 }, { 4, 6, 12, 14 }, { 5, 7, 13, 15 },
            { 16, 18, 24, 26 }, { 17, 19, 25, 27 }, { 20, 22, 28, 30 }, { 21, 23, 29, 31 }
        };

        private static readonly int[,] Block16S =
        {
            { 0, 2, 16, 18 }, { 1, 3, 17, 19 }, { 8, 10, 24, 26 }, { 9, 11, 25, 27 },
            { 4, 6, 20, 22 }, { 5, 7, 21, 23 }, { 12, 14, 28, 30 }, { 13, 15, 29, 31 }
        };

        private const int VramMask = VramBytes - 1;

        // ------------------------------------------------------------ alamat

        private static int ColumnCt32(int x, int y)
        {
            int f = (x & 1) | ((x & 2) << 1) | ((x & 4) << 1);
            return ((y >> 1) & 3) * 16 + f + ((y & 1) << 1);
        }

        private static int ColumnCt16(int x, int y)
        {
            int f = ((x & 1) << 1) | ((x & 2) << 2) | ((x & 4) << 2) | ((x & 8) >> 3);
            return ((y >> 1) & 3) * 32 + f + ((y & 1) << 2);
        }

        private static int ColumnT8(int x, int y)
        {
            int c = (y >> 2) & 3;
            int r0 = y & 1;
            int r1 = (y >> 1) & 1;
            int f = ((x & 1) << 2) | ((x & 2) << 3) | ((x & 4) << 3) | ((x & 8) >> 2);
            if (((c ^ r1) & 1) != 0) f ^= 32;
            return c * 64 + f + r1 + (r0 << 3);
        }

        private static int ColumnT4(int x, int y)
        {
            int c = (y >> 2) & 3;
            int r0 = y & 1;
            int r1 = (y >> 1) & 1;
            int f = ((x & 1) << 3) | ((x & 2) << 4) | ((x & 4) << 4) | ((x & 8) >> 2) | ((x & 16) >> 2);
            if (((c ^ r1) & 1) != 0) f ^= 64;
            return c * 128 + f + r1 + (r0 << 4);
        }

        // Tabel offset dalam satu halaman (8 KB) supaya perhitungan alamat per piksel murah.
        private static readonly int[] Lut32 = BuildLut(64, 32, 8, 8, 32, (x, y) => Block32[(y >> 3) & 3, (x >> 3) & 7] * 64 + ColumnCt32(x & 7, y & 7));
        private static readonly int[] Lut16 = BuildLut(64, 64, 16, 8, 128, (x, y) => Block16[(y >> 3) & 7, (x >> 4) & 3] * 128 + ColumnCt16(x & 15, y & 7));
        private static readonly int[] Lut16S = BuildLut(64, 64, 16, 8, 128, (x, y) => Block16S[(y >> 3) & 7, (x >> 4) & 3] * 128 + ColumnCt16(x & 15, y & 7));
        private static readonly int[] LutT8 = BuildLut(128, 64, 16, 16, 256, (x, y) => Block32[(y >> 4) & 3, (x >> 4) & 7] * 256 + ColumnT8(x & 15, y & 15));
        private static readonly int[] LutT4 = BuildLut(128, 128, 32, 16, 512, (x, y) => Block16[(y >> 4) & 7, (x >> 5) & 3] * 512 + ColumnT4(x & 31, y & 15));

        private static int[] BuildLut(int w, int h, int bw, int bh, int perBlock, Func<int, int, int> f)
        {
            var lut = new int[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    lut[y * w + x] = f(x, y);
            return lut;
        }

        /// <summary>Offset byte VRAM untuk piksel 32-bit (CT32/CT24/Z32/T8H/T4H*).</summary>
        private static int AddrCt32(uint baseBlock, uint bw, int x, int y)
        {
            int page = (y >> 5) * (int)bw + (x >> 6);
            int word = (int)baseBlock * 64 + page * 2048 + Lut32[((y & 31) << 6) | (x & 63)];
            return (word << 2) & VramMask;
        }

        private static int AddrCt16(uint baseBlock, uint bw, int x, int y, bool s)
        {
            int page = (y >> 6) * (int)bw + (x >> 6);
            int half = (int)baseBlock * 128 + page * 4096 + (s ? Lut16S : Lut16)[((y & 63) << 6) | (x & 63)];
            return (half << 1) & VramMask;
        }

        private static int AddrT8(uint baseBlock, uint bw, int x, int y)
        {
            int page = (y >> 6) * (int)(bw >> 1) + (x >> 7);
            int b = (int)baseBlock * 256 + page * 8192 + LutT8[((y & 63) << 7) | (x & 127)];
            return b & VramMask;
        }

        /// <summary>Indeks nibble VRAM untuk PSMT4.</summary>
        private static int AddrT4(uint baseBlock, uint bw, int x, int y)
        {
            int page = (y >> 7) * (int)(bw >> 1) + (x >> 7);
            int nib = (int)baseBlock * 512 + page * 16384 + LutT4[((y & 127) << 7) | (x & 127)];
            return nib & (2 * VramMask + 1);
        }
        // ------------------------------------------------------------ akses VRAM

        private uint ReadU32(int byteOffset)
        {
            return (uint)(Vram[byteOffset] | (Vram[byteOffset + 1] << 8) | (Vram[byteOffset + 2] << 16) | (Vram[byteOffset + 3] << 24));
        }

        private void WriteU32(int byteOffset, uint v)
        {
            Vram[byteOffset] = (byte)v;
            Vram[byteOffset + 1] = (byte)(v >> 8);
            Vram[byteOffset + 2] = (byte)(v >> 16);
            Vram[byteOffset + 3] = (byte)(v >> 24);
        }

        private ushort ReadU16(int byteOffset)
        {
            return (ushort)(Vram[byteOffset] | (Vram[byteOffset + 1] << 8));
        }

        private void WriteU16(int byteOffset, ushort v)
        {
            Vram[byteOffset] = (byte)v;
            Vram[byteOffset + 1] = (byte)(v >> 8);
        }

        /// <summary>Baca nilai piksel mentah menurut format (bit sesuai format).</summary>
        private uint ReadPixel(uint psm, uint baseBlock, uint bw, int x, int y)
        {
            switch (psm)
            {
                case PsmCt32:
                case PsmZ32:
                    return ReadU32(AddrCt32(baseBlock, bw, x, y));
                case PsmCt24:
                case PsmZ24:
                    return ReadU32(AddrCt32(baseBlock, bw, x, y)) & 0xFFFFFF;
                case PsmCt16:
                case PsmZ16:
                    return ReadU16(AddrCt16(baseBlock, bw, x, y, false));
                case PsmCt16S:
                case PsmZ16S:
                    return ReadU16(AddrCt16(baseBlock, bw, x, y, true));
                case PsmT8:
                    return Vram[AddrT8(baseBlock, bw, x, y)];
                case PsmT4:
                    {
                        int n = AddrT4(baseBlock, bw, x, y);
                        int b = Vram[n >> 1];
                        return (uint)((n & 1) != 0 ? b >> 4 : b & 0xF);
                    }
                case PsmT8H:
                    return ReadU32(AddrCt32(baseBlock, bw, x, y)) >> 24;
                case PsmT4HL:
                    return (ReadU32(AddrCt32(baseBlock, bw, x, y)) >> 24) & 0xF;
                case PsmT4HH:
                    return ReadU32(AddrCt32(baseBlock, bw, x, y)) >> 28;
            }
            return 0;
        }

        private void WritePixel(uint psm, uint baseBlock, uint bw, int x, int y, uint value)
        {
            switch (psm)
            {
                case PsmCt32:
                case PsmZ32:
                    WriteU32(AddrCt32(baseBlock, bw, x, y), value);
                    break;
                case PsmCt24:
                case PsmZ24:
                    {
                        int a = AddrCt32(baseBlock, bw, x, y);
                        WriteU32(a, (ReadU32(a) & 0xFF000000u) | (value & 0xFFFFFF));
                    }
                    break;
                case PsmCt16:
                case PsmZ16:
                    WriteU16(AddrCt16(baseBlock, bw, x, y, false), (ushort)value);
                    break;
                case PsmCt16S:
                case PsmZ16S:
                    WriteU16(AddrCt16(baseBlock, bw, x, y, true), (ushort)value);
                    break;
                case PsmT8:
                    Vram[AddrT8(baseBlock, bw, x, y)] = (byte)value;
                    break;
                case PsmT4:
                    {
                        int n = AddrT4(baseBlock, bw, x, y);
                        int b = Vram[n >> 1];
                        if ((n & 1) != 0) b = (b & 0x0F) | ((int)(value & 0xF) << 4);
                        else b = (b & 0xF0) | (int)(value & 0xF);
                        Vram[n >> 1] = (byte)b;
                    }
                    break;
                case PsmT8H:
                    {
                        int a = AddrCt32(baseBlock, bw, x, y);
                        WriteU32(a, (ReadU32(a) & 0x00FFFFFFu) | (value << 24));
                    }
                    break;
                case PsmT4HL:
                    {
                        int a = AddrCt32(baseBlock, bw, x, y);
                        WriteU32(a, (ReadU32(a) & 0xF0FFFFFFu) | ((value & 0xF) << 24));
                    }
                    break;
                case PsmT4HH:
                    {
                        int a = AddrCt32(baseBlock, bw, x, y);
                        WriteU32(a, (ReadU32(a) & 0x0FFFFFFFu) | ((value & 0xF) << 28));
                    }
                    break;
            }
        }

        private static int PixelBits(uint psm)
        {
            switch (psm)
            {
                case PsmCt32:
                case PsmZ32:
                    return 32;
                case PsmCt24:
                case PsmZ24:
                    return 24;
                case PsmCt16:
                case PsmCt16S:
                case PsmZ16:
                case PsmZ16S:
                    return 16;
                case PsmT8:
                case PsmT8H:
                    return 8;
                default:
                    return 4;
            }
        }

        // ------------------------------------------------------------ transfer

        private void StartTransfer(int dir)
        {
            _hostActive = false;
            _hostPendingBits = 0;
            _hostPending = 0;
            _pxCount = 0;
            _pxAcc = 0;

            if (dir == 3) return;

            int rrw = (int)(_trxreg & 0xFFF);
            int rrh = (int)((_trxreg >> 32) & 0xFFF);
            if (rrw == 0) rrw = 4096;
            if (rrh == 0) rrh = 4096;

            if (dir == 0)
            {
                _hostBase = (uint)((_bitbltbuf >> 32) & 0x3FFF);
                _hostBw = (uint)((_bitbltbuf >> 48) & 0x3F);
                _hostPsm = (uint)((_bitbltbuf >> 56) & 0x3F);
                if (_hostBw == 0) _hostBw = 1;
                _hostX = (int)((_trxpos >> 32) & 0x7FF);
                _hostY = (int)((_trxpos >> 48) & 0x7FF);
                _hostW = rrw;
                _hostH = rrh;
                _hostPx = 0;
                _hostPy = 0;
                _hostActive = true;
                return;
            }

            if (dir == 2)
            {
                uint sbase = (uint)(_bitbltbuf & 0x3FFF);
                uint sbw = (uint)((_bitbltbuf >> 16) & 0x3F);
                uint spsm = (uint)((_bitbltbuf >> 24) & 0x3F);
                uint dbase = (uint)((_bitbltbuf >> 32) & 0x3FFF);
                uint dbw = (uint)((_bitbltbuf >> 48) & 0x3F);
                uint dpsm = (uint)((_bitbltbuf >> 56) & 0x3F);
                if (sbw == 0) sbw = 1;
                if (dbw == 0) dbw = 1;
                int sx = (int)(_trxpos & 0x7FF);
                int sy = (int)((_trxpos >> 16) & 0x7FF);
                int dx = (int)((_trxpos >> 32) & 0x7FF);
                int dy = (int)((_trxpos >> 48) & 0x7FF);
                for (int j = 0; j < rrh; j++)
                    for (int i = 0; i < rrw; i++)
                        WritePixel(dpsm, dbase, dbw, dx + i, dy + j, ReadPixel(spsm, sbase, sbw, sx + i, sy + j));
                TransferWords += (long)rrw * rrh;
            }
        }

        private ulong _pxAcc;
        private int _pxCount;

        public void HostWrite64(ulong data)
        {
            if (!_hostActive) return;
            for (int k = 0; k < 8 && _hostActive; k++)
                HostByte((byte)(data >> (8 * k)));
        }

        public void HostWriteWord(uint word)
        {
            if (!_hostActive) return;
            for (int k = 0; k < 4 && _hostActive; k++)
                HostByte((byte)(word >> (8 * k)));
        }

        private void HostByte(byte b)
        {
            int bits = PixelBits(_hostPsm);
            if (bits == 4)
            {
                HostPixel((uint)(b & 0xF));
                if (_hostActive) HostPixel((uint)(b >> 4));
                return;
            }
            _pxAcc |= (ulong)b << (8 * _pxCount);
            _pxCount++;
            if (_pxCount * 8 >= bits)
            {
                uint value = (uint)_pxAcc;
                _pxAcc = 0;
                _pxCount = 0;
                HostPixel(value);
            }
        }

        private void HostPixel(uint value)
        {
            WritePixel(_hostPsm, _hostBase, _hostBw, _hostX + _hostPx, _hostY + _hostPy, value);
            TransferWords++;
            _hostPx++;
            if (_hostPx >= _hostW)
            {
                _hostPx = 0;
                _hostPy++;
                if (_hostPy >= _hostH) _hostActive = false;
            }
        }
    }
}
