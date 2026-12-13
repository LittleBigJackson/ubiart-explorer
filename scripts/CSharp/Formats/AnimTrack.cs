
using System.Collections.Generic;

namespace UbiArtExplorer.Formats
{
    public class AnimTrack
    {
        public string FilePath { get; set; } = "";

        public uint Version { get; set; }
        public float Length { get; set; }

        public List<AnimTrackBML> Bml { get; set; } = new();
        public List<AnimTrackBonePAS> BonePAS { get; set; } = new();
        public List<AnimTrackBoneZAL> BoneZAL { get; set; } = new();
        public List<AnimTrackPolyline> Polylines { get; set; } = new();
        public List<AnimTrackBonesList> BonesLists { get; set; } = new();

        public float MultiplierA { get; set; }
        public float MultiplierP { get; set; }
        public float MultiplierS { get; set; }

        public List<AnimTrackFrameEvents> FrameEvents { get; set; } = new();
        public List<AnimTrackFrameSoundEvent> SoundEvents { get; set; } = new();
        public List<AnimTrackVector> Vectors { get; set; } = new();

        public AnimTrackAABB LocalAABB { get; set; } = new();
        public AnimTrackAABB WorldAABB { get; set; } = new();

        public uint SkeletonOriginsId { get; set; }
        public string SkeletonOriginsPath { get; set; } = "";

        public List<uint> TexturePathKeysOrigins { get; set; } = new();
        public List<int> TexturePathValuesOrigins { get; set; } = new();

        public List<AnimTrackTexturePath> TexturePathsOrigins { get; set; } = new();

        public uint BankId0 { get; set; }
        public uint BankId { get; set; }

        public List<ulong> Unk1Origins { get; set; } = new();

        public uint Unk2 { get; set; }

        public long FileLength { get; set; }
        public long ParsedBytes { get; set; }
        public long UnparsedBytes { get; set; }

        public int TotalBmlEntries
        {
            get
            {
                int count = 0;

                foreach (AnimTrackBML track in Bml)
                    count += track.Entries.Count;

                return count;
            }
        }
    }

    public class AnimTrackFrameEvents
    {
        public float Frame { get; set; }

        public List<AnimTrackFrameEventEntry> Events { get; set; } = new();
    }

    public class AnimTrackFrameEventEntry
    {
        public uint Type { get; set; }
        public uint Marker { get; set; }

        public float PosX { get; set; }
        public float PosY { get; set; }

        public uint Name { get; set; }

        public bool EnableFX { get; set; }

        public float EventData1 { get; set; }

        public uint Polyline { get; set; }
    }

    public class AnimTrackFrameSoundEvent
    {
        public uint StringId { get; set; }
        public float Unknown0 { get; set; }
        public uint Unknown1 { get; set; }
    }

    public class AnimTrackVector
    {
        public float X { get; set; }
        public float Y { get; set; }
    }

    public class AnimTrackAABB
    {
        public float MinX { get; set; }
        public float MinY { get; set; }

        public float MaxX { get; set; }
        public float MaxY { get; set; }
    }

    public class AnimTrackTexturePath
    {
        public uint StringId { get; set; }
        public string Path { get; set; } = "";
    }
}
