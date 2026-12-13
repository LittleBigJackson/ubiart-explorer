using Godot;
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Buffers.Binary;

namespace UbiArtExplorer.Formats
{
	public static class ANMReader
	{
		// Origins / Jungle Run and Legends share the same header, BML, PAS,
		// events and AABB sections. They differ in:
		//   - ZAL keys: Legends has no trailing "Origins int" (8 bytes, not 12)
		//   - paths: Legends stores 8-bit folder + file name strings, each
		//     entry with its own ID, instead of UTF-16 strings
		//   - the tail: Legends has no texture key/value arrays and no
		//     "unknown ulong" list
		// The layout is detected by parsing: the right one consumes the file
		// exactly, the wrong one throws or leaves bytes over.
		public static AnimTrack Read(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath))
				throw new ArgumentException(
					"An ANM file path is required.",
					nameof(filePath));

			string fullPath = Path.GetFullPath(filePath);
			byte[] data = File.ReadAllBytes(fullPath);

			AnimTrack? chosen = null;
			bool chosenIsLegends = false;
			AnimTrack? leftover = null;
			bool leftoverIsLegends = false;
			Exception? originsError = null;
			Exception? legendsError = null;

			foreach (bool legends in new[] { false, true })
			{
				try
				{
					AnimTrack candidate = Parse(fullPath, data, legends);

					if (candidate.UnparsedBytes == 0)
					{
						chosen = candidate;
						chosenIsLegends = legends;
						break;
					}

					if (leftover == null)
					{
						leftover = candidate;
						leftoverIsLegends = legends;
					}
				}
				catch (Exception exception) when (
					exception is InvalidDataException ||
					exception is EndOfStreamException ||
					exception is ArgumentException ||
					exception is OverflowException)
				{
					if (legends)
						legendsError = exception;
					else
						originsError = exception;
				}
			}

			if (chosen == null && leftover != null)
			{
				chosen = leftover;
				chosenIsLegends = leftoverIsLegends;

				GD.PushWarning(
					"ANM " + Path.GetFileName(fullPath) + ": " +
					chosen.UnparsedBytes + " byte(s) were left over after " +
					"parsing. The layout may be slightly different.");
			}

			if (chosen == null)
				throw new InvalidDataException(
					"Could not read " + Path.GetFileName(fullPath) +
					" as either layout. Origins/RJR: " +
					originsError?.Message + " | Legends: " +
					legendsError?.Message,
					originsError);

