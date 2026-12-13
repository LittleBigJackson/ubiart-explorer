
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPatchPointLocal : BinarySerializable
    {
        public UbiLink BoneId { get; set; } = new();

        public UbiVec2 Position { get; set; } = new();

        public UbiVec2 Normal { get; set; } = new();

        public override void SerializeImpl(SerializerObject s)
        {
            BoneId = s.SerializeObject<UbiLink>(
                BoneId,
                name: nameof(BoneId)
            );

            Position = s.SerializeObject<UbiVec2>(
                Position,
                name: nameof(Position)
            );

            Normal = s.SerializeObject<UbiVec2>(
                Normal,
                name: nameof(Normal)
            );
        }
    }
}
