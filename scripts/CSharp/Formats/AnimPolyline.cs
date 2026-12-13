
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPolyline : BinarySerializable
    {
        public AnimPolylinePoint[] Points { get; set; } = [];
        public UbiKeyArray Keys { get; set; } = new();
        public UbiStringID Name { get; set; } = new();
        public bool Loop { get; set; }
        public uint Unk2 { get; set; }

        public override void SerializeImpl(SerializerObject s)
        {
            uint pointCount = s.Serialize<uint>(
                (uint)Points.Length,
                name: "PointCount"
            );

            Points = s.SerializeObjectArray<AnimPolylinePoint>(
                Points,
                pointCount,
                onPreSerialize: (System.Action<AnimPolylinePoint>)null,
                name: nameof(Points)
            );

            Keys = s.SerializeObject<UbiKeyArray>(
                Keys,
                name: nameof(Keys)
            );

            Name = s.SerializeObject<UbiStringID>(
                Name,
                name: nameof(Name)
            );

            Loop = s.Serialize<bool>(
                Loop,
                name: nameof(Loop)
            );

            Unk2 = s.Serialize<uint>(
                Unk2,
                name: nameof(Unk2)
            );
        }
    }
}
