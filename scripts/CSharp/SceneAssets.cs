using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Godot;

namespace UbiArtExplorer.Scenes
{
	public enum AssetKind
	{
		Template,
		FriezeConfig,
		Skeleton,
		Pack,
		Animation,
		Texture,
		Material,
		Other
	}

	/// <summary>One path a scene / template / frieze config refers to, and where it was found on disk.</summary>
	public sealed class AssetRef
	{
		public AssetKind Kind;
		public string UbiPath = "";      // e.g. world/common/enemy/cannon/animation/stand.anm
		public string? FilePath;         // resolved file on disk (usually *.ckd), null when missing
		public bool Ambiguous;           // several files matched; the best one was used
		public bool Guessed;             // not listed in the file, derived (e.g. pack texture pages)
		public bool Found => FilePath != null;
	}

	/// <summary>A template (.tpl) or frieze config (.fcg) and everything it depends on.</summary>
	public sealed class SourceAssets
	{
		public AssetRef Source = new();
		public List<AssetRef> Deps = new();
		public string Error = "";
	}

	/// <summary>
	/// Finds the cooked file for a path stored inside a scene, template or frieze config.
	///
	/// A path like world/home/levelart/frieze/groundwood.tga is looked for as
	///   &lt;root&gt;/world/home/levelart/frieze/groundwood.tga.ckd        (a real dump)
	///   groundwood_tga.ckd anywhere under the root                          (flat folders)
	///   groundwood.tga.ckd anywhere under the root                          (flat folders)
	/// and when several files share a name, the one whose folder matches the
	/// most trailing folders of the path wins.
	/// </summary>
	public sealed class AssetIndex
	{
		readonly Dictionary<string, List<string>> _byName = new(StringComparer.OrdinalIgnoreCase);

		public string Root { get; private set; } = "";
		public int FileCount { get; private set; }

		public void Build(string root)
		{
			_byName.Clear();
			FileCount = 0;
			Root = root;

			if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
				return;

			EnumerationOptions options = new()
			{
				RecurseSubdirectories = true,
				IgnoreInaccessible = true
			};

			foreach (string file in Directory.EnumerateFiles(root, "*", options))
			{
				string name = Path.GetFileName(file);

				if (!_byName.TryGetValue(name, out List<string>? list))
				{
					list = new List<string>();
					_byName[name] = list;
				}

				list.Add(file);
				FileCount++;
			}
		}

		public static string Normalize(string path) =>
			path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

		// "cannon_pack_basic_001.pbk" -> "cannon_pack_basic_001_pbk"
		static string FlatName(string file)
		{
			int dot = file.LastIndexOf('.');
			return dot < 0 ? file : file.Substring(0, dot) + "_" + file.Substring(dot + 1);
		}

		public (string? Path, bool Ambiguous) Resolve(string ubiPath)
		{
			string p = Normalize(ubiPath);
			int slash = p.LastIndexOf('/');
			string file = p.Substring(slash + 1);
			string[] folderParts = p.Substring(0, slash + 1)
				.Split('/', StringSplitOptions.RemoveEmptyEntries);

			string[] names =
			{
				file + ".ckd",
				FlatName(file) + ".ckd",
				file,
				FlatName(file)
			};

			string? best = null;
			int bestScore = -1;
			int bestCount = 0;
			int candidates = 0;

			foreach (string name in names)
			{
				if (!_byName.TryGetValue(name, out List<string>? list))
					continue;

				foreach (string candidate in list)
				{
					candidates++;
					int score = SharedFolderScore(candidate, folderParts);

					if (score > bestScore)
					{
						best = candidate;
						bestScore = score;
						bestCount = 1;
					}
					else if (score == bestScore)
					{
						bestCount++;
					}
				}

				// The first spelling that exists wins (cooked before raw).
				if (best != null)
					break;
			}

			// Several files, and the folders did not tell them apart.
			bool ambiguous = best != null && candidates > 1 && bestCount > 1;
			return (best, ambiguous);
		}

