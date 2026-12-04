using System;

namespace oraISO.Emulation.Ps2
{
    public sealed partial class Gs
    {
        private sealed class Pipe
        {
            public uint FbBase, FbBw, FbPsm, FbMask;
            public uint ZBase, ZPsm;
            public bool ZMask;
            public int ScX0, ScX1, ScY0, ScY1;
            public bool Ate; public int Atst, Aref, Afail;
            public bool Date, Datm;
            public bool Zte; public int Ztst;
            public bool Abe;
            public int AlphaA, AlphaB, AlphaC, AlphaD, AlphaFix;
            public bool Tme, Fst, Iip, Tcc;
            public int Tfx;
            public uint TexBase, TexBw, TexPsm;
            public int TexW, TexH, TexWMask, TexHMask;
            public int Wms, Wmt, MinU, MaxU, MinV, MaxV;
            public bool Linear;
            public readonly uint[] Palette = new uint[256];
            public bool Indexed;
            public int Ta0, Ta1; public bool Aem;
            public bool ColClamp;
            public bool Fba;
        }

        private readonly Pipe _pipe = new Pipe();

        private Pipe PreparePipe()
        {
            Context c = _ctx[(int)((_prim >> 9) & 1)];
            Pipe p = _pipe;

            p.FbBase = (uint)(c.Frame & 0x1FF) * 32;
            p.FbBw = (uint)((c.Frame >> 16) & 0x3F);
            if (p.FbBw == 0) p.FbBw = 1;
            p.FbPsm = (uint)((c.Frame >> 24) & 0x3F);
            p.FbMask = (uint)(c.Frame >> 32);
            p.ZBase = (uint)(c.ZBuf & 0x1FF) * 32;
            p.ZPsm = 0x30 | (uint)((c.ZBuf >> 24) & 0xF);
            p.ZMask = ((c.ZBuf >> 32) & 1) != 0;

            p.ScX0 = (int)(c.Scissor & 0x7FF);
            p.ScX1 = (int)((c.Scissor >> 16) & 0x7FF);
            p.ScY0 = (int)((c.Scissor >> 32) & 0x7FF);
            p.ScY1 = (int)((c.Scissor >> 48) & 0x7FF);
            if (p.ScY1 > _drawMaxY) _drawMaxY = p.ScY1;

            ulong test = c.Test;
            p.Ate = (test & 1) != 0;
            p.Atst = (int)((test >> 1) & 7);
            p.Aref = (int)((test >> 4) & 0xFF);
            p.Afail = (int)((test >> 12) & 3);
            p.Date = ((test >> 14) & 1) != 0;
            p.Datm = ((test >> 15) & 1) != 0;
            p.Zte = ((test >> 16) & 1) != 0;
            p.Ztst = (int)((test >> 17) & 3);

            p.Abe = ((_prim >> 6) & 1) != 0;
            ulong alpha = c.Alpha;
            p.AlphaA = (int)(alpha & 3);
            p.AlphaB = (int)((alpha >> 2) & 3);
            p.AlphaC = (int)((alpha >> 4) & 3);
            p.AlphaD = (int)((alpha >> 6) & 3);
            p.AlphaFix = (int)((alpha >> 32) & 0xFF);

            p.Iip = ((_prim >> 3) & 1) != 0;
            p.Tme = ((_prim >> 4) & 1) != 0;
            p.Fst = ((_prim >> 8) & 1) != 0;
            p.ColClamp = (_colclamp & 1) != 0;
            p.Fba = (c.Fba & 1) != 0;

            p.Ta0 = (int)(_texa & 0xFF);
            p.Aem = ((_texa >> 15) & 1) != 0;
            p.Ta1 = (int)((_texa >> 32) & 0xFF);

            if (p.Tme)
            {
                ulong t0 = c.Tex0;
                p.TexBase = (uint)(t0 & 0x3FFF);
                p.TexBw = (uint)((t0 >> 14) & 0x3F);
                if (p.TexBw == 0) p.TexBw = 1;
                p.TexPsm = (uint)((t0 >> 20) & 0x3F);
                p.TexW = 1 << (int)((t0 >> 26) & 0xF);
                p.TexH = 1 << (int)((t0 >> 30) & 0xF);
                p.TexWMask = p.TexW - 1;
                p.TexHMask = p.TexH - 1;
                p.Tcc = ((t0 >> 34) & 1) != 0;
                p.Tfx = (int)((t0 >> 35) & 3);
                ulong clamp = c.Clamp;
                p.Wms = (int)(clamp & 3);
                p.Wmt = (int)((clamp >> 2) & 3);
                p.MinU = (int)((clamp >> 4) & 0x3FF);
                p.MaxU = (int)((clamp >> 14) & 0x3FF);
                p.MinV = (int)((clamp >> 24) & 0x3FF);
                p.MaxV = (int)((clamp >> 34) & 0x3FF);
                p.Linear = (((c.Tex1 >> 5) & 1) != 0) || (((c.Tex1 >> 6) & 7) == 1);

                p.Indexed = p.TexPsm == PsmT8 || p.TexPsm == PsmT4 || p.TexPsm == PsmT8H || p.TexPsm == PsmT4HL || p.TexPsm == PsmT4HH;
                if (p.Indexed) LoadPalette(p, t0);
            }
            return p;
        }

