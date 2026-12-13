
using System.Collections.Generic;

namespace UbiArtExplorer.Formats
{
    public class AnimTrackBML
    {
        public float Frame { get; set; }

        public List<Entry> Entries { get; set; } = new();

        public class Entry
        {
            public uint TextureBankId { get; set; }

            public uint TemplateId { get; set; }
        }
    }
}
