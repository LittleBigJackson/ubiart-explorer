using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Godot;

// Rayman Legends support.
//
// Legends (PC, big-endian like Origins) uses the same overall data model as
// Origins, but the PBK / SKL / ANM binary layouts differ (layouts taken from
// the Ubi-Canvas source, Assets/Scripts/UbiArt/DataTypes/PureBinary/Animation):
//
//   PBK  version 0x10   AnimTemplate has no SizeMultiplier, AnimBoneDyn has no boneLength.
//   SKL  version 0x0F   adds subskeleton tags/indices/configs, AnimBoneDyn has no boneLength.
//   ANM  version 0x22   ZAL has no "originsInt", skeleton and texture paths are
//                       (StringID, Path) pairs instead of UTF-16 strings.
//
// Instead of duplicating every reader, each Legends file is rewritten into the
// Origins layout in a temp file and handed to the existing PbkReader /
// SklParser / ANMReader. Legends bones have no length, so boneLength is written
// as 0 and SizeMultiplier as 1; Main.cs switches its bone maths to the Legends
// rules when a conversion happened (see PrepareForRead's "converted" result).
//
// Detection is strict: the whole file must parse as Legends and end exactly at
// the end of the file. Anything else is returned untouched (Origins/Jungle Run).
namespace UbiArtExplorer.Formats
{
	public static class LegendsConverter
	{
		public enum FileKind
		{
			Pbk,
			Skl,
			Anm
		}

		private const int MaxCount = 4_000_000;

		// ------------------------------------------------------------------
		// Public entry point
		// ------------------------------------------------------------------

		// Returns the path to read. For a Legends file that is a converted temp
		// copy (converted = true); for everything else it is the input path.
		public static string PrepareForRead(
			string path,
			FileKind kind,
			out bool converted)
		{
			converted = false;
			_lastFailure = "";

			try
			{
				byte[] data = File.ReadAllBytes(path);

				if (data.Length < 8)
					return path;

				uint version = BinaryPrimitives.ReadUInt32BigEndian(data);

				byte[]? output = kind switch
				{
					FileKind.Pbk => version == 0x0D ? null : TryConvert(() => ConvertPbk(data)),
					FileKind.Skl => TryConvert(() => ConvertSkl(data)),
					FileKind.Anm => version <= 26 ? null : TryConvertAnm(data),
					_ => null
				};

				if (output == null)
				{
					bool looksLegends = kind switch
					{
						FileKind.Anm => version > 26,
						FileKind.Pbk => version != 0x0D && version <= 0x20,
						_ => version >= 0x0E && version <= 0x20
					};

					if (looksLegends)
						GD.PushWarning(
							"Legends " + kind + " conversion failed for " +
							Path.GetFileName(path) + " (version " + version + "): " +
							_lastFailure);

					return path;
				}

				FileInfo info = new FileInfo(path);

				string key = Convert.ToHexString(
					SHA1.HashData(Encoding.UTF8.GetBytes(
						Path.GetFullPath(path) + "|" +
						info.LastWriteTimeUtc.Ticks + "|" +
						info.Length)))[..12];

				string directory = Path.Combine(
					Path.GetTempPath(), "UbiArtExplorer", "legends", key);

				Directory.CreateDirectory(directory);

				string outputPath = Path.Combine(directory, Path.GetFileName(path));
				File.WriteAllBytes(outputPath, output);

				converted = true;
				return outputPath;
			}
			catch (Exception exception)
			{
				GD.PushWarning(
					"Legends check failed for " + path + ": " + exception.Message);
				return path;
			}
		}

		// ------------------------------------------------------------------
		// Cooked textures: "TEX" header (version, "TEX\0", raw data offset, ...)
		// followed by a regular DDS file on PC.
		// ------------------------------------------------------------------

		public static bool IsCookedTexture(string fileName)
		{
			return fileName.EndsWith(".tga.ckd", StringComparison.OrdinalIgnoreCase) ||
				fileName.EndsWith(".dds.ckd", StringComparison.OrdinalIgnoreCase) ||
				fileName.EndsWith(".png.ckd", StringComparison.OrdinalIgnoreCase);
		}

