using System;
using System.Collections.Generic;

namespace oraISO.Emulation.Peripherals
{
    /// <summary>
    /// MDEC PS1. Menerima command + bitstream RLE lewat DMA0 / port data, men-decode
    /// macroblock (IDCT + konversi YCbCr -> RGB) dan menyimpan hasilnya di FIFO output untuk DMA1.
    /// Urutan blok macroblock berwarna: Cr, Cb, Y1, Y2, Y3, Y4. Output 15/24-bit berupa
    /// 16x16 piksel raster per macroblock; output 4/8-bit monokrom berupa blok 8x8.
    /// </summary>
    public sealed class Mdec
    {
        private const ushort EndBlock = 0xFE00;

        private readonly Queue<uint> _output = new Queue<uint>();
        private readonly List<uint> _params = new List<uint>();
        private readonly byte[] _quantLuma = new byte[64];
        private readonly byte[] _quantChroma = new byte[64];
        private readonly short[] _scale = new short[64];

        private int _command;
        private int _wordsLeft;
        private int _outputDepth;
        private bool _signedOutput;
        private bool _setBit15;
        private bool _dmaInEnabled;
        private bool _dmaOutEnabled;

        // blok & buffer kerja (dipakai ulang agar tidak membebani GC)
        private readonly int[][] _blocks = { new int[64], new int[64], new int[64], new int[64], new int[64], new int[64] };
        private readonly int[] _tmp = new int[64];
        private readonly double[] _row = new double[8];
        private readonly byte[] _pixels = new byte[16 * 16 * 3];

        private static readonly int[] ZigZag =
        {
             0,  1,  8, 16,  9,  2,  3, 10,
            17, 24, 32, 25, 18, 11,  4,  5,
            12, 19, 26, 33, 40, 48, 41, 34,
            27, 20, 13,  6,  7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36,
            29, 22, 15, 23, 30, 37, 44, 51,
            58, 59, 52, 45, 38, 31, 39, 46,
            53, 60, 61, 54, 47, 55, 62, 63
        };

        // Idct[x, u] = c(u) / 2 * cos((2x + 1) u pi / 16)
        private static readonly double[,] Idct = BuildIdct();

        public Mdec()
        {
            for (int i = 0; i < 64; i++)
            {
                _quantLuma[i] = 1;
                _quantChroma[i] = 1;
                _scale[i] = 1;
            }
        }

        public uint ReadData()
        {
            if (_output.Count == 0) { StatEmptyReads++; return 0; }
            StatOutWords++;
            return _output.Dequeue();
        }

        // statistik untuk log diagnostik
        public int StatDecodeCommands, StatMacroblocks, StatInWords, StatOutWords, StatEmptyReads;

        public void ResetStats()
        {
            StatDecodeCommands = StatMacroblocks = StatInWords = StatOutWords = StatEmptyReads = 0;
        }

        public string DescribeState()
        {
            return "wordsLeft=" + _wordsLeft + " queued=" + _output.Count + " depth=" + _outputDepth +
                   " dmaIn=" + (_dmaInEnabled ? "Y" : "N") + " dmaOut=" + (_dmaOutEnabled ? "Y" : "N");
        }

        public uint ReadStatus()
        {
            uint status = 0;
            if (_output.Count == 0) status |= 1u << 31;
            if (_wordsLeft > 0) status |= 1u << 29;                          // command sibuk menerima parameter
            if (_dmaInEnabled) status |= 1u << 28;                           // minta data DMA0
            if (_dmaOutEnabled && _output.Count > 0) status |= 1u << 27;     // data siap untuk DMA1
            status |= (uint)(_outputDepth & 3) << 25;
            if (_signedOutput) status |= 1u << 24;
            if (_setBit15) status |= 1u << 23;
            status |= 4u << 16;                                              // blok aktif (Y1)
            status |= (uint)((_wordsLeft - 1) & 0xFFFF);
            return status;
        }

        public void WriteData(uint value)
        {
            StatInWords++;
            if (_wordsLeft > 0)
            {
                _params.Add(value);
                if (--_wordsLeft == 0) FinishCommand();
                return;
            }
            StartCommand(value);
        }

