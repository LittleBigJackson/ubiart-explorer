
using BinarySerializer;

namespace UbiArtExplorer.Formats
{
	public class AnimKeyArray<T> : BinarySerializable
		where T : struct
	{
		public ulong[] Keys { get; set; } = [];
		public T[] Values { get; set; } = [];

		public override void SerializeImpl(SerializerObject s)
		{
			uint keyCount = s.Serialize<uint>(
				(uint)Keys.Length,
				name: "KeyCount"
			);

			Keys = s.SerializeArray<ulong>(
				Keys,
				keyCount,
				name: nameof(Keys)
			);

			uint valueCount = s.Serialize<uint>(
				(uint)Values.Length,
				name: "ValueCount"
			);

			Values = s.SerializeArray<T>(
				Values,
				valueCount,
				name: nameof(Values)
			);
		}
	}
}
