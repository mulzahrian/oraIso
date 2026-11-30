using System;
using System.IO;

namespace oraISO.Emulation.Cd
{
    /// <summary>
    /// Image disc PS1 satu track. Mendukung:
    ///  - ISO "cooked" 2048 byte/sektor
    ///  - image raw 2352 byte/sektor (.bin / .img / .iso mentah)
    /// Semua sektor dipresentasikan sebagai sektor raw 2352 byte (Mode 2, data user di offset 24).
    /// </summary>
    public sealed class DiscImage : IDisposable
    {
        private readonly FileStream _stream;
        private readonly bool _raw;

        public string Path { get; private set; }
        public int SectorCount { get; private set; }
        public bool IsRaw { get { return _raw; } }

        private DiscImage(string path, FileStream stream, bool raw)
        {
            Path = path;
            _stream = stream;
            _raw = raw;
            SectorCount = (int)(stream.Length / (raw ? 2352 : 2048));
        }

        public static DiscImage Open(string path)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] head = new byte[12];
            int n = fs.Read(head, 0, 12);
            bool raw = n == 12 && head[0] == 0x00 && head[11] == 0x00;
            for (int i = 1; i <= 10 && raw; i++)
                if (head[i] != 0xFF) raw = false;
            return new DiscImage(path, fs, raw);
        }

        /// <summary>Baca sektor sebagai buffer raw 2352 byte. Return false jika di luar disc.</summary>
        public bool ReadRaw(int lba, byte[] buf)
        {
            if (lba < 0 || lba >= SectorCount)
            {
                Array.Clear(buf, 0, 2352);
                return false;
            }

            if (_raw)
            {
                _stream.Position = (long)lba * 2352;
                ReadFully(buf, 0, 2352);
                return true;
            }

            // ISO 2048: bangun sektor Mode 2 Form 1 palsu
            Array.Clear(buf, 0, 2352);
            buf[0] = 0x00;
            for (int i = 1; i <= 10; i++) buf[i] = 0xFF;
            buf[11] = 0x00;
            int abs = lba + 150;
            buf[12] = ToBcd(abs / 75 / 60);
            buf[13] = ToBcd(abs / 75 % 60);
            buf[14] = ToBcd(abs % 75);
            buf[15] = 0x02;
            // subheader (16..23) = 0
            _stream.Position = (long)lba * 2048;
            ReadFully(buf, 24, 2048);
            return true;
        }

        /// <summary>Baca 2048 byte data user dari sektor.</summary>
        public byte[] ReadUser(int lba)
        {
            byte[] raw = new byte[2352];
            if (!ReadRaw(lba, raw)) return null;
            byte[] data = new byte[2048];
            Buffer.BlockCopy(raw, 24, data, 0, 2048);
            return data;
        }

        private void ReadFully(byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int r = _stream.Read(buf, offset + total, count - total);
                if (r <= 0) break;
                total += r;
            }
        }

        private static byte ToBcd(int v)
        {
            return (byte)(((v / 10) << 4) | (v % 10));
        }

        public void Dispose()
        {
            _stream.Dispose();
        }
    }
}
