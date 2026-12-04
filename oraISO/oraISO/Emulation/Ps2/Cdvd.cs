using System;
using System.Collections.Generic;
using oraISO.Emulation.Cd;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// Pengendali CDVD (IOP 0x1F402000): perintah N (drive) dan perintah S (mechacon: versi, RTC, konfigurasi, dsb).
    /// Perintah N selesai setelah jeda singkat lalu mengangkat INTR IOP bit 2. Belum ada pembacaan sektor.
    /// </summary>
    public sealed class Cdvd
    {
        private const byte Ready = 0x40;
        private const byte Busy = 0x80;

        private readonly IopBus _iop;

        private byte _nCommand;
        private readonly byte[] _nParams = new byte[16];
        private int _nParamCount;
        private byte _nStatus = Ready;
        private byte _error;
        private byte _iStat;
        private byte _driveStatus = 0x0A;      // jeda (paused)
        private byte _discType;                // 0 = tidak ada disc
        private int _nDelay;

        private byte _sCommand;
        private readonly Queue<byte> _sParams = new Queue<byte>();
        private readonly Queue<byte> _sResult = new Queue<byte>();
        private readonly byte[] _regs = new byte[0x100];

        // konfigurasi mechacon (blok 3 x 16 byte) dan jam
        private int _configBlock;
        private readonly byte[] _config = new byte[3 * 16];

        public string LastScmd = "";
        public int NCommands, SCommands;
        public readonly int[] SCommandHist = new int[256];
        public readonly int[] NCommandHist = new int[256];

        public Cdvd(IopBus iop)
        {
            _iop = iop;
        }

        public void Reset()
        {
            _nCommand = 0;
            Array.Clear(_nParams, 0, _nParams.Length);
            _nParamCount = 0;
            _nStatus = Ready;
            _error = 0;
            _iStat = 0;
            _driveStatus = 0x0A;
            _nDelay = 0;
            _sCommand = 0;
            _sParams.Clear();
            _sResult.Clear();
            Array.Clear(_regs, 0, _regs.Length);
            Array.Clear(SCommandHist, 0, 256);
            Array.Clear(NCommandHist, 0, 256);
            NCommands = SCommands = 0;
            _configBlock = 0;
            Array.Clear(_config, 0, _config.Length);
            // ConfigParam OSD: versi 2, bahasa Inggris, TV 4:3, sehingga pengaturan awal (pilih bahasa) dilewati
            uint param = (2u << 13) | (1u << 16) | (1u << 3);
            _config[0] = (byte)param; _config[1] = (byte)(param >> 8); _config[2] = (byte)(param >> 16); _config[3] = (byte)(param >> 24);
        }

        public void SetDiscType(byte type)
        {
            _discType = type;
        }

        private DiscImage _disc;
        private int _lsn;
        private int _remaining;
        private bool _reading;
        private readonly byte[] _sector = new byte[2048];
        private int _sectorPos = 2048;
        public long SectorsRead;

        public bool Reading { get { return _reading; } }

        /// <summary>Pasang disc: jenis disc ditentukan dari SYSTEM.CNF (BOOT2 = PS2, BOOT = PS1) dan ukurannya (CD / DVD).</summary>
        public void InsertDisc(DiscImage disc)
        {
            _disc = disc;
            _discType = 0;
            if (disc == null) return;
            byte[] cnf = null;
            try { cnf = Iso9660.ReadFile(disc, "SYSTEM.CNF"); } catch (Exception) { }
            string text = cnf != null ? System.Text.Encoding.ASCII.GetString(cnf) : "";
            bool dvd = disc.SectorCount > 400000;
            if (text.IndexOf("BOOT2", StringComparison.OrdinalIgnoreCase) >= 0) _discType = (byte)(dvd ? 0x14 : 0x12);
            else if (text.IndexOf("BOOT", StringComparison.OrdinalIgnoreCase) >= 0) _discType = 0x10;
            else _discType = (byte)(dvd ? 0x14 : 0x12);
        }

        // ------------------------------------------------------------ waktu

        public void Tick(int cycles)
        {
            if (_nDelay > 0)
            {
                _nDelay -= cycles;
                if (_nDelay <= 0)
                {
                    _nDelay = 0;
                    if (_readNotify)
                    {
                        // data siap: driver menyiapkan DMA3 lalu mengambil sektor
                        _readNotify = false;
                        _nStatus = Ready;
                        _iStat |= 0x01;
                        _iop.Raise(2);
                    }
                    else
                    {
                        _nStatus = Ready;
                        _iStat |= 0x02;                // perintah selesai
                        _iop.Raise(2);
                    }
                }
            }
        }

        // ------------------------------------------------------------ register

        public byte Read(uint off)
        {
            switch (off)
            {
                case 0x04: return _nCommand;
                case 0x05: return _nStatus;
                case 0x06: return _error;
                case 0x07: return 0;
                case 0x08: return _iStat;
                case 0x0A: return _driveStatus;
                case 0x0B: return 0;
                case 0x0F: return _discType;
                case 0x13: return 4;
                case 0x16: return _sCommand;
                case 0x17: return (byte)(_sResult.Count == 0 ? 0x40 : 0x00);      // bit 6 = hasil kosong
                case 0x18: return _sResult.Count > 0 ? _sResult.Dequeue() : (byte)0;
            }
            return _regs[off & 0xFF];
        }

        public void Write(uint off, byte v)
        {
            switch (off)
            {
                case 0x04:
                    StartNCommand(v);
                    return;
                case 0x05:
                    if (_nParamCount < _nParams.Length) _nParams[_nParamCount++] = v;
                    return;
                case 0x07:
                    return;
                case 0x08:
                    _iStat &= (byte)~v;
                    return;
                case 0x16:
                    StartSCommand(v);
                    return;
                case 0x17:
                    _sParams.Enqueue(v);
                    return;
            }
            _regs[off & 0xFF] = v;
        }

        // ------------------------------------------------------------ perintah N

        private void StartNCommand(byte cmd)
        {
            _nCommand = cmd;
            NCommands++;
            NCommandHist[cmd]++;
            _nStatus = Busy;
            _error = 0;
            _nDelay = 20000;                       // sekitar 0.5 ms IOP
            if (Log.Verbose) Log.Write("CDVD N cmd " + cmd.ToString("X2") + " params=" + BitConverter.ToString(_nParams, 0, _nParamCount));

            switch (cmd)
            {
                case 0x06:                         // baca sektor CD
                case 0x08:                         // baca sektor DVD
                    _lsn = (int)(_nParams[0] | (_nParams[1] << 8) | (_nParams[2] << 16) | (_nParams[3] << 24));
                    _remaining = (int)(_nParams[4] | (_nParams[5] << 8) | (_nParams[6] << 16) | (_nParams[7] << 24));
                    _reading = _disc != null && _remaining > 0;
                    _sectorPos = 2048;
                    _driveStatus = 0x06;
                    _nDelay = _reading ? 40000 : 20000;
                    _readNotify = _reading;
                    break;
                case 0x02:                         // stop
                    _driveStatus = 0x00;
                    break;
                case 0x01:                         // standby
                case 0x03:                         // pause
                case 0x04:                         // seek
                    _driveStatus = 0x0A;
                    break;
            }
            _nParamCount = 0;
        }

        private bool _readNotify;
        private bool _completeAfterDma;

        /// <summary>DMA3 IOP: salin kata data sektor ke RAM IOP. Mengembalikan jumlah kata yang diisi.</summary>
        public int DmaRead(uint[] ram, uint madr, int words)
        {
            int copied = 0;
            while (copied < words)
            {
                if (_sectorPos >= 2048)
                {
                    if (_remaining <= 0 || _disc == null) break;
                    byte[] data = _disc.ReadUser(_lsn);
                    if (data != null) Buffer.BlockCopy(data, 0, _sector, 0, 2048);
                    else Array.Clear(_sector, 0, 2048);
                    _lsn++;
                    _remaining--;
                    SectorsRead++;
                    _sectorPos = 0;
                }
                uint w = (uint)(_sector[_sectorPos] | (_sector[_sectorPos + 1] << 8) | (_sector[_sectorPos + 2] << 16) | (_sector[_sectorPos + 3] << 24));
                ram[((madr + (uint)copied * 4) & 0x1FFFFC) >> 2] = w;
                _sectorPos += 4;
                copied++;
            }
            if (_remaining <= 0 && _sectorPos >= 2048 && _reading)
            {
                _reading = false;
                _completeAfterDma = true;
            }
            return copied;
        }

        /// <summary>Dipanggil saat DMA3 selesai; menyelesaikan perintah baca bila semua sektor sudah dikirim.</summary>
        public void DmaFinished()
        {
            if (!_completeAfterDma) return;
            _completeAfterDma = false;
            _nStatus = Ready;
            _driveStatus = 0x0A;
            _iStat |= 0x02;
            _iop.Raise(2);
        }

        // ------------------------------------------------------------ perintah S

        private void Result(params byte[] bytes)
        {
            _sResult.Clear();
            foreach (byte b in bytes) _sResult.Enqueue(b);
        }

        private static byte Bcd(int v)
        {
            return (byte)(((v / 10) << 4) | (v % 10));
        }

        private void StartSCommand(byte cmd)
        {
            _sCommand = cmd;
            SCommands++;
            SCommandHist[cmd]++;
            byte[] p = _sParams.ToArray();
            _sParams.Clear();
            if (Log.Verbose) Log.Write("CDVD S cmd " + cmd.ToString("X2") + " params=" + BitConverter.ToString(p));

            switch (cmd)
            {
                case 0x01:                         // Sync / status
                    Result(0);
                    break;
                case 0x03:                         // versi mechacon
                    Result(0x00, 0x03, 0x06, 0x02);
                    break;
                case 0x04:                         // status tray
                    Result(0, 0);
                    break;
                case 0x05:                         // kontrol tray
                case 0x06:
                    Result(0, 0);
                    break;
                case 0x08:                         // baca RTC (BCD)
                    {
                        DateTime now = DateTime.Now;
                        Result(0, Bcd(now.Second), Bcd(now.Minute), Bcd(now.Hour), 0, Bcd(now.Day), Bcd(now.Month), Bcd(now.Year % 100));
                    }
                    break;
                case 0x09:                         // tulis RTC
                    Result(0);
                    break;
                case 0x0A:                         // baca NVM (2 byte data)
                    Result(0, 0, 0);
                    break;
                case 0x0B:                         // tulis NVM
                    Result(0);
                    break;
                case 0x0C:
                    Result(0);
                    break;
                case 0x0F:                         // model/region
                    Result(0, 0, 0, 0);
                    break;
                case 0x12:
                    Result(0, 0, 0, 0);
                    break;
                case 0x15:                         // larang pembacaan DVD
                    Result(5);
                    break;
                case 0x40:                         // buka konfigurasi
                    _configBlock = p.Length > 1 ? p[1] : 0;
                    Result(0);
                    break;
                case 0x41:                         // baca konfigurasi (16 byte)
                    {
                        byte[] r = new byte[16];
                        Array.Copy(_config, Math.Min(_configBlock, 2) * 16, r, 0, 16);
                        var data = new byte[17];
                        Array.Copy(r, 0, data, 1, 16);
                        Result(data);
                    }
                    break;
                case 0x42:                         // tulis konfigurasi
                    Result(0);
                    break;
                case 0x43:                         // tutup konfigurasi
                    Result(0);
                    break;
                default:
                    Log.Once("CDVD perintah S belum diemulasikan: " + cmd.ToString("X2") + " params=" + BitConverter.ToString(p));
                    Result(0);
                    break;
            }
        }
    }
}
