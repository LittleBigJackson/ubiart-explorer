
using System;
using System.IO;
using BinarySerializer;
using BinarySerializer.UbiArt;

namespace UbiArtExplorer.Formats
{
    public static class SklParser
    {
        public static AnimSkeleton Read(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException(
                    "An SKL file path is required.",
                    nameof(filePath));

            string fullPath = System.IO.Path.GetFullPath(filePath);
            string directory = System.IO.Path.GetDirectoryName(fullPath) ?? "";
            string fileName = System.IO.Path.GetFileName(fullPath);

            using Context context = new Context(directory);

            context.AddSettings(
                new UbiArtSettings(
                    Game.RaymanJungleRun,
                    Platform.PC));

            context.AddFile(
                new LinearFile(
                    context,
                    fileName,
                    Endian.Big));

            return FileFactory.Read<AnimSkeleton>(
                context,
                fileName);
        }
    }
}
