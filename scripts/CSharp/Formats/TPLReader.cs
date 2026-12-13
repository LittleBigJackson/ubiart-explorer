using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace UbiArtExplorer.Scenes
{
    /// <summary>
    /// Extracts the asset paths an actor template (.tpl.ckd) refers to: skeleton, PBK packs,
    /// animations, textures, material shaders. It does not parse the component tree.
    /// Path = u32 len + folder, u32 len + file, u32 id, u32 0 (verified on mexicanskeleton*.tpl).
    /// </summary>
    public sealed class TemplateAssets
    {
        public List<string> Skeletons = new(), Packs = new(), Animations = new(), Textures = new(), Other = new();
    }

    public static class TPLReader
    {
        static readonly string[] Exts = { ".skl", ".pbk", ".anm", ".tga", ".png", ".msh", ".tpl" };

        public static TemplateAssets Read(byte[] d)
        {
            var r = new TemplateAssets();
            var seen = new HashSet<string>();
            for (int o = 0; o + 12 <= d.Length; o++)
            {
                uint n = U(d, o);
                if (n > 200 || o + 8 + n > d.Length) continue;
                uint m = U(d, o + 4 + (int)n);
                if (m < 5 || m > 100 || (long)o + 16 + n + m > d.Length) continue;
                int fp = o + 4, gp = o + 8 + (int)n;
                if (!Ascii(d, fp, (int)n) || !Ascii(d, gp, (int)m)) continue;
                string file = Encoding.ASCII.GetString(d, gp, (int)m);
                string ext = Array.Find(Exts, e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase));
                if (ext == null) continue;
                string full = Encoding.ASCII.GetString(d, fp, (int)n) + file;
                if (!seen.Add(full)) continue;
                switch (ext)
                {
                    case ".skl": r.Skeletons.Add(full); break;
                    case ".pbk": r.Packs.Add(full); break;
                    case ".anm": r.Animations.Add(full); break;
                    case ".tga": case ".png": r.Textures.Add(full); break;
                    default: r.Other.Add(full); break;
                }
            }
            return r;
        }

        static bool Ascii(byte[] d, int p, int n) { for (int i = 0; i < n; i++) if (d[p + i] < 32 || d[p + i] > 126) return false; return true; }
        static uint U(byte[] d, int p) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4));
    }
}
