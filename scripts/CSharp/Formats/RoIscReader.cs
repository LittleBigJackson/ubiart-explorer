using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace UbiArtExplorer.Scenes
{
	/// <summary>One point of a frieze outline (Origins / Jungle Run PolyLineEdge).</summary>
	public struct RoFriezePoint
	{
		public float X, Y, Scale;
		public uint HoleMode;        // 0 none, 1 collision, 2 visual, 3 both
		public bool SwitchTexture;
	}

	/// <summary>One object of an Origins / Jungle Run .isc.ckd: actor, sub-scene actor or frieze.</summary>
	public sealed class RoObject
	{
		public enum Kind { Actor, SubScene, Frieze }

		public Kind Type;
		public string Name = "";            // USERFRIENDLY, e.g. "p_camforward@1350997912199"
		public string TemplatePath = "";    // actors: "pasta/.../x.act"
		public string ConfigPath = "";      // friezes: "pasta/.../x.fcg"
		public float X, Y, Z, ScaleX = 1f, ScaleY = 1f, Angle;
		public float AabbMinX, AabbMinY, AabbMaxX, AabbMaxY;
		public List<RoFriezePoint> Points = new();   // friezes only
		public bool Loop;                   // friezes: closed outline (second flag word after the points)
		public int Offset;                  // byte offset of the class CRC
		public int Parent = -1;             // index in the object list of the owning sub-scene actor, -1 = scene root
		public float WorldX, WorldY, WorldZ, WorldScaleX = 1f, WorldScaleY = 1f, WorldAngle;
	}

	/// <summary>
	/// Reader for Rayman Origins / Jungle Run .isc.ckd (big-endian). Layout, verified on a Jungle Run level
	/// (ball_of_the_dead: 64 actors, 49 friezes, 18 sub-scene actors, all found, every frieze with its .fcg):
	///
	///   classCRC u32 (actor 97CA628B, sub-scene actor 4FA40F09, frieze 99BA2AA8; same CRCs as Legends)
	///   8 bytes of BaseObject data (00 29 98 AA + a timestamp)
	///   POS2D 2xf32, RELATIVEZ f32, ANGLE f32 (radians), SCALE 2xf32      (Pickable, RJR/RO order)
	///   USERFRIENDLY string (u32 len + bytes), OFFSCREEN_UPDATE_OVERRIDE u32, UPDATE_TYPE u32,
	///   AABB_RELATIVE 4xf32 (min x, min y, max x, max y)
	///   actor:  template Path (folder, file, u32 id, u32 0); there is no xFLIPPED in this layout
	///   frieze: LOCAL_POINTS count u32, then per point POS 2xf32, HoleMode u32, Scale f32, SwitchTexture u32;
	///           then pivot / loop / user pivot, then ConfigName Path (.fcg)
	///
	/// Components, nested scenes and friezes have no length prefix, so records are located by their class CRC
	/// and each header is validated (sane floats, printable name). Sub-scene children are listed flat, in file
	/// order, with positions relative to their parent (same limitation as the Legends reader).
	/// Friezes in this format carry no baked mesh, only the outline and a config: the mesh has to be built
	/// from the outline + the .fcg at load time.
	/// </summary>
	public static class RoIscReader
	{
		const uint CrcActor = 0x97CA628B;
		const uint CrcSubScene = 0x4FA40F09;
		const uint CrcFrieze = 0x99BA2AA8;

		/// <summary>True when the file looks like an Origins / Jungle Run scene rather than a Legends one.</summary>
		public static bool LooksLikeOrigins(byte[] d)
		{
			// Legends actors carry ".tpl" templates, Origins ones ".act"; friezes in Origins start with a CRC too.
			int acts = 0, tpls = 0;
			ReadOnlySpan<byte> s = d;
			for (int i = 0; i + 4 <= d.Length && acts + tpls < 8; i++)
			{
				if (d[i] != (byte)'.') continue;
				if (s.Slice(i, 4).SequenceEqual(".act"u8)) acts++;
				else if (s.Slice(i, 4).SequenceEqual(".tpl"u8)) tpls++;
			}
			return acts > tpls;
		}

		public static List<RoObject> Read(byte[] d)
		{
			var list = new List<RoObject>();

			for (int o = 0; o + 64 <= d.Length; o++)
			{
				uint crc = U(d, o);
				if (crc != CrcActor && crc != CrcSubScene && crc != CrcFrieze) continue;

				RoObject? obj = TryRead(d, o, crc);
				if (obj != null) list.Add(obj);
				// no skipping: sub-scenes contain more records
			}

			return list;
		}

		static RoObject? TryRead(byte[] d, int o, uint crc)
		{
			try
			{
				int p = o + 4 + 8;
				var r = new RoObject
				{
					Offset = o,
					Type = crc == CrcFrieze ? RoObject.Kind.Frieze : crc == CrcSubScene ? RoObject.Kind.SubScene : RoObject.Kind.Actor,
					X = F(d, p), Y = F(d, p + 4), Z = F(d, p + 8), Angle = F(d, p + 12),
					ScaleX = F(d, p + 16), ScaleY = F(d, p + 20)
				};

				foreach (float v in new[] { r.X, r.Y, r.Z, r.Angle, r.ScaleX, r.ScaleY })
					if (float.IsNaN(v) || Math.Abs(v) > 1e5f) return null;

				r.Name = Str(d, ref p, p + 24);
				if (r.Name.Length == 0 || !Printable(r.Name)) return null;

				p += 8;   // OFFSCREEN_UPDATE_OVERRIDE, UPDATE_TYPE
				r.AabbMinX = F(d, p); r.AabbMinY = F(d, p + 4); r.AabbMaxX = F(d, p + 8); r.AabbMaxY = F(d, p + 12);
				p += 16;

				if (r.Type == RoObject.Kind.Frieze)
				{
					uint n = U(d, p);
					if (n > 2000 || p + 4 + n * 20 > d.Length) return null;
					p += 4;

					for (int i = 0; i < n; i++, p += 20)
					{
						r.Points.Add(new RoFriezePoint
						{
							X = F(d, p), Y = F(d, p + 4), HoleMode = U(d, p + 8),
							Scale = F(d, p + 12), SwitchTexture = U(d, p + 16) != 0
						});
					}

					// First word after the points is 1 (pivot mode), the second is the loop flag: 1 for ground fills,
					// overlays and level-design polygons, 0 for grass strips, plants, sky and god rays
					// (checked on all 172 friezes of w1_level_01).
					if (p + 8 <= d.Length) r.Loop = U(d, p + 4) == 1;

					// then the ConfigName path. Look for it.
					for (int skip = 0; skip <= 40; skip += 4)
					{
						try
						{
							int q = p + skip;
							string path = ReadPath(d, ref q);
							if (path.EndsWith(".fcg", StringComparison.OrdinalIgnoreCase)) { r.ConfigPath = path; break; }
						}
						catch (FormatException) { }
					}

					// The USERFRIENDLY name is "<config path>@<id>": fall back to it.
					if (r.ConfigPath.Length == 0)
					{
						int at = r.Name.IndexOf('@');
						string head = at > 0 ? r.Name.Substring(0, at) : r.Name;
						if (head.EndsWith(".fcg", StringComparison.OrdinalIgnoreCase)) r.ConfigPath = head;
					}

					return r.ConfigPath.Length == 0 ? null : r;
				}

				r.TemplatePath = ReadPath(d, ref p);
				if (!r.TemplatePath.EndsWith(".act", StringComparison.OrdinalIgnoreCase)) return null;
				return r;
			}
			catch (Exception) { return null; }
		}

		// ------------------------------------------------------------------ hierarchy

		const uint Marker = 0xBD49D10D;   // start of a serialized scene (root, and inside every sub-scene actor)

		/// <summary>
		/// Rebuilds sub-scene nesting. Layout (verified on ball_of_the_dead, all 131 objects assigned):
		/// root = marker, u32 friezeCount, friezes, u32 actorCount, actors. A sub-scene actor holds two markers
		/// after its header; after the LAST one come u32 friezeCount, its friezes, then (if it has actors) a
		/// u32 actorCount right before the first one. "No actors" cannot be told from the parent's next object,
		/// so every possibility is explored (same approach as the Legends reader). Returns false when the
		/// nesting could not be rebuilt; Parent stays -1 then and World = local.
		/// </summary>
		public static bool BuildHierarchy(byte[] d, List<RoObject> objs)
		{
			int n = objs.Count;
			foreach (var o in objs) o.Parent = -1;
			if (n == 0 || d.Length < 32) return false;

			var one = new Dictionary<int, HashSet<int>>();
			var seq = new Dictionary<(int, int), HashSet<int>>();

			int Next(int i) => i + 1 < n ? objs[i + 1].Offset : d.Length;

			int MarkerBetween(int a, int b)
			{
				int last = -1;
				for (int p = a; p + 4 <= b && p + 4 <= d.Length; p++) if (U(d, p) == Marker) last = p;
				return last;
			}

			HashSet<int> One(int i)
			{
				if (one.TryGetValue(i, out var cached)) return cached;
				var ends = new HashSet<int> { i + 1 };
				if (objs[i].Type == RoObject.Kind.SubScene)
				{
					int mk = MarkerBetween(objs[i].Offset + 4, Next(i));
					if (mk >= 0 && mk + 8 <= d.Length)
					{
						ends = new HashSet<int>();
						uint fc = U(d, mk + 4);
						bool ok = fc <= (uint)(n - i - 1);
						for (int k = 0; ok && k < fc; k++) ok = objs[i + 1 + k].Type == RoObject.Kind.Frieze;
						if (ok)
						{
							int j = i + 1 + (int)fc;
							ends.Add(j);   // no actors
							if (j < n && objs[j].Type != RoObject.Kind.Frieze && objs[j].Offset >= 4)
							{
								uint a = U(d, objs[j].Offset - 4);
								if (a >= 1 && a <= (uint)(n - j)) ends.UnionWith(Seq(j, (int)a));
							}
						}
						if (ends.Count == 0) ends.Add(i + 1);
					}
				}
				one[i] = ends;
				return ends;
			}

			HashSet<int> Seq(int start, int count)
			{
				if (seq.TryGetValue((start, count), out var cached)) return cached;
				var cur = new HashSet<int> { start };
				for (int k = 0; k < count && cur.Count > 0; k++)
				{
					var nx = new HashSet<int>();
					foreach (int p in cur) if (p < n) nx.UnionWith(One(p));
					cur = nx;
				}
				seq[(start, count)] = cur;
				return cur;
			}

			// root scene
			int rootMarker = -1;
			for (int p = 0; p + 8 <= Math.Min(d.Length, objs[0].Offset); p++) if (U(d, p) == Marker) { rootMarker = p; break; }
			if (rootMarker < 0) return false;

			uint rf = U(d, rootMarker + 4);
			if (rf > (uint)n) return false;
			int rootFriezes = (int)rf;
			for (int k = 0; k < rootFriezes; k++) if (objs[k].Type != RoObject.Kind.Frieze) return false;

			int rootActors = 0;
			if (rootFriezes < n)
			{
				uint a = U(d, objs[rootFriezes].Offset - 4);
				if (a > (uint)(n - rootFriezes)) return false;
				rootActors = (int)a;
			}

			if (!Seq(rootFriezes, rootActors).Contains(n)) return false;

			void TraceSeq(int start, int count, int end, int par)
			{
				var layers = new List<Dictionary<int, int>> { new() { [start] = -1 } };
				for (int k = 0; k < count; k++)
				{
					var nx = new Dictionary<int, int>();
					foreach (int p in layers[k].Keys)
					{
						if (p >= n) continue;
						foreach (int e in One(p)) nx.TryAdd(e, p);
					}
					layers.Add(nx);
				}

				var spans = new List<(int Src, int Dst)>();
				int cur = end;
				for (int k = count; k >= 1; k--) { int src = layers[k][cur]; spans.Add((src, cur)); cur = src; }
				spans.Reverse();

				foreach (var (src, dst) in spans)
				{
					objs[src].Parent = par;
					if (objs[src].Type == RoObject.Kind.SubScene && dst > src + 1) TraceOne(src, dst);
				}
			}

			void TraceOne(int i, int end)
			{
				int mk = MarkerBetween(objs[i].Offset + 4, Next(i));
				int fc = (int)U(d, mk + 4);
				for (int k = 0; k < fc; k++) objs[i + 1 + k].Parent = i;
				int j = i + 1 + fc;
				if (end > j) TraceSeq(j, (int)U(d, objs[j].Offset - 4), end, i);
			}

			// Root friezes keep Parent = -1 (already set).
			TraceSeq(rootFriezes, rootActors, n, -1);
			return true;
		}

		struct Xf { public float X, Y, Z, Sx, Sy, A; }

		static Xf Compose(Xf p, Xf c)
		{
			float lx = c.X * p.Sx, ly = c.Y * p.Sy;
			float cos = MathF.Cos(p.A), sin = MathF.Sin(p.A);
			return new Xf { X = p.X + lx * cos - ly * sin, Y = p.Y + lx * sin + ly * cos, Z = p.Z + c.Z, Sx = p.Sx * c.Sx, Sy = p.Sy * c.Sy, A = p.A + c.A };
		}

		/// <summary>Fills World* from Parent (parents come before their children in file order).</summary>
		public static void ApplyWorld(List<RoObject> objs, bool nested)
		{
			var world = new Xf[objs.Count];
			for (int i = 0; i < objs.Count; i++)
			{
				var o = objs[i];
				var local = new Xf { X = o.X, Y = o.Y, Z = o.Z, Sx = o.ScaleX, Sy = o.ScaleY, A = o.Angle };
				var xf = nested && o.Parent >= 0 && o.Parent < i ? Compose(world[o.Parent], local) : local;
				world[i] = xf;
				o.WorldX = xf.X; o.WorldY = xf.Y; o.WorldZ = xf.Z; o.WorldScaleX = xf.Sx; o.WorldScaleY = xf.Sy; o.WorldAngle = xf.A;
			}
		}

		// ------------------------------------------------------------------ adapter to the Legends scene model

		/// <summary>Reads an Origins / Jungle Run scene into the same SceneData the viewer already shows.</summary>
		public static SceneData ReadScene(byte[] d)
		{
			var objs = Read(d);
			objs.Sort((a, b) => a.Offset.CompareTo(b.Offset));
			bool ok = BuildHierarchy(d, objs);
			ApplyWorld(objs, ok);

			var scene = new SceneData { HierarchyOk = ok };
			var actorIndex = new int[objs.Count];
			for (int i = 0; i < objs.Count; i++) actorIndex[i] = -1;

			for (int i = 0; i < objs.Count; i++)
			{
				var o = objs[i];
				if (o.Type == RoObject.Kind.Frieze) continue;
				actorIndex[i] = scene.Actors.Count;
				scene.Actors.Add(new SceneActor
				{
					Name = o.Name, TemplatePath = o.TemplatePath, IsSubScene = o.Type == RoObject.Kind.SubScene,
					X = o.X, Y = o.Y, Z = o.Z, ScaleX = o.ScaleX, ScaleY = o.ScaleY, Angle = o.Angle, Offset = o.Offset,
					Parent = o.Parent >= 0 ? actorIndex[o.Parent] : -1,
					WorldX = o.WorldX, WorldY = o.WorldY, WorldZ = o.WorldZ, WorldScaleX = o.WorldScaleX, WorldScaleY = o.WorldScaleY, WorldAngle = o.WorldAngle
				});
			}

			for (int i = 0; i < objs.Count; i++)
			{
				var o = objs[i];
				if (o.Type != RoObject.Kind.Frieze) continue;
				var f = new SceneFrieze
				{
					Name = o.Name, ConfigPath = o.ConfigPath, HasHeader = true, Offset = o.Offset, HeaderOffset = o.Offset,
					X = o.X, Y = o.Y, Z = o.Z, ScaleX = o.ScaleX, ScaleY = o.ScaleY, Angle = o.Angle,
					Parent = o.Parent >= 0 ? actorIndex[o.Parent] : -1,
					WorldX = o.WorldX, WorldY = o.WorldY, WorldZ = o.WorldZ, WorldScaleX = o.WorldScaleX, WorldScaleY = o.WorldScaleY, WorldAngle = o.WorldAngle
				};
				f.Synthetic = true;
				f.Loop = o.Loop;
				foreach (var pt in o.Points) f.Outline.Add((pt.X, pt.Y, pt.Scale));
				RebuildMesh(f, 0f, 0f);
				scene.Friezes.Add(f);
			}

			return scene;
		}

		/// <summary>Assumed texture density for generated friezes (texture pixels per world unit).</summary>
		public static float PixelsPerUnit = 64f;

		/// <summary>
		/// Stage-2 stand-in for the real frieze mesh (the engine builds that from the .fcg edge atlas, which is not
		/// decoded yet). Closed outlines become a filled polygon with the texture tiled in world space; open ones a
		/// strip along the line, as tall as the texture and tiled along its length. texW / texH are the texture size in
		/// pixels (0 = unknown yet, a square default is used); call again when the texture arrives.
		/// </summary>
		public static void RebuildMesh(SceneFrieze f, float texW, float texH)
		{
			f.Vertices.Clear();
			f.Indices.Clear();
			if (f.Outline.Count < 2) return;

			if (texW <= 0f) texW = PixelsPerUnit;
			if (texH <= 0f) texH = PixelsPerUnit;
			float tileW = Math.Max(texW / PixelsPerUnit, 0.01f), tileH = Math.Max(texH / PixelsPerUnit, 0.01f);

			if (IsFill(f) && f.Outline.Count >= 3 && BuildFill(f, tileW, tileH)) return;
			BuildStrip(f, f.CfgLength > 0f ? f.CfgLength : tileW, f.CfgHeight > 0f ? f.CfgHeight : tileH);
		}

		/// <summary>
		/// Reads the two size floats of a sky-style Origins .fcg: they follow the constants 0.75 and pi/4 (3F400000 3F490FDB),
		/// then one factor, then A and B. Seen: clouds 50 / 100, cloud background 100 / 400, skyback 10 / 10. Assumed
		/// (not confirmed): A = strip height in world units, B = length of one texture repeat. Returns false when the
		/// marker is absent or the values look wrong.
		/// </summary>
		public static bool TryReadConfigSize(byte[] fcg, out float height, out float length)
		{
			height = length = 0f;
			ReadOnlySpan<byte> key = new byte[] { 0x3F, 0x40, 0x00, 0x00, 0x3F, 0x49, 0x0F, 0xDB };
			int i = ((ReadOnlySpan<byte>)fcg).IndexOf(key);
			if (i < 0 || i + 20 > fcg.Length) return false;
			float a = F(fcg, i + 12), b = F(fcg, i + 16);
			if (float.IsNaN(a) || float.IsNaN(b) || a < 0.1f || b < 0.1f || a > 5000f || b > 5000f) return false;
			height = a; length = b;
			return true;
		}

		// The loop flag marks most ground fills, but not all: friezeTest/ground_base.fcg (4 points, flag 0) is a filled
		// block in the game. Until the .fcg itself is decoded, config names that say "fill" or "ground_base" count as fills too.
		static bool IsFill(SceneFrieze f)
		{
			if (f.Loop) return true;
			string c = f.ConfigPath.ToLowerInvariant();
			return c.Contains("fill") || c.Contains("ground_base");
		}

		static bool BuildFill(SceneFrieze f, float tileW, float tileH)
		{
			var pts = new List<(float X, float Y)>();
			foreach (var p in f.Outline) pts.Add((p.X, p.Y));
			if (pts.Count > 3 && Math.Abs(pts[0].X - pts[^1].X) < 1e-3f && Math.Abs(pts[0].Y - pts[^1].Y) < 1e-3f)
				pts.RemoveAt(pts.Count - 1);
			if (pts.Count < 3) return false;

			float area = 0f;
			for (int i = 0; i < pts.Count; i++) { var a = pts[i]; var b = pts[(i + 1) % pts.Count]; area += a.X * b.Y - b.X * a.Y; }
			if (Math.Abs(area) < 1e-6f) return false;
			bool ccw = area > 0f;

			var idx = new List<int>();
			for (int i = 0; i < pts.Count; i++) idx.Add(i);
			var tris = new List<int>();

			float Cross(int a, int b, int c) =>
				(pts[b].X - pts[a].X) * (pts[c].Y - pts[a].Y) - (pts[b].Y - pts[a].Y) * (pts[c].X - pts[a].X);

			bool Inside(int a, int b, int c, int p)
			{
				float s = ccw ? 1f : -1f;
				return s * Cross(a, b, p) >= 0f && s * Cross(b, c, p) >= 0f && s * Cross(c, a, p) >= 0f;
			}

			int guard = pts.Count * pts.Count + 16;
			int at = 0;
			while (idx.Count > 3 && guard-- > 0)
			{
				int n = idx.Count;
				int ia = idx[(at + n - 1) % n], ib = idx[at % n], ic = idx[(at + 1) % n];
				bool convex = (ccw ? 1f : -1f) * Cross(ia, ib, ic) > 1e-9f;
				bool ear = convex;
				for (int k = 0; ear && k < n; k++)
				{
					int q = idx[k];
					if (q == ia || q == ib || q == ic) continue;
					if (Inside(ia, ib, ic, q)) ear = false;
				}

				if (ear) { tris.Add(ia); tris.Add(ib); tris.Add(ic); idx.RemoveAt(at % n); at = at % Math.Max(idx.Count, 1); }
				else at = (at + 1) % n;
			}

			if (idx.Count == 3) { tris.Add(idx[0]); tris.Add(idx[1]); tris.Add(idx[2]); }
			if (tris.Count < 3) return false;   // self-intersecting outline: fall back to the strip

			foreach (var p in pts)
				f.Vertices.Add(new FriezeVertex { X = p.X, Y = p.Y, Z = 0f, U = p.X / tileW, V = -p.Y / tileH, Argb = 0xFFFFFFFF });
			f.Indices.AddRange(tris);
			return true;
		}

		static void BuildStrip(SceneFrieze f, float tileW, float tileH)
		{
			var pts = f.Outline;
			float run = 0f;

			for (int i = 0; i < pts.Count; i++)
			{
				var p = pts[i];
				var a = pts[Math.Max(i - 1, 0)];
				var b = pts[Math.Min(i + 1, pts.Count - 1)];
				float tx = b.X - a.X, ty = b.Y - a.Y;
				float len = MathF.Sqrt(tx * tx + ty * ty);
				if (len < 1e-6f) { tx = 1f; ty = 0f; } else { tx /= len; ty /= len; }
				float nx = -ty, ny = tx;
				float w = tileH * (p.Scale > 0f ? p.Scale : 1f) * 0.5f;

				if (i > 0) { float dx = p.X - pts[i - 1].X, dy = p.Y - pts[i - 1].Y; run += MathF.Sqrt(dx * dx + dy * dy); }

				// normal points up for a left-to-right outline: top edge = V 0
				f.Vertices.Add(new FriezeVertex { X = p.X + nx * w, Y = p.Y + ny * w, Z = 0f, U = run / tileW, V = 0f, Argb = 0xFFFFFFFF });
				f.Vertices.Add(new FriezeVertex { X = p.X - nx * w, Y = p.Y - ny * w, Z = 0f, U = run / tileW, V = 1f, Argb = 0xFFFFFFFF });

				if (i > 0)
				{
					int v = i * 2;
					f.Indices.AddRange(new[] { v - 2, v - 1, v, v - 1, v + 1, v });
				}
			}
		}

		static string ReadPath(byte[] d, ref int p)
		{
			string folder = Str(d, ref p, p);
			string file = Str(d, ref p, p);
			p += 8;   // id + padding
			return folder + file;
		}

		// Reads a u32-length string at `at`; `p` ends up after it.
		static string Str(byte[] d, ref int p, int at)
		{
			uint n = U(d, at);
			if (n > 400 || at + 4 + n > d.Length) throw new FormatException();
			for (int i = 0; i < n; i++) { byte c = d[at + 4 + i]; if (c < 32 || c > 126) throw new FormatException(); }
			p = at + 4 + (int)n;
			return Encoding.ASCII.GetString(d, at + 4, (int)n);
		}

		static bool Printable(string s) { foreach (char c in s) if (c < 32 || c > 126) return false; return true; }
		static uint U(byte[] d, int p) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4));
		static float F(byte[] d, int p) => BinaryPrimitives.ReadSingleBigEndian(d.AsSpan(p, 4));
	}
}
