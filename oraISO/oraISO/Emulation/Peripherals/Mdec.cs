using System;
using System.Collections.Generic;

namespace oraISO.Emulation.Peripherals
{
    /// <summary>
    /// MDEC dasar PS1: menerima RLE macroblock melalui DMA0 dan mengeluarkan
    /// bitmap hasil IDCT melalui DMA1. Cukup untuk video STR/FMVs umum.
    /// </summary>
    public sealed class Mdec
    {
        private const ushort EndBlock = 0xFE00;
        private readonly Queue<uint> _output = new Queue<uint>();
        private readonly List<ushort> _parameters = new List<ushort>();
        private readonly byte[] _quantLuma = new byte[64];
        private readonly byte[] _quantChroma = new byte[64];
        private readonly short[] _scale = new short[64];
        private int _command;
        private int _remaining;
        private bool _parameterBytes;
        private int _outputDepth;
        private bool _signedOutput;
        private bool _setBit15;
        private bool _dmaInEnabled;
        private bool _dmaOutEnabled;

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

        private static readonly double[,] Cosine = BuildCosine();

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
            return _output.Count > 0 ? _output.Dequeue() : 0;
        }

        public uint ReadStatus()
        {
            uint status = (uint)(_outputDepth & 3) << 25;
            if (_output.Count == 0) status |= 1u << 31;
            if (_remaining == 0) status |= 1u << 30;
            if (_remaining > 0) status |= 1u << 29;
            if (_dmaInEnabled && _remaining > 0) status |= 1u << 28;
            if (_dmaOutEnabled && _output.Count > 0) status |= 1u << 27;
            if (_signedOutput) status |= 1u << 24;
            if (_setBit15) status |= 1u << 23;
            status |= (uint)Math.Min(_remaining, 0xFFFF);
            return status;
        }

        public void WriteData(uint value)
        {
            if (_remaining > 0)
            {
                ConsumeWord(value);
                return;
            }
            StartCommand(value);
        }

        public void WriteDmaWord(uint value)
        {
            if (_remaining == 0 && IsCommand(value))
            {
                StartCommand(value);
                return;
            }
            if (_remaining > 0) ConsumeWord(value);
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
            _parameters.Clear();
            _command = 0;
            _remaining = 0;
            _parameterBytes = false;
        }

        private static bool IsCommand(uint value)
        {
            int command = (int)((value >> 29) & 7);
            return command >= 1 && command <= 3;
        }

        private void StartCommand(uint value)
        {
            _command = (int)((value >> 29) & 7);
            _outputDepth = (int)((value >> 27) & 3);
            _signedOutput = (value & (1u << 26)) != 0;
            _setBit15 = (value & (1u << 25)) != 0;
            _parameters.Clear();
            _parameterBytes = false;

            if (_command == 1)
                _remaining = (int)(value & 0xFFFF);
            else if (_command == 2)
            {
                _parameterBytes = true;
                _remaining = (value & 1) != 0 ? 64 : 32;
            }
            else if (_command == 3)
                _remaining = 64;
            else
                _remaining = 0;
        }

        private void ConsumeWord(uint value)
        {
            ConsumeHalfword((ushort)value);
            if (_remaining > 0) ConsumeHalfword((ushort)(value >> 16));
        }

        private void ConsumeHalfword(ushort value)
        {
            if (_remaining <= 0) return;
            if (_parameterBytes)
            {
                _parameters.Add((ushort)(value & 0xFF));
                if (_parameters.Count < _remaining) _parameters.Add((ushort)(value >> 8));
            }
            else
                _parameters.Add(value);

            _remaining--;
            if (_remaining == 0)
            {
                if (_command == 1) DecodeStream();
                else if (_command == 2) LoadQuantTables();
                else if (_command == 3) LoadScaleTable();
            }
        }

        private void LoadQuantTables()
        {
            int count = Math.Min(_parameters.Count, 128);
            for (int i = 0; i < Math.Min(64, count); i++) _quantLuma[i] = (byte)_parameters[i];
            for (int i = 64; i < count; i++) _quantChroma[i - 64] = (byte)_parameters[i];
        }

        private void LoadScaleTable()
        {
            for (int i = 0; i < 64 && i < _parameters.Count; i++) _scale[i] = (short)_parameters[i];
        }

