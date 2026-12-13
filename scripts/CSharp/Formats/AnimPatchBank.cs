using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class AnimPatchBank : BinarySerializable
    {
        public uint Version { get; set; }
        public UbiLink BankId { get; set; } = new();
        public float Unk { get; set; }
        public UbiKeyArray TemplateKeys { get; set; } = new();
        public AnimTemplate[] Templates { get; set; } = [];

        public override void SerializeImpl(SerializerObject s)
        {
            Version = s.Serialize<uint>(
                Version,
                name: nameof(Version)
            );

            BankId = s.SerializeObject<UbiLink>(
                BankId,
                name: nameof(BankId)
            );

            Unk = s.Serialize<float>(
                Unk,
                name: nameof(Unk)
            );

            TemplateKeys = s.SerializeObject<UbiKeyArray>(
                TemplateKeys,
                name: nameof(TemplateKeys)
            );

            uint templateCount = s.Serialize<uint>(
                (uint)Templates.Length,
                name: "TemplateCount"
            );

            Templates = s.SerializeObjectArray<AnimTemplate>(
                Templates,
                templateCount,
                onPreSerialize: (System.Action<AnimTemplate>)null,
                name: nameof(Templates)
            );
        }
    }
}