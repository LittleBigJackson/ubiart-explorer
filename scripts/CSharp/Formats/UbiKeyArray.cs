
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class UbiKeyArray : BinarySerializable
    {
        public uint[] Keys { get; set; } = [];
        public int[] Values { get; set; } = [];

        public override void SerializeImpl(SerializerObject s)
        {
            uint keyCount = s.Serialize<uint>(
                (uint)Keys.Length,
                name: "KeyCount"
            );

            Keys = s.SerializeArray<uint>(
                Keys,
                keyCount,
                name: "Keys"
            );

            uint valueCount = s.Serialize<uint>(
                (uint)Values.Length,
                name: "ValueCount"
            );

            Values = s.SerializeArray<int>(
                Values,
                valueCount,
                name: "Values"
            );
        }
    }
}
