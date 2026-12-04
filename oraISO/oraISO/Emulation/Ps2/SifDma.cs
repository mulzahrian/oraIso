using System;
using oraISO.Infrastructure;

namespace oraISO.Emulation.Ps2
{
    /// <summary>
    /// DMA SIF antara EE dan IOP. Transfer dilakukan seketika begitu kedua sisi siap (tanpa FIFO):
    /// SIF1 (EE ch6 -> IOP ch10): rantai sumber EE, 64 bit atas tiap tag berisi alamat tujuan IOP + flag.
    /// SIF0 (IOP ch9 -> EE ch5): rantai tag di RAM IOP (4 word: alamat+flag, jumlah word, tag DMA EE 64 bit).
    /// </summary>
    public sealed class SifDma
    {
        private readonly Ps2Bus _ee;
        private readonly IopBus _iop;
        private bool _ee5, _ee6, _iop9, _iop10;

        public int Sif0Transfers, Sif1Transfers;
        public readonly System.Collections.Generic.Queue<string> Recent = new System.Collections.Generic.Queue<string>();

        private void Note(string message)
        {
            Recent.Enqueue(message);
            while (Recent.Count > 60) Recent.Dequeue();
        }
        public long Sif0Words, Sif1Words;

        public SifDma(Ps2Bus ee, IopBus iop)
        {
            _ee = ee;
            _iop = iop;
        }

        public readonly System.Collections.Generic.Dictionary<uint, uint> RpcBinds = new System.Collections.Generic.Dictionary<uint, uint>();
        public readonly System.Collections.Generic.Dictionary<string, int> RpcCalls = new System.Collections.Generic.Dictionary<string, int>();

        // Statistik RPC: bind (cid 0x80000009) memetakan client -> server id; call (cid 0x8000000A) dihitung per server+perintah.
        private void TallyRpc(System.Collections.Generic.List<uint> stream, int start, int count)
        {
            if (count < 10 || start < 0 || start + 10 > stream.Count) return;
            uint cid = stream[start + 2];
            if (cid == 0x80000009) RpcBinds[stream[start + 7]] = stream[start + 8];
            else if (cid == 0x8000000A)
            {
                uint sid;
                string name = RpcBinds.TryGetValue(stream[start + 7], out sid) ? sid.ToString("X8") : "????????";
                string key = name + " cmd=" + stream[start + 8].ToString("X");
                int n;
                RpcCalls.TryGetValue(key, out n);
                RpcCalls[key] = n + 1;
            }
        }

        public void Reset()
        {
            _ee5 = _ee6 = _iop9 = _iop10 = false;
            Sif0Transfers = Sif1Transfers = 0;
            Sif0Words = Sif1Words = 0;
        }

        public void EeStart(int channel)
        {
            if (channel == 5) _ee5 = true; else _ee6 = true;
            Pump();
        }

        public void IopStart(int channel)
        {
            if (channel == 9) _iop9 = true; else _iop10 = true;
            Pump();
        }

        private void Pump()
        {
            if (_ee6 && _iop10) { _ee6 = _iop10 = false; RunSif1(); }
            if (_ee5 && _iop9) { _ee5 = _iop9 = false; RunSif0(); }
        }

        // ------------------------------------------------------------ SIF1: EE -> IOP

