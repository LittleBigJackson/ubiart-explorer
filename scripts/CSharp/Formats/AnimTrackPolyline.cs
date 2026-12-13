using System.Collections.Generic;

namespace UbiArtExplorer.Formats
{
    public class AnimTrackPolyline
    {
        public float Frame { get; set; }

        public List<uint> Entries { get; set; } = new();
    }
}