
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPolylinePoint : BinarySerializable
    {
        public UbiVec2 Pos { get; set; } = new();
        public UbiStringID Name { get; set; } = new();

        public override void SerializeImpl(SerializerObject s)
        {
            Pos = s.SerializeObject<UbiVec2>(
                Pos,
                name: nameof(Pos)
            );

            Name = s.SerializeObject<UbiStringID>(
                Name,
                name: nameof(Name)
            );
        }
    }
}
