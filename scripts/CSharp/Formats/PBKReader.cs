using System;
using BinarySerializer;
using BinarySerializer.UbiArt;

namespace UbiArtExplorer.Formats
{
	public static class PbkReader
	{
		// fullFloatLayout: true for the plain full-float layout (Rayman Origins /
		// converted Rayman Legends files), false for Jungle Run's packed layout.
		public static AnimPatchBank Read(string filePath, bool fullFloatLayout = false)
		{
			if (string.IsNullOrWhiteSpace(filePath))
				throw new ArgumentException(
					"A PBK file path is required.",
					nameof(filePath));

			string fullPath = System.IO.Path.GetFullPath(filePath);
			string directory =
				System.IO.Path.GetDirectoryName(fullPath) ?? "";
			string fileName = System.IO.Path.GetFileName(fullPath);

			using Context context = new Context(directory);

			context.AddSettings(
				new UbiArtSettings(
					fullFloatLayout
						? Game.RaymanOrigins
						: Game.RaymanJungleRun,
					Platform.PC));

			context.AddFile(
				new LinearFile(
					context,
					fileName,
					Endian.Big));

			AnimPatchBank bank = FileFactory.Read<AnimPatchBank>(
				context,
				fileName);

			Console.WriteLine("=== TEMPLATE KEY MAPPING ===");

			int count = Math.Min(
				bank.TemplateKeys.Keys.Length,
				bank.TemplateKeys.Values.Length);

			for (int i = 0; i < count; i++)
			{
				uint key = bank.TemplateKeys.Keys[i];
				int value = bank.TemplateKeys.Values[i];

				Console.WriteLine(
					$"Entry {i}: Key = 0x{key:X8}, Value = {value}");
			}

			Console.WriteLine("============================");

			return bank;
		}
	}
}