        private void RunSif1()
        {
            uint chcr = _ee.ReadDmaReg(6, 0x00);
            uint tadr = _ee.ReadDmaReg(6, 0x30) & 0x7FFFFFFF;
            if (((chcr >> 2) & 3) != 1)
            {
                Log.Once("SIF1: mode DMA EE bukan chain (CHCR=" + chcr.ToString("X8") + "), transfer dilewati");
                _ee.FinishDma(6);
                _iop.FinishSifDma(10);
                return;
            }

            // 1) kumpulkan aliran data dari rantai sumber EE
            var stream = new System.Collections.Generic.List<uint>();
            uint finalTadr = tadr;
            for (int guard = 0; guard < 0x10000; guard++)
            {
                uint t0 = _ee.Read32(tadr);
                uint t1 = _ee.Read32(tadr + 4);
                uint qwc = t0 & 0xFFFF;
                uint id = (t0 >> 28) & 7;
                uint addr = t1 & 0x7FFFFFFF;

                uint dataAddr;
                uint next = 0;
                bool end = false;
                switch (id)
                {
                    case 0: dataAddr = addr; end = true; break;                              // REFE
                    case 1: dataAddr = tadr + 16; next = tadr + 16 + qwc * 16; break;        // CNT
                    case 2: dataAddr = tadr + 16; next = addr; break;                        // NEXT
                    case 3:
                    case 4: dataAddr = addr; next = tadr + 16; break;                        // REF / REFS
                    default: dataAddr = tadr + 16; end = true; break;                        // END
                }

                for (uint w = 0; w < qwc * 4; w++) stream.Add(_ee.Read32(dataAddr + w * 4));
                if (end)
                {
                    finalTadr = id == 0 ? tadr + 16 : tadr + 16 + qwc * 16;     // TADR maju melewati tag terakhir
                    break;
                }
                tadr = next;
            }
            _ee.SetDmaReg(6, 0x30, finalTadr);

            // 2) IOP memecah aliran: tiap paket diawali tag 4 word (alamat tujuan + flag, jumlah word)
            int pos = 0;
            long words = 0;
            while (pos + 4 <= stream.Count)
            {
                uint w0 = stream[pos];
                uint wc = stream[pos + 1] & 0x00FFFFFF;
                uint dest = w0 & 0x001FFFFC;
                bool end = (w0 & 0x80000000u) != 0;
                pos += 4;

                {
                    string payload = "";
                    for (int w = 0; w < Math.Min(wc, 16u) && pos + w < stream.Count; w++) payload += " " + stream[pos + w].ToString("X8");
                    Note("SIF1 paket -> IOP " + dest.ToString("X6") + " words=" + wc + " flags=" + (w0 >> 30).ToString() + " data:" + payload);
                }

                for (uint w = 0; w < wc && pos < stream.Count; w++, pos++)
                    _iop.WriteRam(dest + w * 4, stream[pos]);
                words += wc;
                TallyRpc(stream, pos - (int)wc, (int)wc);
                if (end) break;
            }

            Sif1Transfers++;
            Sif1Words += words;
            _ee.FinishDma(6);
            _iop.FinishSifDma(10);
        }
        // ------------------------------------------------------------ SIF0: IOP -> EE

        private void RunSif0()
        {
            uint tadr = _iop.DmaTadr(9) & 0x1FFFFC;
            long words = 0;
            bool eeEnd = false;
            for (int guard = 0; guard < 0x10000; guard++)
            {
                uint w0 = _iop.ReadRam(tadr);
                uint wc = _iop.ReadRam(tadr + 4) & 0x00FFFFFF;
                uint eeTag0 = _iop.ReadRam(tadr + 8);
                uint eeTag1 = _iop.ReadRam(tadr + 12);
                uint src = w0 & 0x001FFFFC;
                bool end = (w0 & 0x80000000u) != 0;

                uint eeAddr = eeTag1 & 0x7FFFFFFF;
                bool spr = (eeTag1 & 0x80000000u) != 0;
                if (spr) eeAddr = 0x70000000 | (eeAddr & 0x3FFF);

                Note("SIF0 tag @" + tadr.ToString("X6") + ": " + w0.ToString("X8") + " " + wc.ToString("X8") + " | " + eeTag0.ToString("X8") + " " + eeTag1.ToString("X8") + " -> EE " + eeAddr.ToString("X8") + " words=" + wc);

                for (uint w = 0; w < wc; w++)
                    _ee.Write32(eeAddr + w * 4, _iop.ReadRam(src + w * 4));
                words += wc;

                // tag EE: bit 31 = IRQ (flag channel + interupsi DMAC), ID 0/7 mengakhiri rantai EE
                uint id = (eeTag0 >> 28) & 7;
                if ((eeTag0 & 0x80000000u) != 0) _ee.RaiseDmaFlag(5);
                if (id == 0 || id == 7) eeEnd = true;

                if (end) break;
                tadr += 16;
            }

            Sif0Transfers++;
            Sif0Words += words;
            if (eeEnd)
            {
                _ee.FinishDma(5);
            }
            else
            {
                _ee5 = true;                    // rantai EE tetap aktif untuk paket IOP berikutnya
            }
            _iop.FinishSifDma(9);
        }
    }
}