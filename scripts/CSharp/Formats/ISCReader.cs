using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace UbiArtExplorer.Scenes
{
	/// <summary>One actor (or sub-scene actor) found in an .isc.ckd. Plain data, no Godot types.</summary>
	public sealed class SceneActor
	{
		public string Name = "";
		public string TemplatePath = "";   // folder + file, e.g. ".../mexicanskeleton.tpl"
		public bool IsSubScene;
		public float X, Y, Z, ScaleX = 1f, ScaleY = 1f, Angle;
		public bool Flipped;
		public int Offset;                 // byte offset in the file (useful for debugging)
		public int Parent = -1;            // index in SceneData.Actors of the containing sub-scene actor, -1 = scene root
		// Transform with every parent sub-scene applied (use these to place the actor in the world).
		public float WorldX, WorldY, WorldZ, WorldScaleX = 1f, WorldScaleY = 1f, WorldAngle;
		public bool WorldFlipped;
		public string TemplateFile => TemplatePath.Substring(TemplatePath.LastIndexOf('/') + 1);
	}

	/// <summary>
	/// One frieze (ground, tent, background art...) found in an .isc.ckd. Friezes are not actors:
	/// they have no template, they point at a frieze config (.fcg) that names their textures.
	/// </summary>
	/// <summary>One baked frieze vertex: position, texture coordinates and ARGB colour.</summary>
	public struct FriezeVertex
	{
		public float X, Y, Z, U, V;
		public uint Argb;
	}

	public sealed class SceneFrieze
	{
		public List<FriezeVertex> Vertices = new();   // baked mesh, local space (apply X/Y/Z, scale, angle on top)
		public List<int> Indices = new();             // triangle list into Vertices
		public bool HasMesh => Indices.Count >= 3;
		// Origins / Jungle Run: the scene stores only the outline, so the mesh is generated (RoIscReader.RebuildMesh)
		// and is rebuilt once the texture size is known.
		public bool Synthetic;
		public float CfgHeight, CfgLength;   // strip size read from the .fcg (0 = unknown)
		public bool Loop;                                          // closed outline: filled polygon instead of a strip
		public List<(float X, float Y, float Scale)> Outline = new();
		public string Name = "";
		public string ConfigPath = "";     // e.g. "world/home/levelart/frieze/groundwood.fcg"
		public bool HasHeader;             // false when the name/position could not be found
		public float X, Y, Z, ScaleX = 1f, ScaleY = 1f, Angle;
		public bool Flipped;
		// Colour factor of the frieze instance (RGBA, 0..1): tints the whole frieze, fog and light friezes carry
		// their look here (white.tga fills are only coloured by it). Read 52 bytes after the config path.
		public float ColorR = 1f, ColorG = 1f, ColorB = 1f, ColorA = 1f;
		public int Offset;                 // byte offset of the config path
		public int HeaderOffset;           // byte offset of the name string (valid when HasHeader)
		public int Parent = -1;            // index in SceneData.Actors of the sub-scene actor that owns this frieze, -1 = root
		public float WorldX, WorldY, WorldZ, WorldScaleX = 1f, WorldScaleY = 1f, WorldAngle;
		public bool WorldFlipped;
		public string ConfigFile => ConfigPath.Substring(ConfigPath.LastIndexOf('/') + 1);
	}

	public sealed class SceneData
	{
		public List<SceneActor> Actors = new();
		public List<SceneFrieze> Friezes = new();
		public bool HierarchyOk;   // false: sub-scene nesting could not be rebuilt, everything is flat (World* = local)
	}

	/// <summary>
	/// Read-only reader for Rayman Legends .isc.ckd (big-endian).
	///
	/// Actor layout (verified on two real files): classCRC, RELATIVEZ f32, SCALE 2xf32, xFLIPPED u32,
	/// USERFRIENDLY str, UPDATEDEPENDENCYLIST count u32, POS2D 2xf32, ANGLE f32,
	/// INSTANCEDATAFILE Path, LUA (template) Path, then parentBind + components.
	/// Path = u32 len + folder, u32 len + file, u32 id, u32 0.
	///
	/// Components, friezes and embedded sub-scenes have no length prefix, so they can't be skipped
	/// without a parser for every component class. Instead we locate actor headers by their class
	/// CRC and validate the header strictly (floats sane, printable name, path ending in ".tpl").
	/// On the two sample scenes this found 448/448 and 6/6 actors. Nesting of sub-scenes is NOT
	/// recovered: sub-scene children are listed flat, in file order, and their positions are
	/// relative to the parent sub-scene actor.
	///
	/// Friezes: a frieze has the same header as an actor (RELATIVEZ, SCALE, xFLIPPED, name, 0, POS2D,
	/// ANGLE) but without a class CRC in front, and its frieze config Path (.fcg) comes later in the
	/// record. We find every ".fcg" Path, then take the last valid header between the end of the
	/// previous frieze's config and this one. On home_demoretail this found 54 of the 55 friezes
	/// (the remaining one is listed with HasHeader = false, at position 0).
	/// </summary>
	public static class ISCReader
	{
		const uint CrcActor = 0x97CA628B;
		const uint CrcSubSceneActor = 0x4FA40F09;

		public static SceneData Read(byte[] d)
		{
			var scene = new SceneData();
			for (int o = 0; o + 4 <= d.Length; o++)
			{
				uint crc = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o, 4));
				if (crc != CrcActor && crc != CrcSubSceneActor) continue;
				var a = TryReadHeader(d, o + 4);
				if (a == null) continue;
				a.IsSubScene = crc == CrcSubSceneActor;
				a.Offset = o;
				scene.Actors.Add(a);
				// Do not skip ahead: nested actors live inside sub-scene actors.
			}
			ReadFriezes(d, scene);
			BuildHierarchy(d, scene);
			return scene;
		}

		static SceneActor TryReadHeader(byte[] d, int p)
		{
			try
			{
				var a = new SceneActor();
				a.Z = F(d, p); a.ScaleX = F(d, p + 4); a.ScaleY = F(d, p + 8);
				uint flip = U(d, p + 12); p += 16;
				if (flip > 1 || !(Math.Abs(a.ScaleX) < 1000) || !(Math.Abs(a.ScaleY) < 1000)) return null;
				a.Flipped = flip == 1;
				a.Name = Str(d, ref p);
				if (a.Name.Length == 0 || !Printable(a.Name)) return null;
				// UPDATEDEPENDENCYLIST: count, then per entry { u32, string, u32 } (seen on enemies such as
				// basicjacquouille, whose list holds "groundsquare_2m@2"). Skipping it keeps those actors.
				uint dependencies = U(d, p);
				p += 4;
				if (dependencies > 16) return null;
				for (uint i = 0; i < dependencies; i++)
				{
					p += 4;
					Str(d, ref p);
					p += 4;
				}
				a.X = F(d, p); a.Y = F(d, p + 4); a.Angle = F(d, p + 8); p += 12;
				if (float.IsNaN(a.X) || float.IsNaN(a.Y)) return null;
				ReadPath(d, ref p);                        // INSTANCEDATAFILE
				a.TemplatePath = ReadPath(d, ref p);       // LUA
				if (!a.TemplatePath.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)) return null;
				return a;
			}
			catch (Exception) { return null; }
		}

		// ---------------------------------------------------------------- friezes

		static void ReadFriezes(byte[] d, SceneData scene)
		{
			int previousEnd = 0;

			for (int o = 0; o + 16 <= d.Length; o++)
			{
				string config = TryReadConfigPath(d, o, out int end);
				if (config == null) continue;

				var frieze = new SceneFrieze { ConfigPath = config, Offset = o };
				FindFriezeHeader(d, previousEnd, o, frieze);
				FindFriezeMesh(d, previousEnd, o, frieze);
				ReadFriezeColor(d, end, frieze);

				if (!frieze.HasHeader)
				{
					// Keep it anyway so its textures still load: name it after the config.
					string file = frieze.ConfigFile;
					frieze.Name = file.Substring(0, file.LastIndexOf('.'));
				}

				scene.Friezes.Add(frieze);
				previousEnd = end;
				o = end - 1;
			}
		}

		// Verified on all 2406 frieze records of ju_rl_1_castle_am: four floats in 0..1 at config path end + 52.
		static void ReadFriezeColor(byte[] d, int end, SceneFrieze frieze)
		{
			if (end + 68 > d.Length) return;

			float r = F(d, end + 52), g = F(d, end + 56), b = F(d, end + 60), a = F(d, end + 64);

			foreach (float v in new[] { r, g, b, a })
				if (float.IsNaN(v) || v < -0.001f || v > 4f) return;

			frieze.ColorR = r; frieze.ColorG = g; frieze.ColorB = b; frieze.ColorA = a;
		}

		// Path = u32 len + folder, u32 len + file, u32 id, u32 0, where the file ends in ".fcg".
		static string? TryReadConfigPath(byte[] d, int o, out int end)
		{
			end = 0;
			long n = U(d, o);
			if (n < 1 || n > 200 || o + 8 + n > d.Length) return null;
			if (d[o + 4 + n - 1] != (byte)'/' || !Ascii(d, o + 4, (int)n)) return null;

			long m = U(d, o + 4 + (int)n);
			if (m < 5 || m > 100 || (long)o + 16 + n + m > d.Length) return null;

			int fileStart = o + 8 + (int)n;
			if (!Ascii(d, fileStart, (int)m)) return null;

			string file = Encoding.ASCII.GetString(d, fileStart, (int)m);
			if (!file.EndsWith(".fcg", StringComparison.OrdinalIgnoreCase)) return null;

			end = o + 16 + (int)n + (int)m;
			return Encoding.ASCII.GetString(d, o + 4, (int)n) + file;
		}

		// Takes the last valid actor-style header (without class CRC) in [from, to).
		static void FindFriezeHeader(byte[] d, int from, int to, SceneFrieze frieze)
		{
			for (int q = Math.Max(from, 16); q + 8 < to; q++)
			{
				uint len = U(d, q);
				if (len < 3 || len > 80 || (long)q + 4 + len + 16 > to) continue;

				int p = q + 4 + (int)len;
				if (!NameChars(d, q + 4, (int)len)) continue;

				float z = F(d, q - 16), sx = F(d, q - 12), sy = F(d, q - 8);
				uint flip = U(d, q - 4);
				if (flip > 1 || !(Math.Abs(z) < 1000) || !(Math.Abs(sx) < 1000) || !(Math.Abs(sy) < 1000)) continue;
				if (U(d, p) != 0) continue;

				float x = F(d, p + 4), y = F(d, p + 8), a = F(d, p + 12);
				if (!(Math.Abs(x) < 5000) || !(Math.Abs(y) < 5000) || !(Math.Abs(a) < 10)) continue;

				frieze.Name = Encoding.ASCII.GetString(d, q + 4, (int)len);
				frieze.Z = z; frieze.ScaleX = sx; frieze.ScaleY = sy; frieze.Flipped = flip == 1;
				frieze.X = x; frieze.Y = y; frieze.Angle = a;
				frieze.HasHeader = true;
				frieze.HeaderOffset = q;
				// keep scanning: the last valid header before the config path is the right one
			}
		}


		// The baked mesh sits before the config path, as:
		//   u32 indexCount, indexCount * u16 (triangle list), u32 (0, unknown), u32 vertexCount,
		//   vertexCount * { f32 x, y, z, u32 argb, f32 u, v [, 10 more words when vertex-animated] }
		//   (24 bytes, or 64 bytes for vertex-animated friezes; big-endian)
		// A record can hold several of these blocks. There is no tag to find them by, so we look
		// for the pattern and validate it hard: indices must stay in range and use every vertex.
		// Found on 45 of the 55 friezes in home_demoretail; the vertex-animated ones (tentvertexanimed*,
		// treeshadow, fog) use a different layout and come back without a mesh.
		static void FindFriezeMesh(byte[] d, int from, int to, SceneFrieze frieze)
		{
			int p = Math.Max(from, 0);

			while (p + 16 <= to)
			{
				uint n = U(d, p);

				if (n >= 3 && n <= 6000 && n % 3 == 0 && (long)p + 12 + 2L * n <= to)
				{
					int countPos = p + 8 + 2 * (int)n;
					uint vc = U(d, countPos);
					long vs = (long)countPos + 4;

					// Static meshes use 24-byte vertices, vertex-animated ones (plants, tents) 64 bytes;
					// position, colour and UV sit at the same offsets in both.
					int stride = 0;
					foreach (int candidate in new[] { 24, 64 })
					{
						if (vc >= 3 && vc <= 4000 && vs + (long)candidate * vc <= to && ValidMesh(d, p + 4, (int)n, (int)vs, (int)vc, candidate))
						{
							stride = candidate;
							break;
						}
					}

					if (stride != 0)
					{
						int baseIndex = frieze.Vertices.Count;

						for (int i = 0; i < vc; i++)
						{
							int v = (int)vs + i * stride;
							frieze.Vertices.Add(new FriezeVertex
							{
								X = F(d, v), Y = F(d, v + 4), Z = F(d, v + 8),
								Argb = U(d, v + 12), U = F(d, v + 16), V = F(d, v + 20)
							});
						}

						for (int i = 0; i < n; i++)
							frieze.Indices.Add(baseIndex + BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p + 4 + 2 * i, 2)));

						p = (int)vs + stride * (int)vc;
						continue;
					}
				}

				p++;
			}
		}

		static bool ValidMesh(byte[] d, int indexStart, int indexCount, int vertexStart, int vertexCount, int stride)
		{
			bool[] used = new bool[vertexCount];
			int distinct = 0;

			for (int i = 0; i < indexCount; i++)
			{
				int index = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(indexStart + 2 * i, 2));
				if (index >= vertexCount) return false;
				if (!used[index]) { used[index] = true; distinct++; }
			}

			if (distinct != vertexCount) return false;

			for (int i = 0; i < vertexCount; i++)
			{
				int v = vertexStart + i * stride;
				float x = F(d, v), y = F(d, v + 4), z = F(d, v + 8), u = F(d, v + 16), w = F(d, v + 20);

				if (!(Math.Abs(x) < 5000) || !(Math.Abs(y) < 5000) || !(Math.Abs(z) < 500) ||
					!(Math.Abs(u) < 2000) || !(Math.Abs(w) < 2000))
					return false;
			}

			return true;
		}

		static bool NameChars(byte[] d, int p, int n)
		{
			for (int i = 0; i < n; i++)
			{
				byte c = d[p + i];
				bool ok = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
						  c == '_' || c == '@' || c == '-' || c == '.';
				if (!ok) return false;
			}
			return true;
		}

		static bool Ascii(byte[] d, int p, int n)
		{
			for (int i = 0; i < n; i++) if (d[p + i] < 32 || d[p + i] > 126) return false;
			return true;
		}

		// ---------------------------------------------------------------- sub-scene hierarchy

		// Actors are stored depth first: a sub-scene actor is followed by the actors of its embedded
		// scene, and the u32 right before the first of them is that scene's actor count (the scene
		// root has the same count before its first actor). Whether a sub-scene actor has children at
		// all is not marked, so every possibility is tried and the one that consumes exactly all
		// actors wins. On the sample scenes (448, 1224 and 54 actors) this rebuilds the tree
		// exactly. Friezes sit between a sub-scene actor and its first child, so a frieze belongs to
		// the last actor that starts before it.
		static void BuildHierarchy(byte[] d, SceneData scene)
		{
			var acts = scene.Actors;
			int n = acts.Count;
			scene.HierarchyOk = false;

			if (n == 0) { ApplyWorld(scene, false); return; }

			var oneMemo = new Dictionary<int, HashSet<int>>();
			var seqMemo = new Dictionary<long, HashSet<int>>();

			int CountBefore(int j) => acts[j].Offset >= 4 ? (int)U(d, acts[j].Offset - 4) : -1;

			HashSet<int> One(int j)
			{
				if (oneMemo.TryGetValue(j, out var cached)) return cached;
				var ends = new HashSet<int> { j + 1 };
				if (acts[j].IsSubScene && j + 1 < n)
				{
					int count = CountBefore(j + 1);
					if (count >= 1 && count <= n - j - 1)
						ends.UnionWith(Seq(j + 1, count));
				}
				oneMemo[j] = ends;
				return ends;
			}

			HashSet<int> Seq(int start, int count)
			{
				long key = ((long)start << 32) | (uint)count;
				if (seqMemo.TryGetValue(key, out var cached)) return cached;
				var current = new HashSet<int> { start };
				for (int k = 0; k < count && current.Count > 0; k++)
				{
					var next = new HashSet<int>();
					foreach (int p in current)
						if (p < n) next.UnionWith(One(p));
					current = next;
				}
				seqMemo[key] = current;
				return current;
			}

			int rootCount = CountBefore(0);
			if (rootCount < 1 || !Seq(0, rootCount).Contains(n)) { ApplyWorld(scene, false); return; }

			// Walk the winning path back and record each actor's parent.
			void Trace(int start, int count, int end, int parent)
			{
				var layers = new List<Dictionary<int, int>>();
				layers.Add(new Dictionary<int, int> { [start] = -1 });

				for (int k = 0; k < count; k++)
				{
					var next = new Dictionary<int, int>();
					foreach (int p in layers[layers.Count - 1].Keys)
					{
						if (p >= n) continue;
						foreach (int e in One(p))
							if (!next.ContainsKey(e)) next[e] = p;
					}
					layers.Add(next);
				}

				var spans = new List<(int Src, int Dst)>();
				int cursor = end;
				for (int k = count; k > 0; k--)
				{
					int src = layers[k][cursor];
					spans.Add((src, cursor));
					cursor = src;
				}

				spans.Reverse();
				foreach (var span in spans)
				{
					acts[span.Src].Parent = parent;
					if (span.Dst > span.Src + 1)
						Trace(span.Src + 1, CountBefore(span.Src + 1), span.Dst, span.Src);
				}
			}

			Trace(0, rootCount, n, -1);
			scene.HierarchyOk = true;

			// Frieze owners: the last actor that starts before the frieze.
			int[] offsets = new int[n];
			for (int i = 0; i < n; i++) offsets[i] = acts[i].Offset;

			foreach (var f in scene.Friezes)
			{
				int pos = f.HasHeader ? f.HeaderOffset : f.Offset;
				int index = Array.BinarySearch(offsets, pos);
				f.Parent = (index >= 0 ? index : ~index) - 1;   // -1 when it comes before every actor
			}

			ApplyWorld(scene, true);
		}

		struct Xf
		{
			public float X, Y, Z, Sx, Sy, A;
			public bool F;
		}

		// A child's local transform expressed in its parent's frame.
		static Xf Compose(Xf p, Xf c)
		{
			float lx = c.X * p.Sx * (p.F ? -1f : 1f);
			float ly = c.Y * p.Sy;
			float cos = MathF.Cos(p.A), sin = MathF.Sin(p.A);
			return new Xf
			{
				X = p.X + lx * cos - ly * sin,
				Y = p.Y + lx * sin + ly * cos,
				Z = p.Z + c.Z,
				Sx = p.Sx * c.Sx,
				Sy = p.Sy * c.Sy,
				A = p.A + (p.F ? -c.A : c.A),
				F = p.F ^ c.F
			};
		}

		// Fills the World* fields. With nested == false every item keeps its local transform.
		static void ApplyWorld(SceneData scene, bool nested)
		{
			var world = new Xf[scene.Actors.Count];

			for (int i = 0; i < scene.Actors.Count; i++)
			{
				var a = scene.Actors[i];
				var local = new Xf { X = a.X, Y = a.Y, Z = a.Z, Sx = a.ScaleX, Sy = a.ScaleY, A = a.Angle, F = a.Flipped };
				// Parents always come before their children in file order.
				var xf = nested && a.Parent >= 0 ? Compose(world[a.Parent], local) : local;
				world[i] = xf;
				a.WorldX = xf.X; a.WorldY = xf.Y; a.WorldZ = xf.Z;
				a.WorldScaleX = xf.Sx; a.WorldScaleY = xf.Sy; a.WorldAngle = xf.A; a.WorldFlipped = xf.F;
			}

			foreach (var f in scene.Friezes)
			{
				var local = new Xf { X = f.X, Y = f.Y, Z = f.Z, Sx = f.ScaleX, Sy = f.ScaleY, A = f.Angle, F = f.Flipped };
				var xf = nested && f.Parent >= 0 ? Compose(world[f.Parent], local) : local;
				f.WorldX = xf.X; f.WorldY = xf.Y; f.WorldZ = xf.Z;
				f.WorldScaleX = xf.Sx; f.WorldScaleY = xf.Sy; f.WorldAngle = xf.A; f.WorldFlipped = xf.F;
			}
		}

		// ---------------------------------------------------------------- shared helpers

		internal static string ReadPath(byte[] d, ref int p)
		{
			string folder = Str(d, ref p);
			string file = Str(d, ref p);
			p += 8; // id + padding
			return folder + file;
		}

		static string Str(byte[] d, ref int p)
		{
			uint n = U(d, p);
			if (n > 300 || p + 4 + n > d.Length) throw new FormatException();
			string s = Encoding.Latin1.GetString(d, p + 4, (int)n);
			p += 4 + (int)n;
			return s;
		}

		static bool Printable(string s) { foreach (char c in s) if (c < 32 || c > 126) return false; return true; }
		static uint U(byte[] d, int p) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4));
		static float F(byte[] d, int p) => BinaryPrimitives.ReadSingleBigEndian(d.AsSpan(p, 4));
	}
}