        // ------------------------------------------------------------ CLUT

        private static uint Rgba16To32(uint v, Pipe p)
        {
            uint r = (v & 0x1F) << 3;
            uint g = ((v >> 5) & 0x1F) << 3;
            uint b = ((v >> 10) & 0x1F) << 3;
            uint a = (v & 0x8000) != 0 ? (uint)p.Ta1 : (uint)p.Ta0;
            if (p.Aem && (v & 0x7FFF) == 0) a = 0;
            return r | (g << 8) | (b << 16) | (a << 24);
        }

        private void LoadPalette(Pipe p, ulong t0)
        {
            uint cbp = (uint)((t0 >> 37) & 0x3FFF);
            uint cpsm = (uint)((t0 >> 51) & 0xF);
            bool csm2 = ((t0 >> 55) & 1) != 0;
            int csa = (int)((t0 >> 56) & 0x1F);
            bool four = p.TexPsm == PsmT4 || p.TexPsm == PsmT4HL || p.TexPsm == PsmT4HH;
            int count = four ? 16 : 256;
            int first = four ? csa * 16 : 0;

            for (int n = 0; n < count; n++)
            {
                int i = first + n;
                uint color;
                if (!csm2)
                {
                    if (cpsm == PsmCt32 || cpsm == PsmCt24)
                    {
                        int word = (i & 0xE7) | ((i & 0x08) << 1) | ((i & 0x10) >> 1);
                        uint v = ReadU32((int)(((long)cbp * 64 + word) * 4 & VramMask));
                        color = cpsm == PsmCt24 ? ((v & 0xFFFFFF) | ((uint)p.Ta0 << 24)) : v;
                    }
                    else
                    {
                        int half = ((i & 1) << 1) | ((i & 2) << 2) | ((i & 4) << 2) | ((i & 8) >> 1) | ((i & 16) >> 4) | (i & 0xE0);
                        uint v = ReadU16((int)(((long)cbp * 128 + half) * 2 & VramMask));
                        color = Rgba16To32(v, p);
                    }
                }
                else
                {
                    uint cbw = (uint)((_texclut) & 0x3F);
                    int cou = (int)((_texclut >> 6) & 0x3F) * 16;
                    int cov = (int)((_texclut >> 12) & 0xFFF);
                    if (cbw == 0) cbw = 1;
                    uint v = ReadPixel(cpsm, cbp, cbw, cou + i, cov);
                    if (cpsm == PsmCt32) color = v;
                    else if (cpsm == PsmCt24) color = (v & 0xFFFFFF) | ((uint)p.Ta0 << 24);
                    else color = Rgba16To32(v, p);
                }
                p.Palette[i & 0xFF] = color;
            }
        }

