using Godot;
using System;
using System.Buffers.Binary;
using System.IO;

namespace UbiArtExplorer.Formats
{
	// Cooked UbiArt textures (*.tga.ckd, *.png.ckd, *.dds.ckd) as used by
	// Rayman Legends on PC: a small big-endian "TEX" header followed by a
	// regular DDS file.
	//
	//   0x00  u32 BE  version (0x0D in Legends)
	//   0x04  "TEX\0"
	//   0x08  u32 BE  size of this header (0x34); the DDS starts right after
	//   ...   width/height/flags and a few unknown fields
	//
	// The DDS payload is decoded here (instead of through Godot's importer)
	// so it works the same on every Godot 4.x version.
	public static class UbiTexture
	{
		private const uint TexMagic = 0x54455800;  // "TEX\0" (read big-endian)
		private const uint DdsMagic = 0x20534444;  // "DDS " (read little-endian)

		private const uint PfAlphaPixels = 0x1;
		private const uint PfFourCC = 0x4;
		private const uint PfRgb = 0x40;

		private const uint FourCcDxt1 = 0x31545844;
		private const uint FourCcDxt3 = 0x33545844;
		private const uint FourCcDxt5 = 0x35545844;

		public static bool IsCookedTexturePath(string path)
		{
			string name = Path.GetFileName(path);

			return name.EndsWith(".tga.ckd", StringComparison.OrdinalIgnoreCase) ||
				name.EndsWith(".png.ckd", StringComparison.OrdinalIgnoreCase) ||
				name.EndsWith(".dds.ckd", StringComparison.OrdinalIgnoreCase);
		}