		// Number of trailing folders shared by the file's folder and the wanted folder.
		static int SharedFolderScore(string filePath, string[] wantedFolders)
		{
			string[] have = (Path.GetDirectoryName(filePath) ?? "")
				.Replace('\\', '/')
				.ToLowerInvariant()
				.Split('/', StringSplitOptions.RemoveEmptyEntries);

			int score = 0;

			for (int i = 1; i <= Math.Min(have.Length, wantedFolders.Length); i++)
			{
				if (have[have.Length - i] != wantedFolders[wantedFolders.Length - i])
					break;

				score++;
			}

			return score;
		}
	}

	public static class SceneAssetResolver
	{
		public static AssetRef Resolve(AssetKind kind, string ubiPath, AssetIndex index, bool guessed = false)
		{
			var (path, ambiguous) = index.Resolve(ubiPath);

			return new AssetRef
			{
				Kind = kind,
				UbiPath = ubiPath,
				FilePath = path,
				Ambiguous = ambiguous,
				Guessed = guessed
			};
		}

		/// <summary>Reads one template / frieze config and resolves everything it lists.</summary>
		public static SourceAssets Gather(string ubiPath, AssetKind sourceKind, AssetIndex index) =>
			Gather(ubiPath, sourceKind, index, 0);

		// An actor file (.act) is only a wrapper: it names the real template (.tpl) plus per-actor
		// overrides (e.g. rayman_chevalier.act swaps in the knight pack). Its own files are listed
		// first, then the files of the template it points at, so the first skeleton / pack /
		// animation / texture of the result are the ones that actor really uses.
		static SourceAssets Gather(string ubiPath, AssetKind sourceKind, AssetIndex index, int depth)
		{
			SourceAssets result = new() { Source = Resolve(sourceKind, ubiPath, index) };

			if (result.Source.FilePath == null)
				return result;

			TemplateAssets assets;

			try
			{
				// Templates and frieze configs store paths the same way.
				byte[] bytes = File.ReadAllBytes(result.Source.FilePath);
				assets = TPLReader.Read(bytes);

				// Origins / Jungle Run frieze configs store texture names as UTF-16 big-endian strings
				// (u32 character count, then 2 bytes per character), not as Path structures, so TPLReader misses them.
				if (sourceKind == AssetKind.FriezeConfig)
				{
					foreach (string wide in WideStrings(bytes))
					{
						bool tex = wide.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || wide.EndsWith(".tga", StringComparison.OrdinalIgnoreCase);
						if (tex && !assets.Textures.Contains(wide, StringComparer.OrdinalIgnoreCase)) assets.Textures.Add(wide);
					}
				}
			}
			catch (Exception exception)
			{
				result.Error = exception.Message;
				return result;
			}

			HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

			void Add(AssetKind kind, IEnumerable<string> paths)
			{
				foreach (string path in paths)
				{
					if (seen.Add(path))
						result.Deps.Add(Resolve(kind, path, index));
				}
			}

			Add(AssetKind.Skeleton, assets.Skeletons);
			Add(AssetKind.Pack, assets.Packs);
			Add(AssetKind.Animation, assets.Animations);
			Add(AssetKind.Texture, assets.Textures);

			foreach (string path in assets.Other)
			{
				if (!seen.Add(path))
					continue;

				AssetKind kind = path.EndsWith(".msh", StringComparison.OrdinalIgnoreCase)
					? AssetKind.Material
					: path.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)
						? AssetKind.Template
						: AssetKind.Other;

				result.Deps.Add(Resolve(kind, path, index));
			}