        // ------------------------------------------------------------ tekstur

        private static int WrapCoord(int c, int size, int mode, int minv, int maxv)
        {
            switch (mode)
            {
                case 0: return c & (size - 1);
                case 1: return c < 0 ? 0 : (c >= size ? size - 1 : c);
                case 2: return c < minv ? minv : (c > maxv ? maxv : c);
                default: return (c & minv) | maxv;
            }
        }

        private uint FetchTexel(Pipe p, int u, int v)
        {
            u = WrapCoord(u, p.TexW, p.Wms, p.MinU, p.MaxU);
            v = WrapCoord(v, p.TexH, p.Wmt, p.MinV, p.MaxV);
            uint raw = ReadPixel(p.TexPsm, p.TexBase, p.TexBw, u, v);
            switch (p.TexPsm)
            {
                case PsmCt32:
                    return raw;
                case PsmCt24:
                    {
                        uint a = (uint)p.Ta0;
                        if (p.Aem && (raw & 0xFFFFFF) == 0) a = 0;
                        return (raw & 0xFFFFFF) | (a << 24);
                    }
                case PsmCt16:
                case PsmCt16S:
                    return Rgba16To32(raw, p);
                default:
                    return p.Palette[raw & 0xFF];
            }
        }

        private void SampleTexture(Pipe p, float uf, float vf, out float r, out float g, out float b, out float a)
        {
            uint c;
            if (!p.Linear)
            {
                c = FetchTexel(p, (int)Math.Floor(uf), (int)Math.Floor(vf));
                r = c & 0xFF; g = (c >> 8) & 0xFF; b = (c >> 16) & 0xFF; a = (c >> 24) & 0xFF;
                return;
            }
            uf -= 0.5f;
            vf -= 0.5f;
            int u0 = (int)Math.Floor(uf);
            int v0 = (int)Math.Floor(vf);
            float fu = uf - u0;
            float fv = vf - v0;
            uint c00 = FetchTexel(p, u0, v0);
            uint c10 = FetchTexel(p, u0 + 1, v0);
            uint c01 = FetchTexel(p, u0, v0 + 1);
            uint c11 = FetchTexel(p, u0 + 1, v0 + 1);
            float w00 = (1 - fu) * (1 - fv), w10 = fu * (1 - fv), w01 = (1 - fu) * fv, w11 = fu * fv;
            r = (c00 & 0xFF) * w00 + (c10 & 0xFF) * w10 + (c01 & 0xFF) * w01 + (c11 & 0xFF) * w11;
            g = ((c00 >> 8) & 0xFF) * w00 + ((c10 >> 8) & 0xFF) * w10 + ((c01 >> 8) & 0xFF) * w01 + ((c11 >> 8) & 0xFF) * w11;
            b = ((c00 >> 16) & 0xFF) * w00 + ((c10 >> 16) & 0xFF) * w10 + ((c01 >> 16) & 0xFF) * w01 + ((c11 >> 16) & 0xFF) * w11;
            a = ((c00 >> 24) & 0xFF) * w00 + ((c10 >> 24) & 0xFF) * w10 + ((c01 >> 24) & 0xFF) * w01 + ((c11 >> 24) & 0xFF) * w11;
        }

        // ------------------------------------------------------------ piksel

        private static int Clamp255(float v)
        {
            return v < 0 ? 0 : (v > 255 ? 255 : (int)v);
        }

        private static bool CompareTest(int mode, int value, int reference)
        {
            switch (mode)
            {
                case 0: return false;
                case 1: return true;
                case 2: return value < reference;
                case 3: return value <= reference;
                case 4: return value == reference;
                case 5: return value >= reference;
                case 6: return value > reference;
                default: return value != reference;
            }
        }

