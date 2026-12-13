using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPatchPoint : BinarySerializable
    {
        public UbiLink Key { get; set; } = new();

        public uint Index { get; set; }

        public UbiVec2 UV { get; set; } = new();

        public UbiVec2 Normal { get; set; } = new();

        public AnimPatchPointLocal Local { get; set; } = new();

        public override void SerializeImpl(SerializerObject s)
        {
            Key = s.SerializeObject<UbiLink>(
                Key,
                name: nameof(Key)
            );

            Index = s.Serialize<uint>(
                Index,
                name: nameof(Index)
            );

            UV = s.SerializeObject<UbiVec2>(
                UV,
                name: nameof(UV)
            );

            Normal = s.SerializeObject<UbiVec2>(
                Normal,
                name: nameof(Normal)
            );

            Local = s.SerializeObject<AnimPatchPointLocal>(
                Local,
                name: nameof(Local)
            );
        }
    }
}