        public void WriteDmaWord(uint value)
        {
            WriteData(value);
        }

        public void WriteControl(uint value)
        {
            if ((value & 0x80000000u) != 0) Reset();
            _dmaInEnabled = (value & 0x40000000u) != 0;
            _dmaOutEnabled = (value & 0x20000000u) != 0;
        }

        private void Reset()
        {
            _output.Clear();
            _params.Clear();
            _command = 0;
            _wordsLeft = 0;
        }

        private void StartCommand(uint value)
        {
            _command = (int)((value >> 29) & 7);
            _params.Clear();

            switch (_command)
            {
                case 1:
                    StatDecodeCommands++;
                    _outputDepth = (int)((value >> 27) & 3);
                    _signedOutput = (value & (1u << 26)) != 0;
                    _setBit15 = (value & (1u << 25)) != 0;
                    _wordsLeft = (int)(value & 0xFFFF);
                    break;
                case 2:
                    _wordsLeft = (value & 1) != 0 ? 32 : 16;     // 64 byte luma (+ 64 byte chroma)
                    break;
                case 3:
                    _wordsLeft = 32;                              // 64 halfword scale table
                    break;
                default:
                    _wordsLeft = 0;
                    break;
            }
        }

        private void FinishCommand()
        {
            switch (_command)
            {
                case 1: DecodeStream(); break;
                case 2: LoadQuantTables(); break;
                case 3: LoadScaleTable(); break;
            }
            _params.Clear();
        }

        private void LoadQuantTables()
        {
            for (int i = 0; i < 64; i++) _quantLuma[i] = GetByte(i);
            if (_params.Count >= 32)
                for (int i = 0; i < 64; i++) _quantChroma[i] = GetByte(64 + i);
        }

        private byte GetByte(int index)
        {
            return (byte)(_params[index >> 2] >> ((index & 3) * 8));
        }

        private void LoadScaleTable()
        {
            for (int i = 0; i < 64; i++)
                _scale[i] = (short)(_params[i >> 1] >> ((i & 1) * 16));
        }

        // ------------------------------------------------------------ decode

        private void DecodeStream()
        {
            int total = _params.Count * 2;
            ushort[] hw = new ushort[total];
            for (int i = 0; i < _params.Count; i++)
            {
                hw[i * 2] = (ushort)_params[i];
                hw[i * 2 + 1] = (ushort)(_params[i] >> 16);
            }

            int pos = 0;
            bool color = _outputDepth >= 2;
            while (pos < total)
            {
                if (color)
                {
                    bool ok = true;
                    for (int b = 0; b < 6 && ok; b++)
                        ok = DecodeBlock(hw, ref pos, _blocks[b], b < 2 ? _quantChroma : _quantLuma);
                    if (!ok) return;
                    EmitColorMacroblock();
                }
                else
                {
                    if (!DecodeBlock(hw, ref pos, _blocks[0], _quantLuma)) return;
                    EmitMonoBlock(_blocks[0]);
                }
            }
        }

        private static int Sign10(int value)
        {
            return (value & 0x200) != 0 ? value - 0x400 : value;
        }

        private bool DecodeBlock(ushort[] hw, ref int pos, int[] block, byte[] quant)
        {
            // lewati padding sebelum blok
            while (pos < hw.Length && hw[pos] == EndBlock) pos++;
            if (pos >= hw.Length) return false;

            Array.Clear(block, 0, 64);
            ushort n = hw[pos++];
            int qscale = (n >> 10) & 0x3F;
            int k = 0;
            int val = Sign10(n & 0x3FF) * quant[0];

            for (;;)
            {
                if (qscale == 0) val = Sign10(n & 0x3FF) * 2;
                if (val < -0x400) val = -0x400;
                else if (val > 0x3FF) val = 0x3FF;
                if (qscale > 0) block[ZigZag[k]] = val;
                else block[k] = val;

                if (pos >= hw.Length) break;
                n = hw[pos++];
                k += ((n >> 10) & 0x3F) + 1;
                if (k > 63) break;
                val = (Sign10(n & 0x3FF) * quant[k] * qscale + 4) / 8;
            }

            InverseDct(block);
            return true;
        }

