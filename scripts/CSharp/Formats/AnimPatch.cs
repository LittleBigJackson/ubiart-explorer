using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPatch : BinarySerializable
    {
        public UbiLink BankId { get; set; } = new();
        public uint TemplateIndex { get; set; }
        public byte NumPoints { get; set; }
        public UbiLink[] Points { get; set; } = [];

        public override void SerializeImpl(SerializerObject s)
        {
            BankId = s.SerializeObject<UbiLink>(
                BankId,
                name: nameof(BankId)
            );

            TemplateIndex = s.Serialize<uint>(
                TemplateIndex,
                name: nameof(TemplateIndex)
            );

            NumPoints = s.Serialize<byte>(
                NumPoints,
                name: nameof(NumPoints)
            );

            Points = s.SerializeObjectArray<UbiLink>(
                Points,
                NumPoints,
                onPreSerialize: (System.Action<UbiLink>)null,
                name: nameof(Points)
            );
        }
    }
}