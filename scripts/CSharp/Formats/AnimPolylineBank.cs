
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPolylineBank : BinarySerializable
    {
        public AnimPolyline[] Polylines { get; set; } = [];
        public UbiKeyArray Keys { get; set; } = new();

        public override void SerializeImpl(SerializerObject s)
        {
            uint polylineCount = s.Serialize<uint>(
                (uint)Polylines.Length,
                name: "PolylineCount"
            );

            Polylines = s.SerializeObjectArray<AnimPolyline>(
                Polylines,
                polylineCount,
                onPreSerialize: (System.Action<AnimPolyline>)null,
                name: nameof(Polylines)
            );

            Keys = s.SerializeObject<UbiKeyArray>(
                Keys,
                name: nameof(Keys)
            );
        }
    }
}
