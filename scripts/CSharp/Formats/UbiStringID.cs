
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class UbiStringID : BinarySerializable
    {
        public uint Value { get; set; }

        public override void SerializeImpl(SerializerObject s)
        {
            Value = s.Serialize<uint>(
                Value,
                name: nameof(Value)
            );
        }

        public override string ToString()
        {
            return $"0x{Value:X8}";
        }
    }
}