        /// <summary>Pipeline piksel: tekstur -> alpha test -> depth test -> blend -> tulis.</summary>
        private void Fragment(Pipe p, int x, int y, uint z, float r, float g, float b, float a, float u, float v, float s, float t, float q)
        {
            if (x < p.ScX0 || x > p.ScX1 || y < p.ScY0 || y > p.ScY1) return;

            if (p.Tme)
            {
                float tu, tv;
                if (p.Fst) { tu = u; tv = v; }
                else
                {
                    float iq = q != 0 ? 1.0f / q : 0;
                    tu = s * iq * p.TexW;
                    tv = t * iq * p.TexH;
                }
                float tr, tg, tb, ta;
                SampleTexture(p, tu, tv, out tr, out tg, out tb, out ta);
                switch (p.Tfx)
                {
                    case 0:     // MODULATE
                        r = Math.Min(255f, tr * r / 128f);
                        g = Math.Min(255f, tg * g / 128f);
                        b = Math.Min(255f, tb * b / 128f);
                        if (p.Tcc) a = Math.Min(255f, ta * a / 128f);
                        break;
                    case 1:     // DECAL
                        r = tr; g = tg; b = tb;
                        if (p.Tcc) a = ta;
                        break;
                    default:    // HIGHLIGHT / HIGHLIGHT2
                        r = Math.Min(255f, tr * r / 128f + a);
                        g = Math.Min(255f, tg * g / 128f + a);
                        b = Math.Min(255f, tb * b / 128f + a);
                        if (p.Tfx == 2) a = p.Tcc ? Math.Min(255f, ta + a) : a;
                        else if (p.Tcc) a = ta;
                        break;
                }
            }

            int ir = Clamp255(r), ig = Clamp255(g), ib = Clamp255(b), ia = Clamp255(a);

            bool writeFb = true, writeZ = !p.ZMask;
            if (p.Ate)
            {
                bool pass = CompareTest(p.Atst, ia, p.Aref);
                if (!pass)
                {
                    switch (p.Afail)
                    {
                        case 0: return;                                  // KEEP
                        case 1: writeZ = false; break;                   // FB_ONLY
                        case 2: writeFb = false; break;                  // ZB_ONLY
                        default: writeZ = false; break;                  // RGB_ONLY
                    }
                }
            }

            // depth test
            if (p.Zte)
            {
                uint zold = ReadPixel(p.ZPsm, p.ZBase, p.FbBw, x, y);
                if (p.ZPsm == PsmZ24) zold &= 0xFFFFFF;
                uint zz = p.ZPsm == PsmZ16 || p.ZPsm == PsmZ16S ? (z >> 16) : (p.ZPsm == PsmZ24 ? (z & 0xFFFFFF) : z);
                bool pass;
                switch (p.Ztst)
                {
                    case 0: pass = false; break;
                    case 1: pass = true; break;
                    case 2: pass = zz >= zold; break;
                    default: pass = zz > zold; break;
                }
                if (!pass) return;
            }
            if (writeZ && p.Zte)
            {
                uint zw = p.ZPsm == PsmZ16 || p.ZPsm == PsmZ16S ? (z >> 16) : (p.ZPsm == PsmZ24 ? (z & 0xFFFFFF) : z);
                WritePixel(p.ZPsm, p.ZBase, p.FbBw, x, y, zw);
            }

            if (!writeFb) return;

            // baca framebuffer (untuk blend / mask)
            uint dst = ReadPixel(p.FbPsm, p.FbBase, p.FbBw, x, y);
            int dr, dg, db, da;
            if (p.FbPsm == PsmCt16 || p.FbPsm == PsmCt16S)
            {
                dr = (int)((dst & 0x1F) << 3); dg = (int)(((dst >> 5) & 0x1F) << 3); db = (int)(((dst >> 10) & 0x1F) << 3);
                da = (dst & 0x8000) != 0 ? 0x80 : 0;
            }
            else if (p.FbPsm == PsmCt24)
            {
                dr = (int)(dst & 0xFF); dg = (int)((dst >> 8) & 0xFF); db = (int)((dst >> 16) & 0xFF); da = 0x80;
            }
            else
            {
                dr = (int)(dst & 0xFF); dg = (int)((dst >> 8) & 0xFF); db = (int)((dst >> 16) & 0xFF); da = (int)(dst >> 24);
            }

            if (p.Abe)
            {
                int ar, ag, ab;
                switch (p.AlphaA) { case 0: ar = ir; ag = ig; ab = ib; break; case 1: ar = dr; ag = dg; ab = db; break; default: ar = ag = ab = 0; break; }
                int br, bg, bb;
                switch (p.AlphaB) { case 0: br = ir; bg = ig; bb = ib; break; case 1: br = dr; bg = dg; bb = db; break; default: br = bg = bb = 0; break; }
                int cc;
                switch (p.AlphaC) { case 0: cc = ia; break; case 1: cc = da; break; default: cc = p.AlphaFix; break; }
                int er, eg, eb;
                switch (p.AlphaD) { case 0: er = ir; eg = ig; eb = ib; break; case 1: er = dr; eg = dg; eb = db; break; default: er = eg = eb = 0; break; }
                int nr = (((ar - br) * cc) >> 7) + er;
                int ng = (((ag - bg) * cc) >> 7) + eg;
                int nb = (((ab - bb) * cc) >> 7) + eb;
                if (p.ColClamp)
                {
                    nr = nr < 0 ? 0 : (nr > 255 ? 255 : nr);
                    ng = ng < 0 ? 0 : (ng > 255 ? 255 : ng);
                    nb = nb < 0 ? 0 : (nb > 255 ? 255 : nb);
                }
                else { nr &= 0xFF; ng &= 0xFF; nb &= 0xFF; }
                ir = nr; ig = ng; ib = nb;
            }

            uint value;
            if (p.FbPsm == PsmCt16 || p.FbPsm == PsmCt16S)
                value = (uint)((ir >> 3) | ((ig >> 3) << 5) | ((ib >> 3) << 10) | ((ia & 0x80) != 0 ? 0x8000 : 0));
            else
                value = (uint)(ir | (ig << 8) | (ib << 16) | (ia << 24));
            if (p.Fba) value |= p.FbPsm == PsmCt16 || p.FbPsm == PsmCt16S ? 0x8000u : 0x80000000u;

            if (p.FbMask != 0) value = (dst & p.FbMask) | (value & ~p.FbMask);
            WritePixel(p.FbPsm, p.FbBase, p.FbBw, x, y, value);
            PixelsDrawn++;
        }

