
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
    public class UbiLink : BinarySerializable
    {
        public uint StringID { get; set; }

        public override void SerializeImpl(SerializerObject s)
        {
            StringID = s.Serialize<uint>(
                StringID,
                name: nameof(StringID)
            );
        }

        public override string ToString()
        {
            return $"Link({StringID})";
        }
    }

    public class UbiVec2 : BinarySerializable
    {
        public float X { get; set; }
        public float Y { get; set; }

        public override void SerializeImpl(SerializerObject s)
        {
            X = s.Serialize<float>(X, name: nameof(X));
            Y = s.Serialize<float>(Y, name: nameof(Y));
        }
    }

    public class UbiAngle : BinarySerializable
    {
        public float Value { get; set; }

        public override void SerializeImpl(SerializerObject s)
        {
            Value = s.Serialize<float>(
                Value,
                name: nameof(Value)
            );
        }
    }
}
