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
        private readonly string _temporaryPath;
        private readonly List<DiscTrack> _tracks = new List<DiscTrack>();
        private readonly List<AudioSource> _audioSources = new List<AudioSource>();

        public string Path { get; private set; }
        public int SectorCount { get; private set; }
        public bool IsRaw { get { return _raw; } }

        /// <summary>Total sektor seluruh disc (data + audio), LBA 0 = awal track data.</summary>
        public int TotalSectors { get; private set; }
        public IList<DiscTrack> Tracks { get { return _tracks; } }

        public sealed class DiscTrack
        {
            public int Number;
            public bool IsAudio;
            public int StartLba;     // INDEX 01
            public int RegionStart;  // awal area track (termasuk pregap INDEX 00)
            public int EndLba;       // eksklusif
            public AudioSource Source;
        }

        public sealed class AudioSource
        {
            public FileStream Stream;
            public int StartLba;     // LBA disc dari sektor pertama file
            public int Sectors;
        }

        private DiscImage(string path, FileStream stream, bool raw, long baseOffset,
            int sourceSectorSize, int userOffset, int sectorCount, string temporaryPath = null)
        {
            Path = path;
            _stream = stream;
            _raw = raw;
            _baseOffset = baseOffset;
            _sourceSectorSize = sourceSectorSize;
            _userOffset = userOffset;
            SectorCount = sectorCount;
            TotalSectors = sectorCount;
            _temporaryPath = temporaryPath;
            _tracks.Add(new DiscTrack { Number = 1, IsAudio = false, StartLba = 0, RegionStart = 0, EndLba = sectorCount });
        }

        /// <summary>Baca sektor audio raw 2352 byte dari track audio (CD-DA). False jika bukan area audio.</summary>
        public bool ReadAudio(int lba, byte[] buf)
        {
            for (int i = 0; i < _tracks.Count; i++)
            {
                DiscTrack t = _tracks[i];
                if (!t.IsAudio || t.Source == null || lba < t.RegionStart || lba >= t.EndLba) continue;
                long pos = (long)(lba - t.Source.StartLba) * 2352;
                if (pos < 0 || pos + 2352 > t.Source.Stream.Length) break;
                t.Source.Stream.Position = pos;
                int total = 0;
                while (total < 2352)
                {
                    int r = t.Source.Stream.Read(buf, total, 2352 - total);
                    if (r <= 0) break;
                    total += r;
                }
                return total == 2352;
            }
            Array.Clear(buf, 0, 2352);
            return false;
        }

        /// <summary>Track yang memuat LBA (untuk GetlocP / auto pause), atau null.</summary>
        public DiscTrack TrackAt(int lba)
        {
            DiscTrack found = null;
            for (int i = 0; i < _tracks.Count; i++)
            {
                if (lba >= _tracks[i].RegionStart && lba < _tracks[i].EndLba) { found = _tracks[i]; break; }
            }
            return found;
        }


        public static DiscImage Open(string path)
        {
            string extension = System.IO.Path.GetExtension(path);
            if (string.Equals(extension, ".cue", StringComparison.OrdinalIgnoreCase))
                return OpenCue(path);
            if (string.Equals(extension, ".ecm", StringComparison.OrdinalIgnoreCase))
                return OpenEcm(path);
            if (string.Equals(extension, ".ccd", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".sub", StringComparison.OrdinalIgnoreCase))
                return OpenCloneCdSidecar(path);

            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            bool raw = LooksRaw(fs);
            int sectorSize = raw ? 2352 : 2048;
            int count = (int)(fs.Length / sectorSize);
            int userOffset = raw ? RawUserOffset(fs) : 24;
            return new DiscImage(path, fs, raw, 0, sectorSize, userOffset, count);
        }

        private static DiscImage OpenCloneCdSidecar(string sidecarPath)
        {
            string imagePath = System.IO.Path.ChangeExtension(sidecarPath, ".img");
            if (!File.Exists(imagePath))
                throw new FileNotFoundException("File pasangan CloneCD (.img) tidak ditemukan.", imagePath);
            return Open(imagePath);
        }

        private static DiscImage OpenEcm(string ecmPath)
        {
            string tempPath = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "oraISO-" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                using (var input = new FileStream(ecmPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    DecodeEcm(input, output);
                }

                var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                bool raw = LooksRaw(fs);
                int sectorSize = raw ? 2352 : (fs.Length % 2336 == 0 ? 2336 : 2048);
                int count = (int)(fs.Length / sectorSize);
                int userOffset = raw ? RawUserOffset(fs) : 24;
                return new DiscImage(ecmPath, fs, raw, 0, sectorSize, userOffset, count, tempPath);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }

        private static void DecodeEcm(Stream input, Stream output)
        {
            byte[] magic = new byte[4];
            ReadFully(input, magic, 0, magic.Length);
            if (magic[0] != (byte)'E' || magic[1] != (byte)'C' ||
                magic[2] != (byte)'M' || magic[3] != 0)
                throw new InvalidDataException("File ECM tidak memiliki header ECM yang valid.");

            long outputBytes = 0;
            int sectorIndex = 0;
            while (true)
            {
                int first = input.ReadByte();
                if (first < 0) throw new InvalidDataException("ECM terpotong sebelum record selesai.");
                int type = first & 3;
                uint encodedCount = (uint)((first >> 2) & 0x1F);
                int shift = 5;
                int current = first;
                while ((current & 0x80) != 0)
                {
                    current = input.ReadByte();
                    if (current < 0) throw new InvalidDataException("Panjang record ECM tidak lengkap.");
                    encodedCount |= (uint)(current & 0x7F) << shift;
                    shift += 7;
                    if (shift > 35) throw new InvalidDataException("Panjang record ECM tidak valid.");
                }

                if (type == 0 && encodedCount == 0xFFFFFFFFu)
                {
                    byte[] checksum = new byte[4];
                    ReadFully(input, checksum, 0, checksum.Length);
                    break;
                }

                ulong count = (ulong)encodedCount + 1;
                if (count > 0x80000000UL)
                    throw new InvalidDataException("Record ECM terlalu besar.");

                if (type == 0)
                {
                    CopyBytes(input, output, count, ref outputBytes);
                    if (outputBytes % 2352 == 0) sectorIndex = (int)(outputBytes / 2352);
                    continue;
                }

                if (type < 1 || type > 3)
                    throw new InvalidDataException("Tipe record ECM tidak didukung: " + type);

                for (ulong i = 0; i < count; i++)
                {
                    byte[] sector = new byte[2352];
                    Array.Clear(sector, 0, sector.Length);
                    for (int j = 1; j <= 10; j++) sector[j] = 0xFF;
                    int lba = sectorIndex;
                    sector[12] = ToBcd((lba + 150) / 75 / 60);
                    sector[13] = ToBcd((lba + 150) / 75 % 60);
                    sector[14] = ToBcd((lba + 150) % 75);

                    if (type == 1)
                    {
                        sector[15] = 1;
                        ReadFully(input, sector, 12, 3);
                        ReadFully(input, sector, 16, 2048);
                    }
                    else if (type == 2)
                    {
                        sector[15] = 2;
                        ReadFully(input, sector, 20, 0x804);
                        sector[16] = sector[20];
                        sector[17] = sector[21];
                        sector[18] = sector[22];
                        sector[19] = sector[23];
                    }
                    else
                    {
                        sector[15] = 2;
                        ReadFully(input, sector, 20, 0x918);
                        sector[16] = sector[20];
                        sector[17] = sector[21];
                        sector[18] = sector[22];
                        sector[19] = sector[23];
                    }

                    // ECM type 2/3 stores the 2336-byte Mode 2 body. A
                    // standard raw ECM image usually has its 16-byte sector
                    // header in a preceding type-0 record.
                    if (type == 1)
                    {
                        output.Write(sector, 0, sector.Length);
                        outputBytes += sector.Length;
                    }
                    else
                    {
                        output.Write(sector, 16, 2336);
                        outputBytes += 2336;
                    }
                    sectorIndex++;
                }
            }
        }

        private static void CopyBytes(Stream input, Stream output, ulong count, ref long outputBytes)
        {
            byte[] buffer = new byte[64 * 1024];
            while (count > 0)
            {
                int wanted = (int)Math.Min((ulong)buffer.Length, count);
                ReadFully(input, buffer, 0, wanted);
                output.Write(buffer, 0, wanted);
                count -= (ulong)wanted;
                outputBytes += wanted;
            }
        }

        private sealed class CueTrack
        {
            public string FileName;
            public string Mode;
            public int Index00 = -1;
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

                Match index = Regex.Match(line, @"^INDEX\s+(?<n>\d+)\s+(?<time>\d+:\d+:\d+)", RegexOptions.IgnoreCase);
                if (index.Success && currentTrack != null)
                {
                    int indexNumber = int.Parse(index.Groups["n"].Value);
                    if (indexNumber == 1) currentTrack.Index01 = ParseMsf(index.Groups["time"].Value);
                    else if (indexNumber == 0) currentTrack.Index00 = ParseMsf(index.Groups["time"].Value);
                }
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
            var disc = new DiscImage(cuePath, fs, raw, baseOffset, sourceSectorSize, userOffset, sectorCount);
            try
            {
                disc.BuildCueTracks(tracks, selected, cueDirectory, binPath, fs);
            }
            catch (Exception)
            {
                // track audio opsional: kegagalan di sini tidak boleh menggagalkan boot data
            }
            return disc;
        }

        /// <summary>Hitung peta track disc (data + audio) dari cue sheet, termasuk BIN terpisah per track.</summary>
        private void BuildCueTracks(List<CueTrack> cue, CueTrack dataTrack, string cueDirectory, string dataBinPath, FileStream dataStream)
        {
            var fileStart = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fileStreams = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            var fileSources = new Dictionary<string, AudioSource>(StringComparer.OrdinalIgnoreCase);
            long cumulative = 0;

            for (int i = 0; i < cue.Count; i++)
            {
                CueTrack t = cue[i];
                if (string.IsNullOrEmpty(t.FileName) || fileStart.ContainsKey(t.FileName)) continue;
                string path = System.IO.Path.IsPathRooted(t.FileName)
                    ? t.FileName : System.IO.Path.Combine(cueDirectory, t.FileName);
                int size = t.Mode.StartsWith("AUDIO", StringComparison.OrdinalIgnoreCase) ? 2352 : (t.Mode.EndsWith("/2048", StringComparison.OrdinalIgnoreCase) ? 2048 : 2352);
                FileStream stream = string.Equals(System.IO.Path.GetFullPath(path), System.IO.Path.GetFullPath(dataBinPath), StringComparison.OrdinalIgnoreCase)
                    ? dataStream : null;
                long length;
                if (stream != null) length = stream.Length;
                else if (File.Exists(path)) length = new FileInfo(path).Length;
                else length = 0;
                fileStart[t.FileName] = (int)cumulative;
                fileStreams[t.FileName] = stream;
                fileSources[t.FileName] = new AudioSource { Stream = stream, StartLba = (int)cumulative, Sectors = (int)(length / size) };
                cumulative += length / size;
            }

            int origin = fileStart[dataTrack.FileName] + dataTrack.Index01;
            var list = new List<DiscTrack>();
            for (int i = 0; i < cue.Count; i++)
            {
                CueTrack t = cue[i];
                if (string.IsNullOrEmpty(t.FileName)) continue;
                int start = fileStart[t.FileName] + t.Index01 - origin;
                int region = fileStart[t.FileName] + (t.Index00 >= 0 ? t.Index00 : t.Index01) - origin;
                bool audio = !IsDataTrack(t.Mode);
                AudioSource source = null;
                if (audio)
                {
                    source = fileSources[t.FileName];
                    if (source.Stream == null)
                    {
                        string path = System.IO.Path.IsPathRooted(t.FileName)
                            ? t.FileName : System.IO.Path.Combine(cueDirectory, t.FileName);
                        if (File.Exists(path))
                        {
                            source.Stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                            fileStreams[t.FileName] = source.Stream;
                        }
                    }
                    if (source.Stream == null) source = null;
                }
                list.Add(new DiscTrack { Number = i + 1, IsAudio = audio, StartLba = start, RegionStart = region, Source = source });
            }
            if (list.Count == 0) return;

            int total = (int)cumulative - origin;
            for (int i = 0; i < list.Count; i++)
                list[i].EndLba = i + 1 < list.Count ? list[i + 1].RegionStart : total;
            // track data tidak boleh melebihi isi filenya
            _tracks.Clear();
            _tracks.AddRange(list);
            foreach (AudioSource s in fileSources.Values)
                if (s.Stream != null && s.Stream != dataStream) _audioSources.Add(s);
            TotalSectors = Math.Max(total, SectorCount);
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

        private static int RawUserOffset(FileStream stream)
        {
            long old = stream.Position;
            stream.Position = 15;
            int mode = stream.ReadByte();
            stream.Position = old;
            return mode == 1 ? 16 : 24;
        }

        private static void ReadFully(Stream stream, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int r = stream.Read(buf, offset + total, count - total);
                if (r <= 0) throw new InvalidDataException("Image disc terpotong.");
                total += r;
            }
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

            if (_sourceSectorSize == 2336)
            {
                // ECM images may contain Mode 2 bodies without the 16-byte
                // sync/header. Recreate that small prefix for the CD-ROM.
                Array.Clear(buf, 0, 2352);
                buf[0] = 0x00;
                for (int i = 1; i <= 10; i++) buf[i] = 0xFF;
                buf[11] = 0x00;
                int mode2Abs = lba + 150;
                buf[12] = ToBcd(mode2Abs / 75 / 60);
                buf[13] = ToBcd(mode2Abs / 75 % 60);
                buf[14] = ToBcd(mode2Abs % 75);
                buf[15] = 0x02;
                _stream.Position = _baseOffset + (long)lba * _sourceSectorSize;
                ReadFully(buf, 16, 2336);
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
            foreach (AudioSource s in _audioSources)
                if (s.Stream != null && s.Stream != _stream) s.Stream.Dispose();
            if (!string.IsNullOrEmpty(_temporaryPath)) TryDelete(_temporaryPath);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }
}
