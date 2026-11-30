using System;
using System.IO;
using System.Text;

namespace oraISO.Emulation.Cd
{
    /// <summary>Pembaca ISO9660 minimal: cukup untuk membaca SYSTEM.CNF dan executable boot.</summary>
    public static class Iso9660
    {
        private struct Entry
        {
            public int Lba;
            public int Size;
            public bool IsDir;
        }

        public static byte[] ReadFile(DiscImage disc, string path)
        {
            byte[] pvd = disc.ReadUser(16);
            if (pvd == null || pvd[0] != 1 || pvd[1] != (byte)'C' || pvd[2] != (byte)'D') return null;

            int lba = BitConverter.ToInt32(pvd, 156 + 2);
            int size = BitConverter.ToInt32(pvd, 156 + 10);

            string[] parts = path.Split(new char[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                Entry e;
                if (!Find(disc, lba, size, parts[i], out e)) return null;
                if (i < parts.Length - 1)
                {
                    if (!e.IsDir) return null;
                    lba = e.Lba;
                    size = e.Size;
                }
                else
                {
                    return ReadExtent(disc, e.Lba, e.Size);
                }
            }
            return null;
        }

        private static byte[] ReadExtent(DiscImage disc, int lba, int size)
        {
            byte[] result = new byte[size];
            int done = 0;
            int sector = lba;
            while (done < size)
            {
                byte[] data = disc.ReadUser(sector++);
                if (data == null) break;
                int n = Math.Min(2048, size - done);
                Buffer.BlockCopy(data, 0, result, done, n);
                done += n;
            }
            return result;
        }

        private static bool Find(DiscImage disc, int dirLba, int dirSize, string name, out Entry entry)
        {
            entry = new Entry();
            int sectors = (dirSize + 2047) / 2048;
            for (int s = 0; s < sectors; s++)
            {
                byte[] sec = disc.ReadUser(dirLba + s);
                if (sec == null) return false;
                int pos = 0;
                while (pos < 2048)
                {
                    int len = sec[pos];
                    if (len == 0) break;
                    int nameLen = sec[pos + 32];
                    string n = Encoding.ASCII.GetString(sec, pos + 33, nameLen);
                    int semi = n.IndexOf(';');
                    if (semi >= 0) n = n.Substring(0, semi);
                    if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Lba = BitConverter.ToInt32(sec, pos + 2);
                        entry.Size = BitConverter.ToInt32(sec, pos + 10);
                        entry.IsDir = (sec[pos + 25] & 2) != 0;
                        return true;
                    }
                    pos += len;
                }
            }
            return false;
        }
    }
}