		// Returns a loadable .dds copy for a cooked texture, or the input path
		// when it is not one (or the payload is not a DDS).
		public static string ResolveCookedTexture(string path)
		{
			if (!IsCookedTexture(Path.GetFileName(path)))
				return path;

			try
			{
				byte[] data = File.ReadAllBytes(path);

				if (data.Length < 16)
					return path;

				// Legends: u32 version, "TEX\0", u32 payload offset. Rayman Origins / Jungle Run: the .ckd is
				// the bare DDS (or PNG) file with no header at all, so the payload starts at 0.
				bool hasTexHeader = data[4] == 'T' && data[5] == 'E' && data[6] == 'X';
				uint start = hasTexHeader ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4)) : 0;

				if (start + 4 > data.Length)
					return path;

				bool isDds = data[start] == 'D' && data[start + 1] == 'D' && data[start + 2] == 'S' && data[start + 3] == ' ';
				bool isPng = data[start] == 0x89 && data[start + 1] == 'P' && data[start + 2] == 'N' && data[start + 3] == 'G';

				if (!isDds && !isPng)
				{
					if (hasTexHeader)
						GD.PushWarning("Cooked texture payload is neither DDS nor PNG: " + path);
					return path;
				}

				string name = Path.GetFileName(path);
				name = name[..name.IndexOf('.')]; // rayman_a1.tga.ckd -> rayman_a1

				FileInfo info = new FileInfo(path);
				string key = Convert.ToHexString(
					SHA1.HashData(Encoding.UTF8.GetBytes(
						Path.GetFullPath(path) + "|" + info.LastWriteTimeUtc.Ticks)))[..12];

				string directory = Path.Combine(
					Path.GetTempPath(), "UbiArtExplorer", "textures", key);

				Directory.CreateDirectory(directory);

				string output = Path.Combine(directory, name + (isDds ? ".dds" : ".png"));

				if (!File.Exists(output))
				{
					byte[] payload = new byte[data.Length - start];
					Buffer.BlockCopy(data, (int)start, payload, 0, payload.Length);
					File.WriteAllBytes(output, payload);
				}