        private void InverseDct(int[] block)
        {
            // pass 1: baris (frekuensi horizontal u -> posisi x)
            for (int v = 0; v < 8; v++)
            {
                for (int x = 0; x < 8; x++)
                {
                    double sum = 0;
                    for (int u = 0; u < 8; u++) sum += block[v * 8 + u] * Idct[x, u];
                    _row[x] = sum;
                }
                for (int x = 0; x < 8; x++) _tmp[v * 8 + x] = (int)Math.Round(_row[x] * 1024.0);
            }
            // pass 2: kolom (frekuensi vertikal v -> posisi y)
            for (int x = 0; x < 8; x++)
            {
                for (int y = 0; y < 8; y++)
                {
                    double sum = 0;
                    for (int v = 0; v < 8; v++) sum += _tmp[v * 8 + x] * Idct[y, v];
                    int r = (int)Math.Round(sum / 1024.0);
                    block[y * 8 + x] = r < -128 ? -128 : (r > 127 ? 127 : r);
                }
            }
        }

        private void EmitColorMacroblock()
        {
            int[] cr = _blocks[0];
            int[] cb = _blocks[1];
            bool depth24 = _outputDepth == 2;
            int bias = _signedOutput ? 0 : 128;

            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    int blockIndex = 2 + (y >> 3) * 2 + (x >> 3);
                    int yy = _blocks[blockIndex][(y & 7) * 8 + (x & 7)];
                    int ci = (x >> 1) + (y >> 1) * 8;
                    int rr = cr[ci];
                    int bb = cb[ci];
                    int gg = (int)(-0.3437f * bb + -0.7143f * rr);
                    rr = (int)(1.402f * rr);
                    bb = (int)(1.772f * bb);

                    int r = Clamp(yy + rr) + bias;
                    int g = Clamp(yy + gg) + bias;
                    int b = Clamp(yy + bb) + bias;

                    if (depth24)
                    {
                        int o = (y * 16 + x) * 3;
                        _pixels[o] = (byte)r;
                        _pixels[o + 1] = (byte)g;
                        _pixels[o + 2] = (byte)b;
                    }
                    else
                    {
                        int color = ((r & 0xFF) >> 3) | (((g & 0xFF) >> 3) << 5) | (((b & 0xFF) >> 3) << 10);
                        if (_setBit15) color |= 0x8000;
                        int o = (y * 16 + x) * 2;
                        _pixels[o] = (byte)color;
                        _pixels[o + 1] = (byte)(color >> 8);
                    }
                }
            }

            EnqueueBytes(_pixels, depth24 ? 768 : 512);
        }

        private void EmitMonoBlock(int[] block)
        {
            int bias = _signedOutput ? 0 : 128;
            if (_outputDepth == 1)
            {
                for (int i = 0; i < 64; i++) _pixels[i] = (byte)(block[i] + bias);
                EnqueueBytes(_pixels, 64);
            }
            else
            {
                for (int i = 0; i < 32; i++)
                {
                    int a = (block[i * 2] + bias) & 0xFF;
                    int b = (block[i * 2 + 1] + bias) & 0xFF;
                    _pixels[i] = (byte)((a >> 4) | ((b >> 4) << 4));
                }
                EnqueueBytes(_pixels, 32);
            }
        }

        private void EnqueueBytes(byte[] bytes, int count)
        {
            StatMacroblocks++;
            for (int i = 0; i < count; i += 4)
            {
                uint word = (uint)bytes[i] | ((uint)bytes[i + 1] << 8) | ((uint)bytes[i + 2] << 16) | ((uint)bytes[i + 3] << 24);
                _output.Enqueue(word);
            }
        }

        private static int Clamp(int value)
        {
            return value < -128 ? -128 : (value > 127 ? 127 : value);
        }

        private static double[,] BuildIdct()
        {
            var table = new double[8, 8];
            for (int x = 0; x < 8; x++)
                for (int u = 0; u < 8; u++)
                {
                    double c = u == 0 ? 0.7071067811865476 : 1.0;
                    table[x, u] = c * 0.5 * Math.Cos((2 * x + 1) * u * Math.PI / 16.0);
                }
            return table;
        }
    }
}