        // ------------------------------------------------------------ primitif

        /// <summary>Jika tidak null, setiap primitif dicatat (debugging).</summary>
        public System.Collections.Generic.List<string> Trace;

        private void Note(string kind, Pipe p, Vertex a, Vertex b, Vertex c)
        {
            Trace.Add(kind + " fb=" + (p.FbBase / 32) + "/" + p.FbBw + "/" + p.FbPsm.ToString("X") +
                      " v0=(" + (a.X / 16.0).ToString("0.#") + "," + (a.Y / 16.0).ToString("0.#") + ",z" + a.Z + ")" +
                      " v1=(" + (b.X / 16.0).ToString("0.#") + "," + (b.Y / 16.0).ToString("0.#") + ")" +
                      " v2=(" + (c.X / 16.0).ToString("0.#") + "," + (c.Y / 16.0).ToString("0.#") + ")" +
                      " rgba=" + (int)b.R + "," + (int)b.G + "," + (int)b.B + "," + (int)b.A +
                      " tme=" + p.Tme + " abe=" + p.Abe + " ztst=" + (p.Zte ? p.Ztst.ToString() : "off") + " ate=" + p.Ate +
                      (p.Tme ? " tex(tbp=" + p.TexBase + " bw=" + p.TexBw + " psm=" + p.TexPsm.ToString("X") + " " + p.TexW + "x" + p.TexH + " tfx=" + p.Tfx + " tcc=" + p.Tcc + " fst=" + p.Fst + " lin=" + p.Linear + " uv=" + b.U.ToString("0.#") + "," + b.V.ToString("0.#") + " st=" + b.S.ToString("0.###") + "," + b.T.ToString("0.###") + "," + b.Q.ToString("0.###") + ")" : "") +
                      (p.Abe ? " alpha(" + p.AlphaA + p.AlphaB + p.AlphaC + p.AlphaD + " fix=" + p.AlphaFix + ")" : "") +
                      (p.Ate ? " atest(" + p.Atst + "," + p.Aref + "," + p.Afail + ")" : "") +
                      " sc=" + p.ScX0 + "," + p.ScY0 + "-" + p.ScX1 + "," + p.ScY1);
        }