			// .act -> follow the template it wraps (the first .tpl it lists that is not an fx / trail helper).
			if (depth < 2 && ubiPath.EndsWith(".act", StringComparison.OrdinalIgnoreCase))
			{
				string? wrapped = assets.Other
					.Where(p => p.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase))
					.OrderBy(p => p.Contains("/fx/", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
					.FirstOrDefault();

				if (wrapped != null)
				{
					SourceAssets inner = Gather(wrapped, AssetKind.Template, index, depth + 1);

					if (inner.Error.Length > 0 && result.Error.Length == 0)
						result.Error = wrapped + ": " + inner.Error;

					foreach (AssetRef dep in inner.Deps)
					{
						if (seen.Add(dep.UbiPath))
							result.Deps.Add(dep);
					}
				}
			}

			// Pack texture pages (name_0.tga, name_1.tga, ...) are not always listed.
			foreach (string pack in assets.Packs)
			{
				string folder = pack.Substring(0, pack.LastIndexOf('/') + 1);
				string file = pack.Substring(pack.LastIndexOf('/') + 1);
				string stem = file.Substring(0, file.LastIndexOf('.'));

				for (int page = 0; page < 8; page++)
				{
					string page_path = folder + stem + "_" + page + ".tga";

					if (seen.Contains(page_path))
						continue;

					AssetRef guess = Resolve(AssetKind.Texture, page_path, index, guessed: true);

					if (guess.Found && seen.Add(page_path))
						result.Deps.Add(guess);
				}
			}

			return result;
		}

		// Length-prefixed UTF-16BE ASCII strings (path-like only: contains '/' and a dot).
		static IEnumerable<string> WideStrings(byte[] d)
		{
			var found = new List<string>();
			for (int i = 0; i + 8 <= d.Length; i++)
			{
				uint n = (uint)((d[i] << 24) | (d[i + 1] << 16) | (d[i + 2] << 8) | d[i + 3]);
				if (n < 5 || n > 200 || i + 4 + 2 * n > d.Length) continue;

				var sb = new StringBuilder();
				bool ok = true;
				for (int k = 0; k < n && ok; k++)
				{
					byte hi = d[i + 4 + 2 * k], lo = d[i + 5 + 2 * k];
					if (hi != 0 || lo < 32 || lo > 126) ok = false; else sb.Append((char)lo);
				}

				if (!ok) continue;
				string text = sb.ToString();
				if (text.Contains('/') && text.Contains('.')) { found.Add(text); i += 3 + 2 * (int)n; }
			}
			return found;
		}

		/// <summary>Everything a scene needs: its templates and its frieze configs.</summary>
		public static Dictionary<string, SourceAssets> GatherScene(SceneData scene, AssetIndex index)
		{
			Dictionary<string, SourceAssets> all = new(StringComparer.OrdinalIgnoreCase);

			foreach (string template in scene.Actors
				.Select(a => a.TemplatePath)
				.Where(p => p.Length > 0)
				.Distinct(StringComparer.OrdinalIgnoreCase))
			{
				all[Key(AssetKind.Template, template)] = Gather(template, AssetKind.Template, index);
			}

			foreach (string config in scene.Friezes
				.Select(f => f.ConfigPath)
				.Where(p => p.Length > 0)
				.Distinct(StringComparer.OrdinalIgnoreCase))
			{
				all[Key(AssetKind.FriezeConfig, config)] = Gather(config, AssetKind.FriezeConfig, index);
			}

			return all;
		}

		public static string Key(AssetKind kind, string ubiPath) =>
			kind + "|" + AssetIndex.Normalize(ubiPath);