			PrintDiagnostics(chosen, fullPath, chosenIsLegends);
			return chosen;
		}

		private static AnimTrack Parse(
			string fullPath, byte[] data, bool legends)
		{
			using MemoryStream stream = new MemoryStream(data);
			using BinaryReader reader = new BinaryReader(stream);

			AnimTrack track = new AnimTrack
			{
				FilePath = fullPath,
				FileLength = stream.Length
			};

			// ----------------------------------------------------
			// HEADER
			// ----------------------------------------------------

			track.Version = ReadUInt32BE(reader);
			track.Length = ReadFloatBE(reader);

			// ----------------------------------------------------
			// BML
			// ----------------------------------------------------

			uint bmlCount = ReadCount(reader, "BML");
			track.Bml.Capacity = (int)bmlCount;

			for (uint i = 0; i < bmlCount; i++)
			{
				AnimTrackBML entry = new AnimTrackBML
				{
					Frame = ReadFloatBE(reader)
				};

				uint entryCount = ReadCount(reader, "BML entries");
				entry.Entries.Capacity = (int)entryCount;

				for (uint j = 0; j < entryCount; j++)
				{
					entry.Entries.Add(
						new AnimTrackBML.Entry
						{
							TextureBankId = ReadUInt32BE(reader),
							TemplateId = ReadUInt32BE(reader)
						});
				}

				track.Bml.Add(entry);
			}

			// ----------------------------------------------------
			// PAS
			// ----------------------------------------------------

			uint pasCount = ReadCount(reader, "PAS");
			track.BonePAS.Capacity = (int)pasCount;

			for (uint i = 0; i < pasCount; i++)
			{
				track.BonePAS.Add(new AnimTrackBonePAS
				{
					Frame = ReadUInt16BE(reader),
					Angle = ReadInt16BE(reader),
					PosX = ReadInt16BE(reader),
					PosY = ReadInt16BE(reader),
					ScaleX = ReadInt16BE(reader),
					ScaleY = ReadInt16BE(reader)
				});
			}

			// ----------------------------------------------------
			// ZAL
			// ----------------------------------------------------

			uint zalCount = ReadCount(reader, "ZAL");
			track.BoneZAL.Capacity = (int)zalCount;

			for (uint i = 0; i < zalCount; i++)
			{
				track.BoneZAL.Add(new AnimTrackBoneZAL
				{
					Frame = ReadUInt16BE(reader),
					Z = ReadFloatBE(reader),
					Alpha = ReadInt16BE(reader),
					OriginsInt = legends ? 0 : ReadInt32BE(reader)
				});
			}

			// ----------------------------------------------------
			// ANIMATION MULTIPLIERS
			// ----------------------------------------------------

			track.MultiplierA = ReadFloatBE(reader);
			track.MultiplierP = ReadFloatBE(reader);
			track.MultiplierS = ReadFloatBE(reader);

			// ----------------------------------------------------
			// POLYLINES
			// ----------------------------------------------------

			uint polylineCount = ReadCount(reader, "Polylines");
			track.Polylines.Capacity = (int)polylineCount;

			for (uint i = 0; i < polylineCount; i++)
			{
				AnimTrackPolyline polyline = new AnimTrackPolyline
				{
					Frame = ReadFloatBE(reader)
				};

				uint entryCount = ReadCount(
					reader,
					"Polyline entries");

				polyline.Entries.Capacity = (int)entryCount;

				for (uint j = 0; j < entryCount; j++)
					polyline.Entries.Add(ReadUInt32BE(reader));

				track.Polylines.Add(polyline);
			}

			// ----------------------------------------------------
			// BONES LISTS
			// ----------------------------------------------------

			uint bonesListCount = ReadCount(reader, "BonesLists");
			track.BonesLists.Capacity = (int)bonesListCount;

			for (uint i = 0; i < bonesListCount; i++)
			{
				track.BonesLists.Add(new AnimTrackBonesList
				{
					StartPAS = ReadUInt16BE(reader),
					AmountPAS = ReadUInt16BE(reader),
					StartZAL = ReadUInt16BE(reader),
					AmountZAL = ReadUInt16BE(reader)
				});
			}

			// ----------------------------------------------------
			// FRAME EVENTS
			// ----------------------------------------------------

			uint frameEventCount = ReadCount(reader, "FrameEvents");
			track.FrameEvents.Capacity = (int)frameEventCount;

			for (uint i = 0; i < frameEventCount; i++)
			{
				AnimTrackFrameEvents frameEvents =
					new AnimTrackFrameEvents
					{
						Frame = ReadFloatBE(reader)
					};

				uint eventCount = ReadCount(reader, "Frame event entries");

				frameEvents.Events.Capacity = (int)eventCount;

				for (uint j = 0; j < eventCount; j++)
				{
					AnimTrackFrameEventEntry entry =
						new AnimTrackFrameEventEntry
						{
							Type = ReadUInt32BE(reader),
							Marker = ReadUInt32BE(reader),
							PosX = ReadFloatBE(reader),
							PosY = ReadFloatBE(reader),
							Name = ReadUInt32BE(reader)
						};

					switch (entry.Type)
					{
						// AnimFXEvent
						// Ubi's serializer writes a bool as a 4-byte
						// big-endian value, NOT a single byte. Reading one
						// byte shifts every following field by 3 bytes.
						case 1:
							entry.EnableFX = ReadUInt32BE(reader) != 0;
							break;

						// AnimAnimationEvent
						case 2:
							break;

						// AnimGameplayEvent
						// RJR does not serialize eventData1 here.
						case 3:
							break;

						// AnimPolylineEvent
						case 4:
							entry.Polyline = ReadUInt32BE(reader);
							break;

						// AnimPartitionEvent
						case 5:
							entry.EventData1 = ReadFloatBE(reader);
							break;

						default:
							throw new InvalidDataException(
								"Unknown ANM frame event type: " +
								entry.Type +
								" at frame " + frameEvents.Frame);
					}

					frameEvents.Events.Add(entry);
				}

				track.FrameEvents.Add(frameEvents);
			}

			// ----------------------------------------------------
			// SOUND EVENTS
			// ----------------------------------------------------

			uint soundEventCount = ReadCount(reader, "SoundEvents");
			track.SoundEvents.Capacity = (int)soundEventCount;

			for (uint i = 0; i < soundEventCount; i++)
			{
				track.SoundEvents.Add(
					new AnimTrackFrameSoundEvent
					{
						StringId = ReadUInt32BE(reader),
						Unknown0 = ReadFloatBE(reader),
						Unknown1 = ReadUInt32BE(reader)
					});
			}

			// ----------------------------------------------------
			// VECTORS
			// ----------------------------------------------------

			uint vectorCount = ReadCount(reader, "Vectors");
			track.Vectors.Capacity = (int)vectorCount;

			for (uint i = 0; i < vectorCount; i++)
			{
				track.Vectors.Add(new AnimTrackVector
				{
					X = ReadFloatBE(reader),
					Y = ReadFloatBE(reader)
				});
			}

			// ----------------------------------------------------
			// LOCAL AABB
			// ----------------------------------------------------

			track.LocalAABB = ReadAABB(reader);

			// ----------------------------------------------------
			// WORLD AABB
			// ----------------------------------------------------

			track.WorldAABB = ReadAABB(reader);

			if (legends)
				ReadLegendsTail(reader, track);
			else
				ReadOriginsTail(reader, track);

			// ----------------------------------------------------
			// DIAGNOSTICS
			// ----------------------------------------------------

			track.ParsedBytes = stream.Position;
			track.UnparsedBytes = stream.Length - stream.Position;

			return track;
		}

		// --------------------------------------------------------
		// TAILS
		// --------------------------------------------------------

		private static void ReadOriginsTail(
			BinaryReader reader, AnimTrack track)
		{
			// ----------------------------------------------------
			// ORIGINS SKELETON REFERENCE
			// ----------------------------------------------------

			track.SkeletonOriginsId = ReadUInt32BE(reader);
			track.SkeletonOriginsPath = ReadCStringUTF16BE(reader);

			// ----------------------------------------------------
			// ORIGINS TEXTURE PATH KEYS
			// ----------------------------------------------------

			uint textureKeyCount = ReadCount(
				reader,
				"Origins texture keys");

			track.TexturePathKeysOrigins.Capacity =
				(int)textureKeyCount;

			for (uint i = 0; i < textureKeyCount; i++)
			{
				track.TexturePathKeysOrigins.Add(
					ReadUInt32BE(reader));
			}

			// ----------------------------------------------------
			// ORIGINS TEXTURE PATH VALUES
			// ----------------------------------------------------

			uint textureValueCount = ReadCount(
				reader,
				"Origins texture values");

			track.TexturePathValuesOrigins.Capacity =
				(int)textureValueCount;

			for (uint i = 0; i < textureValueCount; i++)
			{
				track.TexturePathValuesOrigins.Add(
					ReadInt32BE(reader));
			}

			// ----------------------------------------------------
			// ORIGINS TEXTURE PATHS
			// ----------------------------------------------------

			uint texturePathCount = ReadCount(
				reader,
				"Origins texture paths");

			track.TexturePathsOrigins.Capacity =
				(int)texturePathCount;

			for (uint i = 0; i < texturePathCount; i++)
			{
				track.TexturePathsOrigins.Add(
					new AnimTrackTexturePath
					{
						StringId = ReadUInt32BE(reader),
						Path = ReadCStringUTF16BE(reader)
					});
			}

			// ----------------------------------------------------
			// BANK IDS
			// ----------------------------------------------------

			track.BankId0 = ReadUInt32BE(reader);
			track.BankId = ReadUInt32BE(reader);

			// ----------------------------------------------------
			// ORIGINS UNKNOWN ULONG LIST
			// ----------------------------------------------------

			uint unknownCount = ReadCount(reader, "Origins unk1");

			track.Unk1Origins.Capacity = (int)unknownCount;

			for (uint i = 0; i < unknownCount; i++)
			{
				track.Unk1Origins.Add(
					ReadUInt64BE(reader));
			}

			// ----------------------------------------------------
			// FINAL UNKNOWN FIELD
			// ----------------------------------------------------

			track.Unk2 = ReadUInt32BE(reader);
		}

		// Legends layout. The skeleton and every texture are stored as
		//   u32 key | string folder | string file name | u32 id | u32 (0)
		// with 8-bit length-prefixed strings. They are stored in the same
		// AnimTrack fields the Origins layout uses, so the preview code
		// does not need to know which layout it came from.
		private static void ReadLegendsTail(
			BinaryReader reader, AnimTrack track)
		{
			ReadLegendsPathEntry(
				reader,
				out uint skeletonKey,
				out string skeletonPath,
				out _);

			track.SkeletonOriginsId = skeletonKey;
			track.SkeletonOriginsPath = skeletonPath;

			uint texturePathCount = ReadCount(
				reader,
				"Legends texture paths");

			track.TexturePathKeysOrigins.Capacity = (int)texturePathCount;
			track.TexturePathValuesOrigins.Capacity = (int)texturePathCount;
			track.TexturePathsOrigins.Capacity = (int)texturePathCount;

			for (int i = 0; i < texturePathCount; i++)
			{
				ReadLegendsPathEntry(
					reader,
					out uint key,
					out string path,
					out uint id);

				track.TexturePathKeysOrigins.Add(key);
				track.TexturePathValuesOrigins.Add(i);

				track.TexturePathsOrigins.Add(
					new AnimTrackTexturePath
					{
						StringId = id,
						Path = path
					});
			}

			track.BankId0 = ReadUInt32BE(reader);
			track.BankId = ReadUInt32BE(reader);
			track.Unk2 = ReadUInt32BE(reader);
		}

		private static void ReadLegendsPathEntry(
			BinaryReader reader,
			out uint key,
			out string path,
			out uint id)
		{
			key = ReadUInt32BE(reader);

			string folder = ReadString8(reader);
			string fileName = ReadString8(reader);

			id = ReadUInt32BE(reader);

			// Always 0 in the files seen so far.
			ReadUInt32BE(reader);

			path = folder + fileName;
		}

		private static void PrintDiagnostics(
			AnimTrack track, string fullPath, bool legends)
		{
			GD.Print("");
			GD.Print("========== ANM PARSED ==========");
			GD.Print("File: ", Path.GetFileName(fullPath));
			GD.Print("Layout: ", legends ? "Legends" : "Origins / Jungle Run");
			GD.Print("Version: ", track.Version);
			GD.Print("Length: ", track.Length);
			GD.Print("BML tracks: ", track.Bml.Count);
			GD.Print("BML entries: ", track.TotalBmlEntries);
			GD.Print("PAS keyframes: ", track.BonePAS.Count);
			GD.Print("ZAL keyframes: ", track.BoneZAL.Count);
			GD.Print("Frame events: ", track.FrameEvents.Count);
			GD.Print("Sound events: ", track.SoundEvents.Count);
			GD.Print("Vectors: ", track.Vectors.Count);
			GD.Print("BonesLists: ", track.BonesLists.Count);
			GD.Print("Skeleton: ", track.SkeletonOriginsPath);
			GD.Print("Texture keys: ", track.TexturePathKeysOrigins.Count);
			GD.Print("Texture paths: ", track.TexturePathsOrigins.Count);
			GD.Print("BankId0: 0x", track.BankId0.ToString("X8"));
			GD.Print("BankId: 0x", track.BankId.ToString("X8"));
			GD.Print("Parsed bytes: ", track.ParsedBytes);
			GD.Print("Unparsed bytes: ", track.UnparsedBytes);
			GD.Print("================================");
		}

		// --------------------------------------------------------
		// AABB
		// --------------------------------------------------------

		private static AnimTrackAABB ReadAABB(BinaryReader reader)
		{
			return new AnimTrackAABB
			{
				MinX = ReadFloatBE(reader),
				MinY = ReadFloatBE(reader),
				MaxX = ReadFloatBE(reader),
				MaxY = ReadFloatBE(reader)
			};
		}

		// --------------------------------------------------------
		// UTF-16 BIG-ENDIAN STRING
		// --------------------------------------------------------

		private static string ReadCStringUTF16BE(BinaryReader reader)
		{
			uint characterCount = ReadCount(
				reader,
				"UTF-16 string characters");

			if (characterCount > 1000000)
				throw new InvalidDataException(
					"Unreasonable UTF-16 string length.");

			int byteCount = checked((int)characterCount * 2);

			byte[] bytes = reader.ReadBytes(byteCount);

			if (bytes.Length != byteCount)
				throw new EndOfStreamException(
					"Unexpected end of ANM file while reading UTF-16 string.");

			return Encoding.BigEndianUnicode.GetString(bytes);
		}

		// --------------------------------------------------------
		// 8-BIT LENGTH-PREFIXED STRING (Legends)
		// --------------------------------------------------------

		private static string ReadString8(BinaryReader reader)
		{
			uint length = ReadUInt32BE(reader);

			if (length > 4096)
				throw new InvalidDataException(
					"Unreasonable string length in ANM file: " + length);

			byte[] bytes = reader.ReadBytes((int)length);

			if (bytes.Length != (int)length)
				throw new EndOfStreamException(
					"Unexpected end of ANM file while reading a string.");

			return Encoding.Latin1.GetString(bytes);
		}

		// --------------------------------------------------------
		// BIG-ENDIAN READERS
		// --------------------------------------------------------

		private static uint ReadUInt32BE(BinaryReader reader)
		{
			byte[] bytes = reader.ReadBytes(4);

			if (bytes.Length != 4)
				throw new EndOfStreamException(
					"Unexpected end of ANM file while reading UInt32.");

			return BinaryPrimitives.ReadUInt32BigEndian(bytes);
		}

		private static int ReadInt32BE(BinaryReader reader)
		{
			return unchecked((int)ReadUInt32BE(reader));
		}

		private static ushort ReadUInt16BE(BinaryReader reader)
		{
			byte[] bytes = reader.ReadBytes(2);

			if (bytes.Length != 2)
				throw new EndOfStreamException(
					"Unexpected end of ANM file while reading UInt16.");

			return BinaryPrimitives.ReadUInt16BigEndian(bytes);
		}

		private static short ReadInt16BE(BinaryReader reader)
		{
			return unchecked((short)ReadUInt16BE(reader));
		}

		private static ulong ReadUInt64BE(BinaryReader reader)
		{
			byte[] bytes = reader.ReadBytes(8);

			if (bytes.Length != 8)
				throw new EndOfStreamException(
					"Unexpected end of ANM file while reading UInt64.");

			return BinaryPrimitives.ReadUInt64BigEndian(bytes);
		}

		private static float ReadFloatBE(BinaryReader reader)
		{
			uint bits = ReadUInt32BE(reader);
			return BitConverter.UInt32BitsToSingle(bits);
		}

		private static uint ReadCount(
			BinaryReader reader,
			string fieldName)
		{
			uint count = ReadUInt32BE(reader);

			if (count > 100000)
				throw new InvalidDataException(
					"Unreasonable " + fieldName +
					" count in ANM file: " + count);

			return count;
		}
	}
}