        private void DrawPoint(Vertex v)
        {
            PrimitivesDrawn++;
            Pipe p = PreparePipe();
            Fragment(p, v.X >> 4, v.Y >> 4, v.Z, v.R, v.G, v.B, v.A, v.U, v.V, v.S, v.T, v.Q);
        }

        private void DrawLine(Vertex a, Vertex b)
        {
            PrimitivesDrawn++;
            Pipe p = PreparePipe();
            int x0 = a.X >> 4, y0 = a.Y >> 4, x1 = b.X >> 4, y1 = b.Y >> 4;
            int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
            int steps = Math.Max(dx, dy);
            if (steps == 0) { Fragment(p, x0, y0, b.Z, b.R, b.G, b.B, b.A, b.U, b.V, b.S, b.T, b.Q); return; }
            for (int i = 0; i <= steps; i++)
            {
                float f = (float)i / steps;
                float inv = 1 - f;
                uint z = (uint)(a.Z * inv + b.Z * f);
                Fragment(p, x0 + (int)Math.Round((x1 - x0) * f), y0 + (int)Math.Round((y1 - y0) * f), z,
                    p.Iip ? a.R * inv + b.R * f : b.R, p.Iip ? a.G * inv + b.G * f : b.G, p.Iip ? a.B * inv + b.B * f : b.B, p.Iip ? a.A * inv + b.A * f : b.A,
                    a.U * inv + b.U * f, a.V * inv + b.V * f, a.S * inv + b.S * f, a.T * inv + b.T * f, a.Q * inv + b.Q * f);
            }
        }

        private void DrawSprite(Vertex a, Vertex b)
        {
            PrimitivesDrawn++;
            Pipe p = PreparePipe();
            if (Trace != null && Trace.Count < 400) Note("SPRITE", p, a, b, b);
            int x0 = a.X, y0 = a.Y, x1 = b.X, y1 = b.Y;
            Vertex tl = a, br = b;
            if (x0 > x1) { int t = x0; x0 = x1; x1 = t; Vertex tv = tl; tl = br; br = tv; tl.X = x0; br.X = x1; }
            if (y0 > y1) { int t = y0; y0 = y1; y1 = t; float u = tl.V; tl.V = br.V; br.V = u; float ss = tl.T; tl.T = br.T; br.T = ss; }

            int px0 = (x0 + 8) >> 4, px1 = (x1 + 8) >> 4;
            int py0 = (y0 + 8) >> 4, py1 = (y1 + 8) >> 4;
            if (px1 <= px0 || py1 <= py0) return;
            int minx = Math.Max(px0, p.ScX0), maxx = Math.Min(px1 - 1, p.ScX1);
            int miny = Math.Max(py0, p.ScY0), maxy = Math.Min(py1 - 1, p.ScY1);
            float w = px1 - px0, h = py1 - py0;
            for (int y = miny; y <= maxy; y++)
            {
                float fy = (y + 0.5f - py0) / h;
                for (int x = minx; x <= maxx; x++)
                {
                    float fx = (x + 0.5f - px0) / w;
                    float u = tl.U + (br.U - tl.U) * fx;
                    float v = tl.V + (br.V - tl.V) * fy;
                    float s = tl.S + (br.S - tl.S) * fx;
                    float t = tl.T + (br.T - tl.T) * fy;
                    Fragment(p, x, y, br.Z, br.R, br.G, br.B, br.A, u, v, s, t, br.Q);
                }
            }
        }

