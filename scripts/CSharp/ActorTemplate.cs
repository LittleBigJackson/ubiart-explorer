using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace UbiArtExplorer.Scenes
{
	/// <summary>One texture bank of an actor template: the id the animations use, the PBK and its texture pages.</summary>
	public sealed class ActorBankInfo
	{
		public uint Id;
		public string Pbk = "";
		public List<string> Textures = new();   // textureSet in order: diffuse first, then backlight...
		public string Shader = "";
	}

	/// <summary>The animation-related part of an actor template (.tpl.ckd), Rayman Legends layout.</summary>
	public sealed class ActorTemplateInfo
	{
		public string Skeleton = "";
		public List<ActorBankInfo> Banks = new();
		public List<(uint Hash, string Path)> Animations = new();   // one per animation, in file order
		public uint DefaultAnimation;
		public uint SubSkeleton;
		public bool Flip;
		public float ScaleX = 1f, ScaleY = 1f;

		public string? DefaultAnimationPath
		{
			get
			{
				foreach (var a in Animations) if (a.Hash == DefaultAnimation) return a.Path;
				return null;
			}
		}
	}

	/// <summary>
	/// Reads skeleton, texture banks (with the ids animations refer to), animation list, default animation,
	/// flip and scale from a Legends actor template. The layout (verified on rayman.tpl and
	/// bubbledreamer.tpl) follows AnimLightComponent_Template / SubAnimSet_Template in ubi-canvas:
	///   Path skeleton, u32 bankCount,
	///   bankCount * { u32 tag, u32 id, Path pbk, u32 tag, 7 * Path textureSet, Path shader },
	///   u32 animCount, animCount * { u32 tag, u32 nameHash, Path anm, u32 size, size bytes (AABB) },
	///   4 * u32 (needPack, packed, fromHD, ignoreTexturesLoading),
	///   u32 defaultAnimation, u32 subSkeleton, 4 * f32 defaultColor, u32 flip, 8 * u32 (z offsets, flags), 2 * f32 scale.
	/// There is no framing around the component list, so the skeleton Path is found by scanning and
	/// everything after it must parse cleanly, otherwise null is returned.
	/// </summary>
	public static class ActorTemplateReader
	{
		public static ActorTemplateInfo? Read(byte[] d)
		{
			for (int o = 0; o + 16 <= d.Length; o++)
			{
				// Cheap pre-check (no exceptions on the hot path): folder length, then a trailing '/'.
				uint n = U(d, o);
				if (n < 1 || n > 200 || o + 8 + n > d.Length || d[o + 4 + n - 1] != (byte)'/') continue;

				int p = o;
				string skeleton = TryPath(d, ref p);
				if (skeleton == null || !skeleton.EndsWith(".skl", StringComparison.OrdinalIgnoreCase)) continue;

				try
				{
					var info = ReadAfterSkeleton(d, p);
					if (info != null)
					{
						info.Skeleton = skeleton;
						return info;
					}
				}
				catch (Exception) { /* not the real skeleton entry, keep scanning */ }
			}

			return null;
		}

		static ActorTemplateInfo? ReadAfterSkeleton(byte[] d, int p)
		{
			var info = new ActorTemplateInfo();

			uint banks = U(d, ref p);
			if (banks > 64) return null;

			for (uint i = 0; i < banks; i++)
			{
				var bank = new ActorBankInfo();
				p += 4;                                  // tag
				bank.Id = U(d, ref p);
				bank.Pbk = Path(d, ref p);
				p += 4;                                  // tag
				for (int t = 0; t < 7; t++)
				{
					string texture = Path(d, ref p);
					if (texture.Length > 0) bank.Textures.Add(texture);
				}
				bank.Shader = Path(d, ref p);
				info.Banks.Add(bank);
			}

			uint animations = U(d, ref p);
			if (animations > 2000) return null;

			for (uint i = 0; i < animations; i++)
			{
				p += 4;                                  // tag
				uint hash = U(d, ref p);
				string anm = Path(d, ref p);
				uint size = U(d, ref p);
				if (size > 256) return null;
				p += (int)size;
				info.Animations.Add((hash, anm));
			}

			p += 16;                                     // needPack, packed, fromHD, ignoreTexturesLoading
			info.DefaultAnimation = U(d, p);
			info.SubSkeleton = U(d, p + 4);
			info.Flip = U(d, p + 24) == 1;                // anything but 0 / 1 means the layout did not match
			float sx = F(d, p + 60), sy = F(d, p + 64);

			// A real template scale is a small positive number; flips are a separate field. Anything else (negative,
			// near zero, huge) means this template's layout differs, and would flip or squash the actor.
			if (float.IsFinite(sx) && float.IsFinite(sy) && sx >= 0.05f && sy >= 0.05f && sx <= 50f && sy <= 50f)
			{
				info.ScaleX = sx;
				info.ScaleY = sy;
			}

			return info;
		}

		// ---- helpers

		static string? TryPath(byte[] d, ref int p)
		{
			try
			{
				int q = p;
				string s = Path(d, ref q);
				p = q;
				return s;
			}
			catch (Exception) { return null; }
		}

		// Path = u32 len + folder, u32 len + file, u32 id, u32 flags. Empty paths are 0, 0, 0xFFFFFFFF, 0.
		static string Path(byte[] d, ref int p)
		{
			string folder = Str(d, ref p);
			string file = Str(d, ref p);
			if (p + 8 > d.Length) throw new FormatException();
			p += 8;
			return folder + file;
		}

		static string Str(byte[] d, ref int p)
		{
			if (p + 4 > d.Length) throw new FormatException();
			uint n = U(d, p);
			if (n > 300 || p + 4 + n > d.Length) throw new FormatException();
			for (int i = 0; i < n; i++)
			{
				byte c = d[p + 4 + i];
				if (c < 32 || c > 126) throw new FormatException();
			}
			string s = Encoding.ASCII.GetString(d, p + 4, (int)n);
			p += 4 + (int)n;
			return s;
		}

		static uint U(byte[] d, ref int p) { uint v = U(d, p); p += 4; return v; }
		static uint U(byte[] d, int p) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4));
		static float F(byte[] d, int p) => BinaryPrimitives.ReadSingleBigEndian(d.AsSpan(p, 4));
	}
}