				return output;
			}
			catch (Exception exception)
			{
				GD.PushWarning("Could not read cooked texture " + path + ": " + exception.Message);
				return path;
			}
		}

		// Why the last conversion attempt was rejected (for diagnostics).
		private static string _lastFailure = "";

		private static byte[]? TryConvert(Func<byte[]> convert)
		{
			try
			{
				return convert();
			}
			catch (Exception exception)
			{
				_lastFailure += (_lastFailure.Length > 0 ? " | " : "") + exception.Message;
				return null; // Not a Legends file.
			}
		}

		// The frame-event bool is 4 bytes in the Ubi-Canvas serializer, but
		// Jungle Run files stored it as 1 byte; accept either.
		private static byte[]? TryConvertAnm(byte[] data)
		{
			// Frame-event payload sizes differ between files: try every
			// combination and keep the first one that consumes the file
			// exactly (ExpectEnd makes a wrong guess fail).
			//   boolWidth: FX event bool (4 in Legends, 1 in some Jungle Run)
			//   type2 / type3: extra bytes after an animation / gameplay event
			int[] boolWidths = { 4, 1 };
			int[] extras = { 0, 4 };

			string failures = "";

			foreach (int boolWidth in boolWidths)
			foreach (int type2 in extras)
			foreach (int type3 in extras)
			{
				_lastFailure = "";

				byte[]? result = TryConvert(
					() => ConvertAnm(data, boolWidth, type2, type3));

				if (result != null)
				{
					if (type2 != 0 || type3 != 0 || boolWidth != 4)
						GD.Print(
							"[legends] ANM event layout: bool=" + boolWidth +
							" type2 extra=" + type2 + " type3 extra=" + type3);

					_lastFailure = "";
					return result;
				}

				failures += (failures.Length > 0 ? " || " : "") +
					"[bool " + boolWidth + ", t2 " + type2 + ", t3 " + type3 +
					"] " + _lastFailure;
			}

			_lastFailure = failures;
			return null;
		}

		// ------------------------------------------------------------------
		// PBK
		// ------------------------------------------------------------------

		private static byte[] ConvertPbk(byte[] data)
		{
			Reader r = new(data);
			Writer w = new();

			uint version = r.U32();

			if (version < 0x0E)
				throw new FormatException("Not a Legends PBK.");

			w.U32(0x0D); // Origins PBK version.
			w.U32(r.U32()); // bank id
			w.F32(r.F32()); // unknown float

			CopyKeyArray(r, w); // template keys

			uint templateCount = r.Count();
			w.U32(templateCount);

			for (uint t = 0; t < templateCount; t++)
			{
				CopyKeyArray(r, w); // bone keys

				w.F32(1.0f); // SizeMultiplier (Origins only)

				CopyBones(r, w);
				ConvertBonesDyn(r, w);

				uint pointCount = r.Count();
				w.U32(pointCount);

				for (uint p = 0; p < pointCount; p++)
					w.Bytes(r.Bytes(11 * 4));

				uint patchCount = r.Count();
				w.U32(patchCount);

				for (uint p = 0; p < patchCount; p++)
				{
					w.U32(r.U32()); // bank id
					w.U32(r.U32()); // template index

					byte points = r.U8();
					w.U8(points);
					w.Bytes(r.Bytes(points * 4));
				}
			}

			r.ExpectEnd();
			return w.ToArray();
		}

		// ------------------------------------------------------------------
		// SKL
		// ------------------------------------------------------------------

		private static byte[] ConvertSkl(byte[] data)
		{
			Reader r = new(data);
			Writer w = new();

			uint version = r.U32();

			if (version < 0x0E || version > 0x20)
				throw new FormatException("Not a Legends SKL.");

			w.U32(version);

			CopyU32List(r, w); // bone tags
			CopyU32List(r, w); // bone indices
			CopyU32List(r, w); // bone tags 2
			CopyU32List(r, w); // bone indices 2

			SkipU32List(r); // subskeleton tags (Legends only)
			SkipU32List(r); // subskeleton indices (Legends only)

			uint boneCount = CopyBones(r, w);
			uint dynCount = ConvertBonesDyn(r, w);

			if (dynCount != boneCount)
				throw new FormatException("Bone / dyn bone count mismatch.");

			// Subskeleton configs (Legends only): count x (count + bytes).
			uint configCount = r.Count();

			for (uint i = 0; i < configCount; i++)
			{
				uint length = r.Count();
				r.Bytes((int)length);
			}

			// bankId0, bankId and the optional polyline bank: copied as-is.
			w.Bytes(r.Rest());

			return w.ToArray();
		}

		// ------------------------------------------------------------------
		// ANM
		// ------------------------------------------------------------------

		private static byte[] ConvertAnm(
			byte[] data, int boolWidth, int type2Extra, int type3Extra)
		{
			Reader r = new(data);
			Writer w = new();

			w.U32(r.U32()); // version (kept, so logs show it is a Legends file)
			w.F32(r.F32()); // length

			r.Section = "BML";
			// BML
			uint bmlCount = r.Count();
			w.U32(bmlCount);

			for (uint i = 0; i < bmlCount; i++)
			{
				w.F32(r.F32());
				uint entries = r.Count();
				w.U32(entries);
				w.Bytes(r.Bytes((int)entries * 8));
			}

			r.Section = "PAS";
			// PAS (frame, angle, posX, posY, scaleX, scaleY as int16)
			uint pasCount = r.Count();
			w.U32(pasCount);
			w.Bytes(r.Bytes((int)pasCount * 12));

			r.Section = "ZAL";
			// ZAL: Legends has no "originsInt"; add it for the Origins reader.
			uint zalCount = r.Count();
			w.U32(zalCount);

			for (uint i = 0; i < zalCount; i++)
			{
				w.Bytes(r.Bytes(8)); // frame u16, z f32, alpha i16
				w.U32(0);            // originsInt
			}

			r.Section = "multipliers";
			// Multipliers: angle, position, scale.
			w.Bytes(r.Bytes(12));

			r.Section = "polylines";
			// Polylines
			uint polylineCount = r.Count();
			w.U32(polylineCount);

			for (uint i = 0; i < polylineCount; i++)
			{
				w.F32(r.F32());
				uint entries = r.Count();
				w.U32(entries);
				w.Bytes(r.Bytes((int)entries * 4));
			}

			r.Section = "bone lists";
			// Bone lists (StartPAS, AmountPAS, StartZAL, AmountZAL)
			uint listCount = r.Count();
			w.U32(listCount);
			w.Bytes(r.Bytes((int)listCount * 8));

			r.Section = "frame events (bool width " + boolWidth + ")";
			// Frame events
			uint eventFrames = r.Count();
			w.U32(eventFrames);

			for (uint i = 0; i < eventFrames; i++)
			{
				w.F32(r.F32());
				uint events = r.Count();
				w.U32(events);

				for (uint e = 0; e < events; e++)
				{
					uint type = r.U32();
					w.U32(type);
					w.U32(r.U32());       // marker
					w.Bytes(r.Bytes(8));  // local position
					w.U32(r.U32());       // name

					switch (type)
					{
						case 2: // animation event
							r.Bytes(type2Extra); // not stored in the Origins layout
							break;
						case 3: // gameplay event
							r.Bytes(type3Extra); // not stored in the Origins layout
							break;
						case 1: // enable FX
							// ANMReader reads this bool as 4 bytes (Ubi serializer).
							uint value = boolWidth == 4 ? r.U32() : r.U8();
							w.U32(value != 0 ? 1u : 0u);
							break;
						case 4: // polyline
							w.U32(r.U32());
							break;
						case 5: // float
							w.F32(r.F32());
							break;
						default:
							throw new FormatException(
								"Unknown frame event type " + type +
								" at offset " + r.Position);
					}
				}
			}

			r.Section = "sound events";
			// Sound events: frame, count, entries
			uint soundCount = r.Count();
			w.U32(soundCount);

			for (uint i = 0; i < soundCount; i++)
			{
				w.U32(r.U32());
				w.F32(r.F32());
				w.U32(r.U32());
			}

			r.Section = "vectors";
			// Vectors
			uint vectorCount = r.Count();
			w.U32(vectorCount);
			w.Bytes(r.Bytes((int)vectorCount * 8));

			r.Section = "AABBs";
			// Two AABBs
			w.Bytes(r.Bytes(32));

			r.Section = "skeleton path";
			// Skeleton: (StringID, Path)
			uint skeletonId = r.U32();
			string skeletonPath = ReadPath(r);

			w.U32(skeletonId);
			w.Utf16(skeletonPath);

			r.Section = "texture paths";
			// Texture paths: count x (StringID, Path). Origins stores these as
			// a key list, a value list and a path list.
			uint textureCount = r.Count();
			uint[] textureIds = new uint[textureCount];
			string[] texturePaths = new string[textureCount];

			for (uint i = 0; i < textureCount; i++)
			{
				textureIds[i] = r.U32();
				texturePaths[i] = ReadPath(r);
			}

			w.U32(textureCount);
			for (uint i = 0; i < textureCount; i++)
				w.U32(textureIds[i]);

			w.U32(textureCount);
			for (uint i = 0; i < textureCount; i++)
				w.U32(i);

			w.U32(textureCount);
			for (uint i = 0; i < textureCount; i++)
			{
				w.U32(textureIds[i]);
				w.Utf16(texturePaths[i]);
			}

			w.U32(r.U32()); // bankId0
			w.U32(r.U32()); // bankId

			w.U32(0);       // unk list (Origins only): empty
			w.U32(r.U32()); // unk2

			r.ExpectEnd();
			return w.ToArray();
		}

		// Path (cooked): folder string, file name string, string id, flags.
		private static string ReadPath(Reader r)
		{
			string folder = r.String8();
			string file = r.String8();
			r.U32(); // string id
			r.U32(); // flags

			string full = folder + file;

			if (full.EndsWith(".ckd", StringComparison.OrdinalIgnoreCase))
				full = full[..^4];

			return full;
		}

		// ------------------------------------------------------------------
		// Shared structures
		// ------------------------------------------------------------------

		// KeyArray: keys (count + u32) then values (count + i32).
		private static void CopyKeyArray(Reader r, Writer w)
		{
			CopyU32List(r, w);
			CopyU32List(r, w);
		}

		private static void CopyU32List(Reader r, Writer w)
		{
			uint count = r.Count();
			w.U32(count);
			w.Bytes(r.Bytes((int)count * 4));
		}

		private static void SkipU32List(Reader r)
		{
			uint count = r.Count();
			r.Bytes((int)count * 4);
		}

		// AnimBone: key, tag, flags(1), point links (count + u32), parent key.
		private static uint CopyBones(Reader r, Writer w)
		{
			uint count = r.Count();
			w.U32(count);

			for (uint i = 0; i < count; i++)
			{
				w.U32(r.U32()); // key
				w.U32(r.U32()); // tag
				w.U8(r.U8());   // flags

				uint links = r.Count();
				w.U32(links);
				w.Bytes(r.Bytes((int)links * 4));

				w.U32(r.U32()); // parent key
			}

			return count;
		}

		// AnimBoneDyn, Legends: globalPos(2f) globalAngle(f) pos(2f) angle(f)
		// z(f) scale(2f) alpha(f) = 10 floats. Origins adds boneLength after
		// globalAngle; Legends bones have none, so write 0.
		private static uint ConvertBonesDyn(Reader r, Writer w)
		{
			uint count = r.Count();
			w.U32(count);

			for (uint i = 0; i < count; i++)
			{
				w.Bytes(r.Bytes(12)); // globalPosition + globalAngle
				w.F32(0.0f);          // boneLength
				w.Bytes(r.Bytes(28)); // position, angle, z, scale, alpha
			}

			return count;
		}

		// ------------------------------------------------------------------
		// Big-endian helpers
		// ------------------------------------------------------------------

		private sealed class Reader
		{
			private readonly byte[] _data;
			private int _position;

			public Reader(byte[] data)
			{
				_data = data;
			}

			private void Need(long count)
			{
				if (count < 0 || _position + count > _data.Length)
					throw new FormatException(
						"Unexpected end of data in " + Section + " at offset " + _position);
			}

			public string Section = "header";
			public int Position => _position;

			public byte U8()
			{
				Need(1);
				return _data[_position++];
			}

			public uint U32()
			{
				Need(4);
				uint value = BinaryPrimitives.ReadUInt32BigEndian(
					_data.AsSpan(_position, 4));
				_position += 4;
				return value;
			}

			public float F32()
			{
				return BitConverter.Int32BitsToSingle((int)U32());
			}

			// A list / array length, sanity-checked so a wrong layout fails fast.
			public uint Count()
			{
				uint count = U32();

				if (count > MaxCount || count > _data.Length)
					throw new FormatException(
						"Implausible count " + count + " in " + Section +
						" at offset " + (_position - 4));

				return count;
			}

			public byte[] Bytes(int count)
			{
				Need(count);
				byte[] result = new byte[count];
				Buffer.BlockCopy(_data, _position, result, 0, count);
				_position += count;
				return result;
			}

			public byte[] Rest()
			{
				return Bytes(_data.Length - _position);
			}

			// 32-bit length followed by 8-bit characters.
			public string String8()
			{
				uint length = Count();
				byte[] bytes = Bytes((int)length);

				foreach (byte b in bytes)
				{
					if (b < 0x20 || b > 0x7E)
						throw new FormatException(
							"Not a path string in " + Section + " at offset " + _position);
				}

				return Encoding.ASCII.GetString(bytes);
			}

			public void ExpectEnd()
			{
				if (_position != _data.Length)
					throw new FormatException(
						"Extra data after " + Section + ": " +
						(_data.Length - _position) + " bytes at offset " + _position);
			}
		}

		private sealed class Writer
		{
			private readonly MemoryStream _stream = new();

			public void U8(byte value) => _stream.WriteByte(value);

			public void U32(uint value)
			{
				Span<byte> buffer = stackalloc byte[4];
				BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
				_stream.Write(buffer);
			}

			public void F32(float value) => U32((uint)BitConverter.SingleToInt32Bits(value));

			public void Bytes(byte[] value) => _stream.Write(value, 0, value.Length);

			// Origins CString: 32-bit character count, then UTF-16BE.
			public void Utf16(string value)
			{
				U32((uint)value.Length);
				Bytes(Encoding.BigEndianUnicode.GetBytes(value));
			}

			public byte[] ToArray() => _stream.ToArray();
		}
	}
}