		public static string BuildReport(
			string scenePath,
			SceneData scene,
			AssetIndex index,
			Dictionary<string, SourceAssets> all)
		{
			StringBuilder text = new();

			int templatesFound = all.Values.Count(s => s.Source.Kind == AssetKind.Template && s.Source.Found);
			int templates = all.Values.Count(s => s.Source.Kind == AssetKind.Template);
			int friezesFound = all.Values.Count(s => s.Source.Kind == AssetKind.FriezeConfig && s.Source.Found);
			int friezes = all.Values.Count(s => s.Source.Kind == AssetKind.FriezeConfig);

			text.AppendLine("SCENE ASSET REPORT");
			text.AppendLine("Scene: " + scenePath);
			text.AppendLine("Asset folder: " + index.Root + " (" + index.FileCount + " files indexed)");
			text.AppendLine("Actors: " + scene.Actors.Count + " | Friezes: " + scene.Friezes.Count);
			text.AppendLine("Templates found: " + templatesFound + "/" + templates);
			text.AppendLine("Frieze configs found: " + friezesFound + "/" + friezes);
			text.AppendLine();

			// Missing files, with who needed them.
			Dictionary<string, (AssetKind Kind, SortedSet<string> NeededBy)> missing = new(StringComparer.OrdinalIgnoreCase);

			void NoteMissing(AssetRef asset, string neededBy)
			{
				if (asset.Found)
					return;

				if (!missing.TryGetValue(asset.UbiPath, out var entry))
				{
					entry = (asset.Kind, new SortedSet<string>());
					missing[asset.UbiPath] = entry;
				}

				entry.NeededBy.Add(neededBy);
			}

			foreach (SourceAssets source in all.Values)
			{
				string name = source.Source.UbiPath.Substring(source.Source.UbiPath.LastIndexOf('/') + 1);

				NoteMissing(source.Source, "scene");

				foreach (AssetRef dep in source.Deps)
					NoteMissing(dep, name);
			}

			text.AppendLine("MISSING BY TYPE:");

			foreach (var group in missing.GroupBy(m => m.Value.Kind).OrderBy(g => g.Key))
				text.AppendLine("  " + group.Key + ": " + group.Count());

			if (missing.Count == 0)
				text.AppendLine("  nothing is missing");

			text.AppendLine();
			text.AppendLine("MISSING FILES:");

			foreach (var entry in missing.OrderBy(m => m.Value.Kind).ThenBy(m => m.Key))
			{
				string needed = string.Join(", ", entry.Value.NeededBy.Take(3));

				if (entry.Value.NeededBy.Count > 3)
					needed += ", +" + (entry.Value.NeededBy.Count - 3) + " more";

				text.AppendLine("  [" + entry.Value.Kind + "] " + entry.Key + "   (needed by: " + needed + ")");
			}

			text.AppendLine();
			text.AppendLine("ERRORS:");

			bool anyError = false;

			foreach (SourceAssets source in all.Values.Where(s => s.Error.Length > 0))
			{
				text.AppendLine("  " + source.Source.UbiPath + ": " + source.Error);
				anyError = true;
			}

			if (!anyError)
				text.AppendLine("  none");

			return text.ToString();
		}
	}

	/// <summary>
	/// Loads textures from cooked files (.tga.ckd / .png.ckd = a small header followed by a DDS).
	/// Godot 4's Image.Load() has no DDS reader (DDS goes through ResourceLoader only), so the DDS
	/// payload is read here and handed to Godot as raw DXT1/3/5 (or converted if uncompressed).
	/// On failure Load returns null and LastError says why.
	/// </summary>
	public static class SceneTextureLoader
	{
		public static string LastError = "";

		public static Texture2D? Load(string filePath)
		{
			LastError = "";

			try
			{
				byte[] data = File.ReadAllBytes(filePath);
				int start = 0;
				Image? image;

				if (filePath.EndsWith(".ckd", StringComparison.OrdinalIgnoreCase))
				{
					// Header: u32 version, "TEX\0", u32 offset of the payload (big-endian).
					if (data.Length >= 16 && data[4] == 'T' && data[5] == 'E' && data[6] == 'X')
					{
						start = (data[8] << 24) | (data[9] << 16) | (data[10] << 8) | data[11];

						if (start < 12 || start + 4 > data.Length)
						{
							LastError = "bad payload offset " + start;
							return null;
						}
					}
					else if (data.Length < 4)
					{
						LastError = "file too short";
						return null;
					}
					// else: Origins / Jungle Run, the .ckd is the bare DDS / PNG (start stays 0)
				}

				if (data.Length >= start + 4 && data[start] == 'D' && data[start + 1] == 'D' &&
					data[start + 2] == 'S' && data[start + 3] == ' ')
				{
					image = ImageFromDds(data, start);
				}
				else
				{
					// Not a DDS: let Godot try (png / tga / jpg payloads).
					string temp = Path.Combine(Path.GetTempPath(), "UbiArtExplorer_tex_" + Path.GetFileName(filePath) + ".png");
					image = new Image();
					byte[] payload = new byte[data.Length - start];
					Buffer.BlockCopy(data, start, payload, 0, payload.Length);
					File.WriteAllBytes(temp, payload);

					if (image.Load(temp) != Error.Ok)
					{
						LastError = "payload is not a DDS and Godot could not decode it";
						return null;
					}
				}

				if (image == null)
					return null;

				return ImageTexture.CreateFromImage(image);
			}
			catch (Exception exception)
			{
				LastError = exception.Message;
				GD.PushWarning("Texture load failed for " + filePath + ": " + exception.Message);
				return null;
			}
		}