        private void DecodeStream()
        {
            int position = 0;
            while (position < _parameters.Count)
            {
                int[][] blocks = new int[6][];
                for (int block = 0; block < 6; block++)
                {
                    blocks[block] = DecodeBlock(ref position, block >= 4 ? _quantChroma : _quantLuma);
                    if (blocks[block] == null) return;
                }
                EmitMacroblock(blocks);
            }
        }

        private int[] DecodeBlock(ref int position, byte[] quant)
        {
            if (position >= _parameters.Count) return null;
            int[] coefficients = new int[64];
            ushort first = _parameters[position++];
            if (first == EndBlock) return Idct(coefficients);

            int qscale = (first >> 10) & 0x3F;
            coefficients[0] = Sign10(first & 0x3FF) * (qscale == 0 ? 2 : quant[0]);
            int zig = 0;
            while (zig < 63 && position < _parameters.Count)
            {
                ushort code = _parameters[position++];
                if (code == EndBlock) break;
                int run = (code >> 10) & 0x3F;
                zig += run + 1;
                if (zig >= 64) break;
                int value = Sign10(code & 0x3FF);
                int scale = qscale == 0 ? 2 : quant[ZigZag[zig]] * qscale;
                coefficients[ZigZag[zig]] = value * scale / 8;
            }
            return Idct(coefficients);
        }

        private static int Sign10(int value)
        {
            return (value & 0x200) != 0 ? value - 0x400 : value;
        }

        private static int[] Idct(int[] coefficients)
        {
            var output = new int[64];
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    double sum = 0;
                    for (int v = 0; v < 8; v++)
                        for (int u = 0; u < 8; u++)
                        {
                            double cu = u == 0 ? 0.7071067811865476 : 1.0;
                            double cv = v == 0 ? 0.7071067811865476 : 1.0;
                            sum += cu * cv * coefficients[v * 8 + u] * Cosine[x, u] * Cosine[y, v];
                        }
                    output[y * 8 + x] = (int)Math.Round(sum / 4.0);
                }
            return output;
        }

        private void EmitMacroblock(int[][] blocks)
        {
            if (_outputDepth <= 1)
            {
                EmitMono(blocks[0]);
                return;
            }

            var bytes = new List<byte>();
            for (int block = 0; block < 4; block++)
            {
                int blockX = (block & 1) * 8;
                int blockY = (block >> 1) * 8;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int px = blockX + x;
                        int py = blockY + y;
                        int chromaIndex = (py >> 1) * 8 + (px >> 1);
                        int yy = blocks[block][y * 8 + x] + 128;
                        int cb = blocks[5][chromaIndex];
                        int cr = blocks[4][chromaIndex];
                        int r = Clamp8(yy + (1436 * cr >> 10));
                        int g = Clamp8(yy - (352 * cb >> 10) - (731 * cr >> 10));
                        int b = Clamp8(yy + (1815 * cb >> 10));

                        if (_outputDepth == 3)
                        {
                            ushort color = (ushort)((r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10));
                            if (_setBit15) color |= 0x8000;
                            bytes.Add((byte)color);
                            bytes.Add((byte)(color >> 8));
                        }
                        else
                        {
                            bytes.Add((byte)r);
                            bytes.Add((byte)g);
                            bytes.Add((byte)b);
                        }
                    }
            }
            EnqueueBytes(bytes);
        }

        private void EmitMono(int[] block)
        {
            var bytes = new List<byte>();
            if (_outputDepth == 1)
                for (int i = 0; i < 64; i++) bytes.Add((byte)Clamp8(block[i] + 128));
            else
                for (int i = 0; i < 64; i += 2)
                {
                    int a = Clamp8(block[i] + 128) >> 4;
                    int b = Clamp8(block[i + 1] + 128) >> 4;
                    bytes.Add((byte)(a | (b << 4)));
                }
            EnqueueBytes(bytes);
        }

        private void EnqueueBytes(List<byte> bytes)
        {
            for (int i = 0; i < bytes.Count; i += 4)
            {
                uint word = 0;
                for (int j = 0; j < 4 && i + j < bytes.Count; j++)
                    word |= (uint)bytes[i + j] << (j * 8);
                _output.Enqueue(word);
            }
        }

        private static int Clamp8(int value)
        {
            return value < 0 ? 0 : (value > 255 ? 255 : value);
        }

        private static double[,] BuildCosine()
        {
            var table = new double[8, 8];
            for (int x = 0; x < 8; x++)
                for (int u = 0; u < 8; u++)
                    table[x, u] = Math.Cos((2 * x + 1) * u * Math.PI / 16.0);
            return table;
        }
    }
}