		public static Image Decode(byte[] data)
		{
			int start = 0;

			if (data.Length >= 12 &&
				BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4)) == TexMagic)
			{
				uint headerSize =
					BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4));

				if (headerSize < 12 || headerSize > data.Length - 128)
					throw new InvalidDataException(
						"Invalid UbiArt TEX header size: " + headerSize);

				start = (int)headerSize;
			}

			if (data.Length - start < 128 ||
				BinaryPrimitives.ReadUInt32LittleEndian(
					data.AsSpan(start, 4)) != DdsMagic)
			{
				throw new InvalidDataException(
					"No DDS payload found in the cooked texture.");
			}

			ReadOnlySpan<byte> dds = data.AsSpan(start);

			int height = (int)BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(12, 4));
			int width = (int)BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(16, 4));

			uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(80, 4));
			uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(84, 4));
			uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(88, 4));
			uint rMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(92, 4));
			uint gMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(96, 4));
			uint bMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(100, 4));
			uint aMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(104, 4));

			if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
				throw new InvalidDataException(
					"Unreasonable texture size: " + width + " x " + height);

			int pixelData = start + 128;
			byte[] rgba = new byte[width * height * 4];

			if ((pfFlags & PfFourCC) != 0)
			{
				int format = fourCc switch
				{
					FourCcDxt1 => 1,
					FourCcDxt3 => 3,
					FourCcDxt5 => 5,
					_ => throw new NotSupportedException(
						"Unsupported DDS compression: 0x" + fourCc.ToString("X8"))
				};

				DecodeDxt(data, pixelData, width, height, format, rgba);
			}
			else if ((pfFlags & PfRgb) != 0)
			{
				DecodeUncompressed(
					data, pixelData, width, height, (int)bitCount,
					rMask, gMask, bMask,
					(pfFlags & PfAlphaPixels) != 0 ? aMask : 0u,
					rgba);
			}
			else
			{
				throw new NotSupportedException(
					"Unsupported DDS pixel format flags: 0x" + pfFlags.ToString("X"));
			}

			return Image.CreateFromData(
				width, height, false, Image.Format.Rgba8, rgba);
		}

		// ---- S3TC / DXT ----------------------------------------------------

		private static void Expand565(ushort value, byte[] colors, int offset)
		{
			int r = (value >> 11) & 31;
			int g = (value >> 5) & 63;
			int b = value & 31;

			colors[offset] = (byte)((r << 3) | (r >> 2));
			colors[offset + 1] = (byte)((g << 2) | (g >> 4));
			colors[offset + 2] = (byte)((b << 3) | (b >> 2));
			colors[offset + 3] = 255;
		}

		private static void DecodeDxt(
			byte[] src, int offset, int width, int height,
			int format, byte[] rgba)
		{
			int blocksX = (width + 3) / 4;
			int blocksY = (height + 3) / 4;
			int blockSize = format == 1 ? 8 : 16;

			long needed = (long)blocksX * blocksY * blockSize;

			if (src.Length - offset < needed)
				throw new EndOfStreamException(
					"The DDS data is shorter than its header claims.");

			byte[] colors = new byte[16];
			byte[] alphas = new byte[8];

			int pos = offset;

			for (int by = 0; by < blocksY; by++)
			{
				for (int bx = 0; bx < blocksX; bx++)
				{
					int alphaPos = pos;

					if (format != 1)
						pos += 8;

					ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(
						src.AsSpan(pos, 2));
					ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(
						src.AsSpan(pos + 2, 2));
					uint bits = BinaryPrimitives.ReadUInt32LittleEndian(
						src.AsSpan(pos + 4, 4));

					pos += 8;

					Expand565(c0, colors, 0);
					Expand565(c1, colors, 4);

					if (c0 > c1 || format != 1)
					{
						for (int k = 0; k < 3; k++)
						{
							colors[8 + k] =
								(byte)((2 * colors[k] + colors[4 + k]) / 3);
							colors[12 + k] =
								(byte)((colors[k] + 2 * colors[4 + k]) / 3);
						}

						colors[11] = 255;
						colors[15] = 255;
					}
					else
					{
						for (int k = 0; k < 3; k++)
						{
							colors[8 + k] =
								(byte)((colors[k] + colors[4 + k]) / 2);
							colors[12 + k] = 0;
						}

						colors[11] = 255;
						colors[15] = 0;   // DXT1 punch-through transparency
					}

					ulong alphaBits = 0;

					if (format == 5)
					{
						byte a0 = src[alphaPos];
						byte a1 = src[alphaPos + 1];

						alphas[0] = a0;
						alphas[1] = a1;

						if (a0 > a1)
						{
							for (int i = 2; i < 8; i++)
								alphas[i] = (byte)(((8 - i) * a0 + (i - 1) * a1) / 7);
						}
						else
						{
							for (int i = 2; i < 6; i++)
								alphas[i] = (byte)(((6 - i) * a0 + (i - 1) * a1) / 5);

							alphas[6] = 0;
							alphas[7] = 255;
						}

						for (int i = 0; i < 6; i++)
							alphaBits |= (ulong)src[alphaPos + 2 + i] << (8 * i);
					}

					for (int py = 0; py < 4; py++)
					{
						int y = by * 4 + py;

						if (y >= height)
							break;

						for (int px = 0; px < 4; px++)
						{
							int x = bx * 4 + px;

							if (x >= width)
								break;

							int index = py * 4 + px;
							int ci = (int)((bits >> (2 * index)) & 3);
							int o = (y * width + x) * 4;

							rgba[o] = colors[ci * 4];
							rgba[o + 1] = colors[ci * 4 + 1];
							rgba[o + 2] = colors[ci * 4 + 2];

							if (format == 1)
							{
								rgba[o + 3] = colors[ci * 4 + 3];
							}
							else if (format == 3)
							{
								byte packed = src[alphaPos + (index >> 1)];
								int nibble = (index & 1) == 0
									? packed & 0xF
									: packed >> 4;

								rgba[o + 3] = (byte)(nibble * 17);
							}
							else
							{
								rgba[o + 3] =
									alphas[(int)((alphaBits >> (3 * index)) & 7)];
							}
						}
					}
				}
			}
		}

		// ---- Uncompressed RGB(A) -------------------------------------------

		private static void DecodeUncompressed(
			byte[] src, int offset, int width, int height, int bitCount,
			uint rMask, uint gMask, uint bMask, uint aMask, byte[] rgba)
		{
			if (bitCount != 16 && bitCount != 24 && bitCount != 32)
				throw new NotSupportedException(
					"Unsupported uncompressed DDS bit count: " + bitCount);

			int bytesPerPixel = bitCount / 8;

			if (src.Length - offset < (long)width * height * bytesPerPixel)
				throw new EndOfStreamException(
					"The DDS data is shorter than its header claims.");

			for (int y = 0; y < height; y++)
			{
				for (int x = 0; x < width; x++)
				{
					int p = offset + (y * width + x) * bytesPerPixel;

					uint pixel = 0;

					for (int b = 0; b < bytesPerPixel; b++)
						pixel |= (uint)src[p + b] << (8 * b);

					int o = (y * width + x) * 4;

					rgba[o] = ExtractChannel(pixel, rMask);
					rgba[o + 1] = ExtractChannel(pixel, gMask);
					rgba[o + 2] = ExtractChannel(pixel, bMask);
					rgba[o + 3] = aMask != 0 ? ExtractChannel(pixel, aMask) : (byte)255;
				}
			}
		}

		private static byte ExtractChannel(uint pixel, uint mask)
		{
			if (mask == 0)
				return 0;

			int shift = 0;

			while (((mask >> shift) & 1) == 0)
				shift++;

			uint max = mask >> shift;
			uint value = (pixel & mask) >> shift;

			return max == 255
				? (byte)value
				: (byte)((value * 255u + max / 2) / max);
		}
	}
}