		// Only the top mip is read; mipmaps are regenerated after decompression.
		static Image? ImageFromDds(byte[] d, int o)
		{
			if (d.Length < o + 128)
			{
				LastError = "DDS header truncated";
				return null;
			}

			int height = BitConverter.ToInt32(d, o + 12);
			int width = BitConverter.ToInt32(d, o + 16);
			uint pfFlags = BitConverter.ToUInt32(d, o + 80);
			string fourCc = Encoding.ASCII.GetString(d, o + 84, 4);
			int bits = BitConverter.ToInt32(d, o + 88);
			uint rMask = BitConverter.ToUInt32(d, o + 92);
			uint gMask = BitConverter.ToUInt32(d, o + 96);
			uint bMask = BitConverter.ToUInt32(d, o + 100);
			uint aMask = BitConverter.ToUInt32(d, o + 104);
			int dataStart = o + 128;

			if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
			{
				LastError = "bad DDS size " + width + "x" + height;
				return null;
			}

			Image.Format? format = fourCc switch
			{
				"DXT1" => Image.Format.Dxt1,
				"DXT3" => Image.Format.Dxt3,
				"DXT5" => Image.Format.Dxt5,
				_ => null
			};

			Image image;

			if (format != null)
			{
				int blockBytes = format == Image.Format.Dxt1 ? 8 : 16;
				int size = ((width + 3) / 4) * ((height + 3) / 4) * blockBytes;

				if (dataStart + size > d.Length)
				{
					LastError = "DDS data truncated (" + (d.Length - dataStart) + " < " + size + ")";
					return null;
				}

				byte[] top = new byte[size];
				Buffer.BlockCopy(d, dataStart, top, 0, size);
				image = Image.CreateFromData(width, height, false, format.Value, top);

				// Decompress so mipmaps can be generated (Godot cannot generate them for DXT images).
				if (image.Decompress() != Error.Ok)
					return image;   // still drawable, just without mipmaps
			}
			else if ((pfFlags & 0x40) != 0 && bits == 32)
			{
				int size = width * height * 4;

				if (dataStart + size > d.Length)
				{
					LastError = "DDS data truncated";
					return null;
				}

				// Convert whatever the 32-bit channel order is to RGBA8.
				byte[] rgba = new byte[size];

				for (int i = 0; i < width * height; i++)
				{
					uint px = BitConverter.ToUInt32(d, dataStart + i * 4);
					rgba[i * 4] = (byte)Channel(px, rMask);
					rgba[i * 4 + 1] = (byte)Channel(px, gMask);
					rgba[i * 4 + 2] = (byte)Channel(px, bMask);
					rgba[i * 4 + 3] = aMask == 0 ? (byte)255 : (byte)Channel(px, aMask);
				}

				image = Image.CreateFromData(width, height, false, Image.Format.Rgba8, rgba);
			}
			else
			{
				LastError = "unsupported DDS format (fourCC '" + fourCc + "', " + bits + " bit)";
				return null;
			}

			image.GenerateMipmaps();
			return image;
		}

		static uint Channel(uint pixel, uint mask)
		{
			if (mask == 0) return 0;

			int shift = 0;
			while (((mask >> shift) & 1) == 0) shift++;

			uint max = mask >> shift;
			return (((pixel & mask) >> shift) * 255) / max;
		}
	}
}
