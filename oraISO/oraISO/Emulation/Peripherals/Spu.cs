using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace oraISO.Emulation.Peripherals
{
    /// <summary>
    /// SPU: 24 voice ADPCM dengan ADSR, SPU RAM, DMA, flag ENDX, IRQ SPU, loop-start flag,
    /// input CD (XA/CD-DA) dan mixer PCM ke perangkat suara Windows. Reverb, noise, dan
    /// pitch modulation belum ada.
    /// </summary>
    public sealed class Spu : IDisposable
    {
        private const int VoiceCount = 24;
        private const int SpuRamSize = 512 * 1024;
        private const int SampleRate = 44100;
        private const int CpuClock = 33868800;
        private const int PhaseAttack = 0, PhaseDecay = 1, PhaseSustain = 2, PhaseRelease = 3;

        private readonly InterruptController _irq;
        private readonly ushort[] _regs = new ushort[0x200];
        private readonly byte[] _ram = new byte[SpuRamSize];
        private readonly Voice[] _voices = new Voice[VoiceCount];
        private readonly AudioOutput _output;
        private readonly Queue<short> _xaQueue = new Queue<short>();
        private readonly short[] _mixBuffer = new short[2048 * 2];
        private int _mixFrames;
        private double _sampleAccumulator;
        private ushort _transferAddress;
        private int _currentTransferByte;
        private bool _irqFlag;

        public Spu(InterruptController irq)
        {
            _irq = irq;
            for (int i = 0; i < _voices.Length; i++) _voices[i] = new Voice();
            _output = new AudioOutput(SampleRate);
        }

        public uint Read(uint off, int size)
        {
            uint o = off & 0x3FE;
            if (o == 0x1A8)
                return size == 4 ? ReadDmaWord() : ReadDmaHalfword();
            uint lo = ReadReg(o);
            if (size == 4) return lo | (ReadReg((o + 2) & 0x3FE) << 16);
            return lo;
        }

        private uint ReadReg(uint o)
        {
            if (o == 0x1AE) return (uint)((_regs[0x1AA >> 1] & 0x3F) | (_irqFlag ? 0x40 : 0));   // SPUSTAT
            if (o == 0x19C || o == 0x19E)
            {
                // ENDX: voice yang sudah mencapai blok akhir
                int shift = o == 0x19E ? 16 : 0;
                uint bits = 0;
                for (int i = 0; i < 16 && i + shift < VoiceCount; i++)
                    if (_voices[i + shift].EndFlag) bits |= 1u << i;
                return bits;
            }
            if (o < 0x180 && (o & 0xF) == 0x0C)
                return (uint)_voices[o >> 4].EnvLevel;     // volume ADSR saat ini
            return _regs[o >> 1];
        }

        public void Write(uint off, uint value, int size)
        {
            uint o = off & 0x3FE;
            if (o == 0x1A8)
            {
                WriteDmaHalfword((ushort)value);
                if (size == 4) WriteDmaHalfword((ushort)(value >> 16));
                return;
            }
            WriteReg(o, (ushort)value);
            if (size == 4) WriteReg((o + 2) & 0x3FE, (ushort)(value >> 16));
        }

        private void WriteReg(uint o, ushort value)
        {
            if (o == 0x1A6)
            {
                _transferAddress = value;
                _currentTransferByte = (value << 3) & (SpuRamSize - 1);
                _regs[o >> 1] = value;
                return;
            }
            if (o == 0x19C || o == 0x19E || o == 0x1AE) return;   // read-only
            _regs[o >> 1] = value;
            if (o == 0x1AA && (value & 0x40) == 0) _irqFlag = false;   // matikan IRQ SPU = acknowledge
            else if (o == 0x188 || o == 0x18A) KeyOn(value, o == 0x18A ? 16 : 0);
            else if (o == 0x18C || o == 0x18E) KeyOff(value, o == 0x18E ? 16 : 0);
        }

        private void KeyOn(ushort mask, int shift)
        {
            for (int i = 0; i < 16 && i + shift < VoiceCount; i++)
                if ((mask & (1 << i)) != 0) StartVoice(i + shift);
        }

        private void KeyOff(ushort mask, int shift)
        {
            for (int i = 0; i < 16 && i + shift < VoiceCount; i++)
                if ((mask & (1 << i)) != 0)
                {
                    Voice v = _voices[i + shift];
                    if (v.Active)
                    {
                        v.EnvPhase = PhaseRelease;
                        v.EnvCounter = 0;
                    }
                }
        }

        private void StartVoice(int index)
        {
            Voice v = _voices[index];
            int baseOffset = index * 0x10;
            v.Active = true;
            v.EndFlag = false;
            v.Address = (ReadRegister(baseOffset + 0x06) << 3) & (SpuRamSize - 1);
            v.RepeatAddress = (ReadRegister(baseOffset + 0x0E) << 3) & (SpuRamSize - 1);
            v.Pitch = ReadRegister(baseOffset + 0x04);
            v.Phase = 0;
            v.SampleIndex = 28;
            v.Previous1 = 0;
            v.Previous2 = 0;
            v.EnvPhase = PhaseAttack;
            v.EnvLevel = 0;
            v.EnvCounter = 0;
        }

        private ushort ReadRegister(int byteOffset)
        {
            return _regs[(byteOffset & 0x3FE) >> 1];
        }

        private void CheckIrq(int byteAddress)
        {
            ushort control = _regs[0x1AA >> 1];
            if ((control & 0x8040) != 0x8040) return;        // SPU enable + IRQ enable
            if ((byteAddress >> 3) != _regs[0x1A4 >> 1]) return;
            if (_irqFlag) return;
            _irqFlag = true;
            _irq.Raise(InterruptController.Spu);
        }

        public uint ReadDmaWord()
        {
            uint low = ReadDmaHalfword();
            uint high = ReadDmaHalfword();
            return low | (high << 16);
        }

        public void WriteDmaWord(uint value)
        {
            WriteDmaHalfword((ushort)value);
            WriteDmaHalfword((ushort)(value >> 16));
        }

        private ushort ReadDmaHalfword()
        {
            int address = _currentTransferByte & (SpuRamSize - 2);
            CheckIrq(address);
            ushort value = (ushort)(_ram[address] | (_ram[address + 1] << 8));
            _currentTransferByte = (_currentTransferByte + 2) & (SpuRamSize - 1);
            return value;
        }

        private void WriteDmaHalfword(ushort value)
        {
            int address = _currentTransferByte & (SpuRamSize - 2);
            CheckIrq(address);
            _ram[address] = (byte)value;
            _ram[address + 1] = (byte)(value >> 8);
            _currentTransferByte = (_currentTransferByte + 2) & (SpuRamSize - 1);
        }

        public void Tick(int cycles)
        {
            if (cycles <= 0) return;
            _sampleAccumulator += (double)cycles * SampleRate / CpuClock;
            while (_sampleAccumulator >= 1.0)
            {
                _sampleAccumulator -= 1.0;
                MixOneFrame();
            }
        }

        private void MixOneFrame()
        {
            int left = 0;
            int right = 0;

            // input CD (XA / CD-DA): hanya terdengar jika CD audio enable (SPUCNT bit 0) menyala
            if (_xaQueue.Count >= 2)
            {
                int cdLeft = _xaQueue.Dequeue();
                int cdRight = _xaQueue.Dequeue();
                if ((_regs[0x1AA >> 1] & 1) != 0)
                {
                    left += cdLeft * (short)_regs[0x1B0 >> 1] >> 15;
                    right += cdRight * (short)_regs[0x1B2 >> 1] >> 15;
                }
            }

            for (int i = 0; i < VoiceCount; i++)
            {
                Voice v = _voices[i];
                if (!v.Active) continue;

                short sample = NextSample(v);
                StepEnvelope(v, i);
                if (!v.Active) continue;

                int baseOffset = i * 0x10;
                int volumeLeft = DecodeVolume(ReadRegister(baseOffset));
                int volumeRight = DecodeVolume(ReadRegister(baseOffset + 0x02));
                int shaped = sample * v.EnvLevel >> 15;
                left += shaped * volumeLeft >> 15;
                right += shaped * volumeRight >> 15;

                int pitch = v.Pitch > 0x3FFF ? 0x3FFF : v.Pitch;
                v.Phase += pitch / 4096.0;
                while (v.Phase >= 1.0)
                {
                    v.Phase -= 1.0;
                    v.SampleIndex++;
                    if (v.SampleIndex >= 28) DecodeBlock(v);
                    if (!v.Active) break;
                }
            }

            left = (int)((long)left * DecodeVolume(_regs[0x180 >> 1]) >> 15);
            right = (int)((long)right * DecodeVolume(_regs[0x182 >> 1]) >> 15);

            if (_mixFrames == _mixBuffer.Length / 2) FlushMixBuffer();
            _mixBuffer[_mixFrames * 2] = Clamp16(left);
            _mixBuffer[_mixFrames * 2 + 1] = Clamp16(right);
            _mixFrames++;
        }

        /// <summary>
        /// Menambahkan PCM hasil decode XA CD-ROM ke input CD SPU. Data diubah
        /// ke 44.1 kHz agar dapat dicampur dengan voice SPU biasa.
        /// </summary>
        public void QueueXaPcm(short[] samples, int sourceRate, bool stereo)
        {
            if (samples == null || samples.Length == 0 || sourceRate <= 0) return;
            int channels = stereo ? 2 : 1;
            int sourceFrames = samples.Length / channels;
            if (sourceFrames == 0) return;

            int outputFrames = (int)((long)sourceFrames * SampleRate / sourceRate);
            for (int i = 0; i < outputFrames; i++)
            {
                double sourcePosition = (double)i * sourceRate / SampleRate;
                int sourceIndex = (int)sourcePosition;
                if (sourceIndex >= sourceFrames) sourceIndex = sourceFrames - 1;
                int nextIndex = Math.Min(sourceIndex + 1, sourceFrames - 1);
                double fraction = sourcePosition - sourceIndex;
                short left = Interpolate(samples[sourceIndex * channels], samples[nextIndex * channels], fraction);
                short right = stereo
                    ? Interpolate(samples[sourceIndex * 2 + 1], samples[nextIndex * 2 + 1], fraction)
                    : left;

                // Keep a short safety buffer if the emulation temporarily runs
                // faster than the Windows audio device.
                while (_xaQueue.Count > SampleRate * 6) _xaQueue.Dequeue();
                _xaQueue.Enqueue(left);
                _xaQueue.Enqueue(right);
            }
        }

        /// <summary>CD-DA: satu sektor audio raw 2352 byte = 588 frame stereo 16-bit 44.1 kHz.</summary>
        public void QueueCddaSector(byte[] raw)
        {
            while (_xaQueue.Count > SampleRate * 2) _xaQueue.Dequeue();
            for (int i = 0; i + 3 < 2352; i += 4)
            {
                _xaQueue.Enqueue((short)(raw[i] | (raw[i + 1] << 8)));
                _xaQueue.Enqueue((short)(raw[i + 2] | (raw[i + 3] << 8)));
            }
        }

        private static short Interpolate(short a, short b, double fraction)
        {
            return Clamp16((int)(a + (b - a) * fraction));
        }

        /// <summary>Volume tetap 15-bit (-0x8000..0x7FFE). Mode sweep didekati dengan volume penuh.</summary>
        private static int DecodeVolume(ushort value)
        {
            if ((value & 0x8000) != 0) return 0x7FFE;
            return (short)(value << 1);
        }

        private short NextSample(Voice v)
        {
            if (v.SampleIndex >= 28) DecodeBlock(v);
            return v.Samples[v.SampleIndex];
        }

        // ------------------------------------------------------------ ADSR

        private void StepEnvelope(Voice v, int index)
        {
            int baseOffset = index * 0x10;
            ushort adsr1 = ReadRegister(baseOffset + 0x08);
            ushort adsr2 = ReadRegister(baseOffset + 0x0A);

            bool exponential, decrease;
            int shift, step;
            switch (v.EnvPhase)
            {
                case PhaseAttack:
                    exponential = (adsr1 & 0x8000) != 0;
                    decrease = false;
                    shift = (adsr1 >> 10) & 0x1F;
                    step = 7 - ((adsr1 >> 8) & 3);
                    break;
                case PhaseDecay:
                    exponential = true;
                    decrease = true;
                    shift = (adsr1 >> 4) & 0xF;
                    step = -8;
                    break;
                case PhaseSustain:
                    exponential = (adsr2 & 0x8000) != 0;
                    decrease = (adsr2 & 0x4000) != 0;
                    shift = (adsr2 >> 8) & 0x1F;
                    step = decrease ? -8 + ((adsr2 >> 6) & 3) : 7 - ((adsr2 >> 6) & 3);
                    break;
                default:
                    exponential = (adsr2 & 0x20) != 0;
                    decrease = true;
                    shift = adsr2 & 0x1F;
                    step = -8;
                    break;
            }

            int cycles = 1 << Math.Max(0, shift - 11);
            int stepValue = step << Math.Max(0, 11 - shift);
            if (exponential)
            {
                if (!decrease && v.EnvLevel > 0x6000) cycles <<= 2;
                if (decrease) stepValue = (stepValue * v.EnvLevel) >> 15;
            }

            if (++v.EnvCounter >= cycles)
            {
                v.EnvCounter = 0;
                int level = v.EnvLevel + stepValue;
                v.EnvLevel = level < 0 ? 0 : (level > 0x7FFF ? 0x7FFF : level);
            }

            switch (v.EnvPhase)
            {
                case PhaseAttack:
                    if (v.EnvLevel >= 0x7FFF) { v.EnvPhase = PhaseDecay; v.EnvCounter = 0; }
                    break;
                case PhaseDecay:
                    if (v.EnvLevel <= ((adsr1 & 0xF) + 1) * 0x800) { v.EnvPhase = PhaseSustain; v.EnvCounter = 0; }
                    break;
                case PhaseRelease:
                    if (v.EnvLevel <= 0) { v.Active = false; v.EnvLevel = 0; }
                    break;
            }
        }

        // ------------------------------------------------------------ ADPCM

        private void DecodeBlock(Voice v)
        {
            int address = v.Address & (SpuRamSize - 16);
            CheckIrq(address);
            byte header = _ram[address];
            byte flags = _ram[address + 1];
            int range = header & 0x0F;
            int filter = (header >> 4) & 0x0F;
            if (range > 12) range = 12;
            if (filter > 4) filter = 0;

            if ((flags & 4) != 0) v.RepeatAddress = address;     // loop start

            int f1 = Filter1[filter];
            int f2 = Filter2[filter];
            for (int i = 0; i < 28; i++)
            {
                byte packed = _ram[address + 2 + (i >> 1)];
                int nibble = (i & 1) == 0 ? packed & 0x0F : packed >> 4;
                if ((nibble & 8) != 0) nibble -= 16;
                int sample = (nibble << 12) >> range;
                sample += (v.Previous1 * f1 + v.Previous2 * f2 + 32) >> 6;
                sample = Clamp16(sample);
                v.Samples[i] = (short)sample;
                v.Previous2 = v.Previous1;
                v.Previous1 = sample;
            }

            if ((flags & 1) != 0)
            {
                v.EndFlag = true;
                if ((flags & 2) != 0)
                {
                    v.Address = v.RepeatAddress;
                    v.SampleIndex = 0;
                }
                else
                {
                    v.Active = false;
                    v.EnvLevel = 0;
                    v.SampleIndex = 0;
                }
            }
            else
            {
                v.Address = (address + 16) & (SpuRamSize - 1);
                v.SampleIndex = 0;
            }
        }

        private void FlushMixBuffer()
        {
            if (_mixFrames == 0) return;
            _output.Write(_mixBuffer, _mixFrames);
            _mixFrames = 0;
        }

        private static short Clamp16(int value)
        {
            if (value > short.MaxValue) return short.MaxValue;
            if (value < short.MinValue) return short.MinValue;
            return (short)value;
        }

        public void Dispose()
        {
            FlushMixBuffer();
            _output.Dispose();
        }

        private sealed class Voice
        {
            public bool Active;
            public bool EndFlag;
            public int Address;
            public int RepeatAddress;
            public ushort Pitch;
            public double Phase;
            public int SampleIndex = 28;
            public int Previous1;
            public int Previous2;
            public int EnvPhase;
            public int EnvLevel;
            public int EnvCounter;
            public readonly short[] Samples = new short[28];
        }

        private static readonly int[] Filter1 = { 0, 60, 115, 98, 122 };
        private static readonly int[] Filter2 = { 0, 0, -52, -55, -60 };

        private sealed class AudioOutput : IDisposable
        {
            private const uint CallbackFunction = 0x00030000;
            private const uint WaveOutDone = 0x3BD;
            private const int BufferCount = 8;
            private const int FramesPerBuffer = 2048;
            private readonly object _sync = new object();
            private readonly WaveOutProc _callback;
            private readonly Buffer[] _buffers = new Buffer[BufferCount];
            private IntPtr _handle;
            private bool _open;

            public AudioOutput(int sampleRate)
            {
                _callback = Callback;
                try
                {
                    WaveFormat format = new WaveFormat
                    {
                        FormatTag = 1,
                        Channels = 2,
                        SamplesPerSecond = (uint)sampleRate,
                        AverageBytesPerSecond = (uint)(sampleRate * 4),
                        BlockAlign = 4,
                        BitsPerSample = 16
                    };
                    if (waveOutOpen(out _handle, 0xFFFFFFFF, ref format, _callback, UIntPtr.Zero, CallbackFunction) != 0)
                        return;

                    for (int i = 0; i < _buffers.Length; i++)
                    {
                        _buffers[i] = new Buffer(FramesPerBuffer * 4);
                        _buffers[i].Prepare(_handle);
                    }
                    _open = true;
                }
                catch (Exception)
                {
                    Close();
                }
            }

            public void Write(short[] samples, int frames)
            {
                if (!_open) return;
                Buffer free;
                lock (_sync)
                {
                    free = null;
                    for (int i = 0; i < _buffers.Length; i++)
                    {
                        if (!_buffers[i].InUse)
                        {
                            free = _buffers[i];
                            break;
                        }
                    }
                    if (free == null) return;
                    free.Copy(samples, frames);
                    free.InUse = true;
                }

                // Jangan menahan _sync saat masuk ke driver audio. Beberapa
                // driver dapat memanggil callback ketika waveOutWrite kembali.
                if (waveOutWrite(_handle, free.HeaderPtr, (uint)Marshal.SizeOf(typeof(WaveHeader))) != 0)
                {
                    lock (_sync)
                        free.InUse = false;
                }
            }

            private void Callback(IntPtr handle, uint message, UIntPtr instance, IntPtr parameter1, IntPtr parameter2)
            {
                if (message != WaveOutDone || parameter1 == IntPtr.Zero) return;
                lock (_sync)
                {
                    for (int i = 0; i < _buffers.Length; i++)
                    {
                        if (_buffers[i].HeaderPtr == parameter1)
                        {
                            _buffers[i].InUse = false;
                            break;
                        }
                    }
                }
            }

            private void Close()
            {
                lock (_sync)
                {
                    if (_handle != IntPtr.Zero)
                    {
                        waveOutReset(_handle);
                        for (int i = 0; i < _buffers.Length; i++)
                            if (_buffers[i] != null) _buffers[i].Dispose(_handle);
                        waveOutClose(_handle);
                        _handle = IntPtr.Zero;
                    }
                    _open = false;
                }
            }

            public void Dispose()
            {
                Close();
            }

            private sealed class Buffer
            {
                private readonly byte[] _data;
                private GCHandle _dataHandle;
                private GCHandle _headerHandle;
                public readonly IntPtr HeaderPtr;
                public bool InUse;

                public Buffer(int bytes)
                {
                    _data = new byte[bytes];
                    _dataHandle = GCHandle.Alloc(_data, GCHandleType.Pinned);
                    WaveHeader header = new WaveHeader { Data = _dataHandle.AddrOfPinnedObject() };
                    _headerHandle = GCHandle.Alloc(header, GCHandleType.Pinned);
                    HeaderPtr = _headerHandle.AddrOfPinnedObject();
                }

                public void Prepare(IntPtr handle)
                {
                    waveOutPrepareHeader(handle, HeaderPtr, (uint)Marshal.SizeOf(typeof(WaveHeader)));
                }

                public void Copy(short[] samples, int frames)
                {
                    int bytes = frames * 4;
                    System.Buffer.BlockCopy(samples, 0, _data, 0, bytes);
                    WaveHeader header = (WaveHeader)Marshal.PtrToStructure(HeaderPtr, typeof(WaveHeader));
                    header.BufferLength = (uint)bytes;
                    header.BytesRecorded = (uint)bytes;
                    Marshal.StructureToPtr(header, HeaderPtr, false);
                }

                public void Dispose(IntPtr handle)
                {
                    waveOutUnprepareHeader(handle, HeaderPtr, (uint)Marshal.SizeOf(typeof(WaveHeader)));
                    if (_headerHandle.IsAllocated) _headerHandle.Free();
                    if (_dataHandle.IsAllocated) _dataHandle.Free();
                }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct WaveFormat
            {
                public ushort FormatTag;
                public ushort Channels;
                public uint SamplesPerSecond;
                public uint AverageBytesPerSecond;
                public ushort BlockAlign;
                public ushort BitsPerSample;
                public ushort ExtraSize;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct WaveHeader
            {
                public IntPtr Data;
                public uint BufferLength;
                public uint BytesRecorded;
                public IntPtr User;
                public uint Flags;
                public uint Loops;
                public IntPtr Next;
                public IntPtr Reserved;
            }

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate void WaveOutProc(IntPtr handle, uint message, UIntPtr instance, IntPtr parameter1, IntPtr parameter2);

            [DllImport("winmm.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int waveOutOpen(out IntPtr handle, uint deviceId, ref WaveFormat format, WaveOutProc callback, UIntPtr instance, uint flags);

            [DllImport("winmm.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);

            [DllImport("winmm.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int waveOutWrite(IntPtr handle, IntPtr header, uint size);

            [DllImport("winmm.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);

            [DllImport("winmm.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int waveOutReset(IntPtr handle);

            [DllImport("winmm.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int waveOutClose(IntPtr handle);
        }
    }
}
