using System;
using System.Buffers.Binary;
using System.IO;
using Godot;

namespace UbiArtExplorer.Formats
{
	// Minimal DDS reader (top mip only): DXT1 / DXT3 / DXT5 and uncompressed
	// 32-bit. Godot's Image.Load() cannot open standalone .dds files, which is
	// what cooked Rayman Legends textures contain.
	public static class DdsLoader
	{
		public static Image? Load(string path)
		{
			try
			{
				byte[] d = File.ReadAllBytes(path);

				if (d.Length < 128 || d[0] != 'D' || d[1] != 'D' || d[2] != 'S' || d[3] != ' ')
					throw new FormatException("Not a DDS file.");

				int height = (int)U32(d, 12);
				int width = (int)U32(d, 16);
				uint pfFlags = U32(d, 80);
				string fourCc = System.Text.Encoding.ASCII.GetString(d, 84, 4);
				int offset = 128;

				if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
					throw new FormatException("Bad size " + width + "x" + height);

				byte[] rgba = new byte[width * height * 4];

				if ((pfFlags & 0x4) != 0)
				{
					int kind = fourCc switch
					{
						"DXT1" => 1,
						"DXT3" => 3,
						"DXT5" => 5,
						_ => throw new FormatException("Unsupported DDS format " + fourCc)
					};

					DecodeDxt(d, offset, width, height, kind, rgba);
				}
				else if ((pfFlags & 0x40) != 0 && U32(d, 88) == 32)
				{
					uint rMask = U32(d, 92), gMask = U32(d, 96), bMask = U32(d, 100), aMask = U32(d, 104);

					for (int i = 0; i < width * height; i++)
					{
						uint px = U32(d, offset + i * 4);
						rgba[i * 4] = Extract(px, rMask);
						rgba[i * 4 + 1] = Extract(px, gMask);
						rgba[i * 4 + 2] = Extract(px, bMask);
						rgba[i * 4 + 3] = aMask == 0 ? (byte)255 : Extract(px, aMask);
					}
				}
				else
				{
					throw new FormatException("Unsupported DDS pixel format.");
				}

				return Image.CreateFromData(width, height, false, Image.Format.Rgba8, rgba);
			}
			catch (Exception exception)
			{
				GD.PushWarning("DDS load failed for " + path + ": " + exception.Message);
				return null;
			}
		}

		private static uint U32(byte[] d, int o) =>
			BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));

		private static byte Extract(uint value, uint mask)
		{
			if (mask == 0)
				return 0;

			int shift = 0;
			while (((mask >> shift) & 1) == 0)
				shift++;

			uint max = mask >> shift;
			uint v = (value & mask) >> shift;
			return (byte)(v * 255 / max);
		}

		private static void DecodeDxt(byte[] d, int offset, int width, int height, int kind, byte[] rgba)
		{
			int blocksX = (width + 3) / 4;
			int blocksY = (height + 3) / 4;
			int blockSize = kind == 1 ? 8 : 16;

			if (offset + (long)blocksX * blocksY * blockSize > d.Length)
				throw new FormatException("Truncated DDS data.");

			// Allocated once: stackalloc inside the block loop would pile up on
			// the stack until the method returns and overflow it.
			byte[] alphas = new byte[16];
			int[] table = new int[8];
			int[] pal = new int[12]; // 4 x RGB

			for (int by = 0; by < blocksY; by++)
			{
				for (int bx = 0; bx < blocksX; bx++)
				{
					int block = offset + (by * blocksX + bx) * blockSize;
					int colorOffset = kind == 1 ? block : block + 8;

					// Alpha
					if (kind == 3)
					{
						for (int i = 0; i < 16; i++)
						{
							int b = d[block + i / 2];
							int a = (i & 1) == 0 ? b & 0xF : b >> 4;
							alphas[i] = (byte)(a * 17);
						}
					}
					else if (kind == 5)
					{
						int a0 = d[block], a1 = d[block + 1];
						table[0] = a0;
						table[1] = a1;

						if (a0 > a1)
						{
							for (int i = 1; i < 7; i++)
								table[i + 1] = ((7 - i) * a0 + i * a1) / 7;
						}
						else
						{
							for (int i = 1; i < 5; i++)
								table[i + 1] = ((5 - i) * a0 + i * a1) / 5;
							table[6] = 0;
							table[7] = 255;
						}

						ulong bits = 0;
						for (int i = 0; i < 6; i++)
							bits |= (ulong)d[block + 2 + i] << (8 * i);

						for (int i = 0; i < 16; i++)
							alphas[i] = (byte)table[(int)((bits >> (3 * i)) & 7)];
					}

					// Colors
					int c0 = d[colorOffset] | (d[colorOffset + 1] << 8);
					int c1 = d[colorOffset + 2] | (d[colorOffset + 3] << 8);

					Expand565(c0, pal, 0);
					Expand565(c1, pal, 3);

					bool fourColor = kind != 1 || c0 > c1;

					for (int k = 0; k < 3; k++)
					{
						if (fourColor)
						{
							pal[6 + k] = (2 * pal[k] + pal[3 + k]) / 3;
							pal[9 + k] = (pal[k] + 2 * pal[3 + k]) / 3;
						}
						else
						{
							pal[6 + k] = (pal[k] + pal[3 + k]) / 2;
							pal[9 + k] = 0;
						}
					}

					uint indices = U32(d, colorOffset + 4);

					for (int py = 0; py < 4; py++)
					{
						for (int px = 0; px < 4; px++)
						{
							int x = bx * 4 + px;
							int y = by * 4 + py;

							if (x >= width || y >= height)
								continue;

							int i = py * 4 + px;
							int idx = (int)((indices >> (2 * i)) & 3);
							int o = (y * width + x) * 4;

							rgba[o] = (byte)pal[idx * 3];
							rgba[o + 1] = (byte)pal[idx * 3 + 1];
							rgba[o + 2] = (byte)pal[idx * 3 + 2];
							rgba[o + 3] = kind == 1
								? (!fourColor && idx == 3 ? (byte)0 : (byte)255)
								: alphas[i];
						}
					}
				}
			}
		}

		private static void Expand565(int c, int[] destination, int index)
		{
			int r = (c >> 11) & 31;
			int g = (c >> 5) & 63;
			int b = c & 31;

			destination[index] = (r << 3) | (r >> 2);
			destination[index + 1] = (g << 2) | (g >> 4);
			destination[index + 2] = (b << 3) | (b >> 2);
		}
	}
}