        private static long Edge(long ax, long ay, long bx, long by, long px, long py)
        {
            return (bx - ax) * (py - ay) - (by - ay) * (px - ax);
        }

        private static bool TopLeft(long ax, long ay, long bx, long by)
        {
            // area positif: tepi atas (horizontal ke kiri) atau tepi kiri (naik)
            return (ay == by && bx < ax) || by < ay;
        }

        private void DrawTriangle(Vertex v0, Vertex v1, Vertex v2)
        {
            PrimitivesDrawn++;
            Pipe p = PreparePipe();
            if (Trace != null && Trace.Count < 400) Note("TRI", p, v0, v1, v2);

            long area = Edge(v0.X, v0.Y, v1.X, v1.Y, v2.X, v2.Y);
            if (area == 0) return;
            if (area < 0)
            {
                Vertex tmp = v1; v1 = v2; v2 = tmp;
                area = -area;
            }

            int minx = Math.Max(Math.Min(v0.X, Math.Min(v1.X, v2.X)) >> 4, p.ScX0);
            int maxx = Math.Min((Math.Max(v0.X, Math.Max(v1.X, v2.X)) + 15) >> 4, p.ScX1);
            int miny = Math.Max(Math.Min(v0.Y, Math.Min(v1.Y, v2.Y)) >> 4, p.ScY0);
            int maxy = Math.Min((Math.Max(v0.Y, Math.Max(v1.Y, v2.Y)) + 15) >> 4, p.ScY1);
            if (maxx < minx || maxy < miny) return;

            bool tl0 = TopLeft(v1.X, v1.Y, v2.X, v2.Y);
            bool tl1 = TopLeft(v2.X, v2.Y, v0.X, v0.Y);
            bool tl2 = TopLeft(v0.X, v0.Y, v1.X, v1.Y);
            double invArea = 1.0 / area;
            bool flat = !p.Iip;

            for (int y = miny; y <= maxy; y++)
            {
                long py = y * 16L + 8;
                for (int x = minx; x <= maxx; x++)
                {
                    long px = x * 16L + 8;
                    long w0 = Edge(v1.X, v1.Y, v2.X, v2.Y, px, py);
                    long w1 = Edge(v2.X, v2.Y, v0.X, v0.Y, px, py);
                    long w2 = Edge(v0.X, v0.Y, v1.X, v1.Y, px, py);
                    if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                    if ((w0 == 0 && !tl0) || (w1 == 0 && !tl1) || (w2 == 0 && !tl2)) continue;

                    float l0 = (float)(w0 * invArea), l1 = (float)(w1 * invArea), l2 = (float)(w2 * invArea);
                    uint z = (uint)(v0.Z * l0 + v1.Z * l1 + v2.Z * l2);
                    float r, g, b, a;
                    if (flat) { r = v2.R; g = v2.G; b = v2.B; a = v2.A; }
                    else
                    {
                        r = v0.R * l0 + v1.R * l1 + v2.R * l2;
                        g = v0.G * l0 + v1.G * l1 + v2.G * l2;
                        b = v0.B * l0 + v1.B * l1 + v2.B * l2;
                        a = v0.A * l0 + v1.A * l1 + v2.A * l2;
                    }
                    float u = v0.U * l0 + v1.U * l1 + v2.U * l2;
                    float v = v0.V * l0 + v1.V * l1 + v2.V * l2;
                    float s = v0.S * l0 + v1.S * l1 + v2.S * l2;
                    float t = v0.T * l0 + v1.T * l1 + v2.T * l2;
                    float q = v0.Q * l0 + v1.Q * l1 + v2.Q * l2;
                    Fragment(p, x, y, z, r, g, b, a, u, v, s, t, q);
                }
            }
        }
    }
}
