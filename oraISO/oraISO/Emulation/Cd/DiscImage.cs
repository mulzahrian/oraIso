using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace oraISO.Emulation.Cd
{
    /// <summary>
    /// Image disc PS1. Mendukung ISO cooked 2048 byte/sektor, image raw
    /// 2352 byte/sektor, dan cue sheet yang merujuk ke BIN data track.
    /// Semua sektor dikembalikan sebagai buffer raw 2352 byte.
    /// </summary>
    public sealed class DiscImage : IDisposable
    {
        private readonly FileStream _stream;
        private readonly bool _raw;
        private readonly long _baseOffset;
        private readonly int _sourceSectorSize;
        private readonly int _userOffset;

        public string Path { get; private set; }
        public int SectorCount { get; private set; }
        public bool IsRaw { get { return _raw; } }

        private DiscImage(string path, FileStream stream, bool raw, long baseOffset,
            int sourceSectorSize, int userOffset, int sectorCount)
        {
            Path = path;
            _stream = stream;
            _raw = raw;
            _baseOffset = baseOffset;
            _sourceSectorSize = sourceSectorSize;
            _userOffset = userOffset;
            SectorCount = sectorCount;
        }

        public static DiscImage Open(string path)
        {
            if (string.Equals(System.IO.Path.GetExtension(path), ".cue", StringComparison.OrdinalIgnoreCase))
                return OpenCue(path);

            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            bool raw = LooksRaw(fs);
            int sectorSize = raw ? 2352 : 2048;
            int count = (int)(fs.Length / sectorSize);
            return new DiscImage(path, fs, raw, 0, sectorSize, 24, count);
        }

        private sealed class CueTrack
        {
            public string FileName;
            public string Mode;
            public int Index01;
        }

        private static DiscImage OpenCue(string cuePath)
        {
            var tracks = new List<CueTrack>();
            string currentFile = null;
            CueTrack currentTrack = null;

            foreach (string rawLine in File.ReadAllLines(cuePath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                Match file = Regex.Match(line,
                    @"^FILE\s+(?:""(?<quoted>[^""]+)""|(?<plain>\S+))\s+\S+",
                    RegexOptions.IgnoreCase);
                if (file.Success)
                {
                    currentFile = file.Groups["quoted"].Success
                        ? file.Groups["quoted"].Value
                        : file.Groups["plain"].Value;
                    continue;
                }

                Match track = Regex.Match(line, @"^TRACK\s+\d+\s+(?<mode>\S+)", RegexOptions.IgnoreCase);
                if (track.Success)
                {
                    currentTrack = new CueTrack
                    {
                        FileName = currentFile,
                        Mode = track.Groups["mode"].Value.ToUpperInvariant(),
                        Index01 = 0
                    };
                    tracks.Add(currentTrack);
                    continue;
                }

                Match index = Regex.Match(line, @"^INDEX\s+01\s+(?<time>\d+:\d+:\d+)", RegexOptions.IgnoreCase);
                if (index.Success && currentTrack != null)
                    currentTrack.Index01 = ParseMsf(index.Groups["time"].Value);
            }

            CueTrack selected = null;
            for (int i = 0; i < tracks.Count; i++)
            {
                if (IsDataTrack(tracks[i].Mode))
                {
                    selected = tracks[i];
                    break;
                }
            }
            if (selected == null || string.IsNullOrEmpty(selected.FileName))
                throw new InvalidDataException("CUE tidak memiliki track data PS1.");

            int sourceSectorSize = CueSectorSize(selected.Mode);
            bool raw = sourceSectorSize == 2352;
            int userOffset = raw && selected.Mode.StartsWith("MODE1", StringComparison.OrdinalIgnoreCase) ? 16 : 24;
            string cueDirectory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(cuePath));
            string binPath = System.IO.Path.IsPathRooted(selected.FileName)
                ? selected.FileName
                : System.IO.Path.Combine(cueDirectory, selected.FileName);
            var fs = new FileStream(binPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            long baseOffset = (long)selected.Index01 * sourceSectorSize;
            long availableBytes = fs.Length - baseOffset;
            if (baseOffset < 0 || availableBytes < sourceSectorSize)
            {
                fs.Dispose();
                throw new InvalidDataException("INDEX 01 pada CUE berada di luar file BIN.");
            }

            long endSector = availableBytes / sourceSectorSize;
            for (int i = 0; i < tracks.Count; i++)
            {
                CueTrack next = tracks[i];
                if (next == selected || !string.Equals(next.FileName, selected.FileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (next.Index01 > selected.Index01)
                    endSector = Math.Min(endSector, next.Index01 - selected.Index01);
            }

            int sectorCount = (int)Math.Min((long)int.MaxValue, endSector);
            return new DiscImage(cuePath, fs, raw, baseOffset, sourceSectorSize, userOffset, sectorCount);
        }

        private static bool IsDataTrack(string mode)
        {
            return mode.StartsWith("MODE1/", StringComparison.OrdinalIgnoreCase) ||
                   mode.StartsWith("MODE2/", StringComparison.OrdinalIgnoreCase);
        }

        private static int CueSectorSize(string mode)
        {
            if (mode.EndsWith("/2352", StringComparison.OrdinalIgnoreCase)) return 2352;
            if (mode.EndsWith("/2048", StringComparison.OrdinalIgnoreCase)) return 2048;
            throw new InvalidDataException("Format track CUE tidak didukung: " + mode + ". Gunakan MODE2/2352.");
        }

        private static int ParseMsf(string value)
        {
            string[] p = value.Split(':');
            int minutes, seconds, frames;
            if (p.Length != 3 || !int.TryParse(p[0], out minutes) ||
                !int.TryParse(p[1], out seconds) || !int.TryParse(p[2], out frames) ||
                seconds < 0 || seconds >= 60 || frames < 0 || frames >= 75)
                throw new InvalidDataException("INDEX CUE tidak valid: " + value);
            return (minutes * 60 + seconds) * 75 + frames;
        }

        private static bool LooksRaw(FileStream stream)
        {
            long old = stream.Position;
            stream.Position = 0;
            byte[] head = new byte[12];
            int n = stream.Read(head, 0, 12);
            stream.Position = old;
            if (n != 12 || head[0] != 0x00 || head[11] != 0x00) return false;
            for (int i = 1; i <= 10; i++)
                if (head[i] != 0xFF) return false;
            return true;
        }

        /// <summary>Baca sektor sebagai buffer raw 2352 byte.</summary>
        public bool ReadRaw(int lba, byte[] buf)
        {
            if (lba < 0 || lba >= SectorCount)
            {
                Array.Clear(buf, 0, 2352);
                return false;
            }

            if (_raw)
            {
                _stream.Position = _baseOffset + (long)lba * _sourceSectorSize;
                ReadFully(buf, 0, 2352);
                return true;
            }

            // Cooked 2048-byte data: bangun sektor Mode 2 Form 1.
            Array.Clear(buf, 0, 2352);
            buf[0] = 0x00;
            for (int i = 1; i <= 10; i++) buf[i] = 0xFF;
            buf[11] = 0x00;
            int abs = lba + 150;
            buf[12] = ToBcd(abs / 75 / 60);
            buf[13] = ToBcd(abs / 75 % 60);
            buf[14] = ToBcd(abs % 75);
            buf[15] = 0x02;
            buf[16] = 0x00;
            buf[17] = 0x00;
            buf[18] = 0x08;
            buf[19] = 0x00;
            buf[20] = buf[16];
            buf[21] = buf[17];
            buf[22] = buf[18];
            buf[23] = buf[19];
            _stream.Position = _baseOffset + (long)lba * _sourceSectorSize;
            ReadFully(buf, 24, 2048);
            return true;
        }

        /// <summary>Baca 2048 byte data user dari sektor.</summary>
        public byte[] ReadUser(int lba)
        {
            byte[] raw = new byte[2352];
            if (!ReadRaw(lba, raw)) return null;
            byte[] data = new byte[2048];
            Buffer.BlockCopy(raw, _userOffset, data, 0, 2048);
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
